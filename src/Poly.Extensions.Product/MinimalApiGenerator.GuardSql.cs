using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Extensions.Storage;
using Poly.Interpretation;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;
using SN = Poly.AbstractSyntax.Nodes;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (GuardSql) — decides collection guards in SQL so an action handler filters
// the entity query by the guard and loads only the child rows the guard reads (filtered/bounded
// Include), keeping the entity method the invariant authority on real data. A term is lowered only
// when the whole term translates to one EF predicate; the handler filters the entity query by the
// term and keeps the exact Policy failure when the row exists but the predicate is false.
public sealed partial class MinimalApiGenerator {
    private sealed record GuardCollectionInclude(string Navigation, Parameter Item, Node? Predicate, Node? TakeBound);

    private sealed record CollectionLoad(
        string Navigation, Parameter Item, IReadOnlyList<Node> Predicates, Node? TakeBound, bool Unfiltered);

    private sealed class CollectionLoadAccumulator(Parameter item) {
        public Parameter Item { get; } = item;
        public List<Node> Predicates { get; } = [];
        public List<Node> TakeBounds { get; } = [];
        public bool Unfiltered { get; set; }
    }

    private sealed record SafeActionGuards(
        Action Definition,
        IReadOnlyList<SqlGuardTerm> Terms,
        IReadOnlySet<DomainExpression> IgnoredNodes,
        IReadOnlyDictionary<string, Entity> ParameterEntities,
        IReadOnlyDictionary<string, SqlValue> ParameterValues,
        IReadOnlyList<GuardCollectionInclude> CollectionIncludes);

    private sealed record ActionGuardPlan(Action Definition, IReadOnlyList<SqlGuardTerm> ClientTerms);

    private sealed record ResolvedAction(Action Definition, string? StageName, Stage? Stage, string? StageEnumTypeName) {
        public bool HasStageGate => StageName is not null && StageEnumTypeName is not null;
    }

    private sealed record GuardSpec(
        DomainExpression? Expression,
        Policy? Policy,
        Node? PredicateOverride,
        Node? StageCondition,
        bool AlwaysState,
        (string FailureKind, string Message, string ElementPath, string Guard)? Failure = null);

    private ResolvedAction? ResolveActionDefinition(Entity entity, BehaviorAction action) {
        // Stage copies of one action name share a stage-dispatched method whose branches carry different
        // guards; lowering one branch's predicate would not match the row's branch. Only a unique action
        // definition (entity-level or one stage copy) has one guard prefix the handler can lower.
        var variants = new List<(Action Action, string? StageName)>();
        foreach (var candidate in entity.Actions)
            variants.Add((candidate, null));
        foreach (var stage in entity.Stages)
            foreach (var candidate in stage.Actions)
                variants.Add((candidate, stage.Name));
        var named = variants
            .Where(candidate => string.Equals(candidate.Action.Name, action.Name, StringComparison.Ordinal))
            .ToList();
        if (named.Count != 1)
            return null;
        var chosen = named[0];
        if (action.StageName is not null && !string.Equals(action.StageName, chosen.StageName, StringComparison.Ordinal))
            return null;
        var stageObject = chosen.StageName is null
            ? null
            : entity.Stages.FirstOrDefault(stage => string.Equals(stage.Name, chosen.StageName, StringComparison.Ordinal));
        var stageEnum = _entityStructureLookup.TryGetValue(entity.Name, out var structure)
            ? structure.StageEnumTypeName
            : GetStorageEntity(entity).StageEnumTypeName;
        return new ResolvedAction(chosen.Action, chosen.StageName, stageObject, stageEnum);
    }

    private IEnumerable<GuardSpec> GuardSpecs(Entity entity, ResolvedAction resolved) {
        var definition = resolved.Definition;
        if (resolved.HasStageGate) {
            var stageName = resolved.StageName!;
            Node stagePredicate = new Equal(
                new Member(new Variable("x"), "CurrentStage"),
                new Member(new NamedTypeReference(resolved.StageEnumTypeName!), stageName));
            yield return new GuardSpec(
                null, null, stagePredicate, null, true,
                ("Stage",
                    $"'{definition.Name}' requires stage '{stageName}' on entity '{entity.Name}'.",
                    $"{entity.Name}.{definition.Name}", stageName));
        }
        foreach (var policy in definition.Policies)
            yield return new GuardSpec(policy.Expression, policy, null, null, false);

        if (resolved.StageName is not null) {
            var stage = resolved.Stage;
            if (stage is not null) {
                foreach (var policy in stage.Policies) {
                    if (StagePolicySuppressed(definition, policy))
                        continue;
                    yield return new GuardSpec(policy.Expression, policy, null, null, false);
                }
            }
        }
        else if (resolved.StageEnumTypeName is not null) {
            foreach (var stage in entity.Stages) {
                foreach (var policy in stage.Policies) {
                    if (StagePolicySuppressed(definition, policy))
                        continue;
                    Node stageCondition = new NotEqual(
                        new Member(new Variable("x"), "CurrentStage"),
                        new Member(new NamedTypeReference(resolved.StageEnumTypeName), stage.Name));
                    yield return new GuardSpec(policy.Expression, policy, null, stageCondition, true);
                }
            }
        }
    }

    private static bool StagePolicySuppressed(Action action, Policy stagePolicy) =>
        action.Policies.Any(policy =>
            string.Equals(policy.Name, stagePolicy.Name, StringComparison.Ordinal)
            || string.Equals(policy.Name, PolicyNegation.NameOf(stagePolicy.Name), StringComparison.Ordinal));

    /// <summary>The parameter-only policy guards that run before any stored-row guard.</summary>
    private ActionGuardPlan? FindActionGuardPlan(Entity entity, BehaviorAction action) {
        if (ResolveActionDefinition(entity, action) is not { } resolved)
            return null;
        var definition = resolved.Definition;
        var guards = new List<SqlGuardTerm>();
        // A stage gate precedes every action policy; no action policy can run before the query then.
        if (resolved.HasStageGate)
            return new ActionGuardPlan(definition, guards);
        var localNames = new LocalNames();
        foreach (var policy in definition.Policies) {
            if (!IsClientOnlyGuard(entity, definition, policy.Expression))
                break;
            if (TryLowerClientGuard(entity, definition, policy.Expression, localNames) is not { } condition)
                return null;
            var (failureKind, message, elementPath, guard) = GuardFailure(definition, entity, policy);
            guards.Add(new SqlGuardTerm(policy.Expression, true, null, condition,
                failureKind, message, elementPath, guard, []));
        }
        return new ActionGuardPlan(definition, guards);
    }

    private SafeActionGuards? FindSafeActionGuards(Entity entity, BehaviorAction action) {
        if (ResolveActionDefinition(entity, action) is not { } resolved)
            return null;
        var definition = resolved.Definition;
        if (definition.Policies.Count == 0 && !resolved.HasStageGate
            && !(resolved.StageName is not null && resolved.Stage?.Policies.Count > 0)
            && !(resolved.StageName is null && resolved.StageEnumTypeName is not null
                && entity.Stages.Any(stage => stage.Policies.Count > 0)))
            return null;

        var parameterEntities = new Dictionary<string, Entity>(StringComparer.Ordinal);
        foreach (var parameter in definition.Parameters) {
            if (_domain.Types.OfType<Entity>().FirstOrDefault(e =>
                    string.Equals(e.Name, parameter.Type.TypeName, StringComparison.Ordinal)) is { } parameterEntity)
                parameterEntities[parameter.Name] = parameterEntity;
        }
        var parameterValues = BuildPolicyParameterValues(definition, parameterEntities);
        var requiredEntityParameters = definition.Parameters
            .Where(parameter => parameterEntities.ContainsKey(parameter.Name)
                && !parameter.Constraints.Any(static c => c is OptionalConstraint))
            .Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.Ordinal);
        var guards = new List<SqlGuardTerm>();
        var ignored = new HashSet<DomainExpression>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        var collectionLoads = new Dictionary<string, CollectionLoadAccumulator>(StringComparer.Ordinal);
        var usedParameterNames = definition.Parameters.Select(parameter => parameter.Name)
            .Append("x")
            .ToHashSet(StringComparer.Ordinal);
        var subject = new Variable("x");
        var localNames = new LocalNames();
        foreach (var spec in GuardSpecs(entity, resolved)) {
            if (spec.Expression is null) {
                var failure = spec.Failure!.Value;
                guards.Add(new SqlGuardTerm(null, false, spec.PredicateOverride, null,
                    failure.FailureKind, failure.Message, failure.ElementPath, failure.Guard, []));
                continue;
            }
            var (failureKind, message, elementPath, guard) = spec.Failure
                ?? GuardFailure(definition, entity, spec.Policy!);
            // A guard over action parameters and constants never reads the stored row. Keep it out of
            // the EF predicate (a captured null string would NRE inside the query) and evaluate it in
            // C# in model order: before the query for the leading prefix, and against the row state
            // when a state guard comes before it.
            if (!spec.AlwaysState && spec.StageCondition is null
                && IsClientOnlyGuard(entity, definition, spec.Expression)) {
                if (TryLowerClientGuard(entity, definition, spec.Expression, localNames) is not { } condition)
                    return null;
                guards.Add(new SqlGuardTerm(spec.Expression, true, null, condition,
                    failureKind, message, elementPath, guard, []));
                continue;
            }
            // Every state guard in the prefix is checked in SQL so a later collection guard can never
            // mask an earlier guard's failure. A guard the SQL translator cannot promise ends the
            // prefix; later guards are left to the entity method, whose loaded graph keeps them.
            var predicate = spec.PredicateOverride
                ?? TryTranslatePolicyPredicate(entity, subject, spec.Expression, parameterValues, parameterEntities,
                    allowArithmetic: true);
            // A required entity parameter can be null at a direct handler call; the entity method answers
            // Required before any guard, so this guard stays with that method rather than the SQL predicate.
            if (predicate is null || ReferencesEntityParameter(predicate, requiredEntityParameters))
                break;
            if (spec.StageCondition is not null)
                predicate = new SN.Or(spec.StageCondition, predicate);
            var collections = RootCollectionReferences(entity, spec.Expression);
            if (collections.Count > 0) {
                // Every collection read in the term gets a load that preserves the guard's value:
                // a filtered Include for any/none/count-where, a bounded Take for bare count, or
                // the full collection for shapes a subset cannot preserve. The entity method then
                // re-evaluates the guard on real rows instead of a vacuous empty list.
                if (TryDeriveCollectionIncludes(
                        entity, spec.Expression, subject, parameterValues, parameterEntities,
                        collectionLoads, usedParameterNames, out var termLoads, out var termIgnored)) {
                    foreach (var node in termIgnored)
                        ignored.Add(node);
                    MergeCollectionLoads(collectionLoads, termLoads);
                }
            }
            guards.Add(new SqlGuardTerm(spec.Expression, false, predicate, null,
                failureKind, message, elementPath, guard, collections));
        }
        if (ignored.Count == 0)
            return null;
        var collectionIncludes = collectionLoads
            .Select(pair => {
                var load = pair.Value;
                var mixed = load.Predicates.Count > 0 && load.TakeBounds.Count > 0;
                var tooManyBounds = load.TakeBounds.Count > 1;
                var unfiltered = load.Unfiltered || mixed || tooManyBounds;
                return new GuardCollectionInclude(
                    pair.Key,
                    load.Item,
                    unfiltered || load.Predicates.Count == 0
                        ? null
                        : load.Predicates.Aggregate((left, right) => (Node)new SN.Or(left, right)),
                    unfiltered || load.TakeBounds.Count == 0
                        ? null
                        : load.TakeBounds[0]);
            })
            .ToList();
        return new SafeActionGuards(definition, guards, ignored, parameterEntities, parameterValues, collectionIncludes);
    }

    private static void MergeCollectionLoads(
        Dictionary<string, CollectionLoadAccumulator> global,
        IReadOnlyList<CollectionLoad> termLoads) {
        foreach (var load in termLoads) {
            if (!global.TryGetValue(load.Navigation, out var accumulator)) {
                accumulator = new CollectionLoadAccumulator(load.Item);
                global[load.Navigation] = accumulator;
            }
            if (load.Unfiltered) {
                accumulator.Unfiltered = true;
                continue;
            }
            if (load.TakeBound is not null) {
                if (accumulator.Predicates.Count > 0)
                    accumulator.Unfiltered = true;
                else
                    accumulator.TakeBounds.Add(load.TakeBound);
                continue;
            }
            if (accumulator.TakeBounds.Count > 0) {
                accumulator.Unfiltered = true;
                continue;
            }
            accumulator.Predicates.AddRange(load.Predicates);
        }
    }

    private bool TryDeriveCollectionIncludes(
        Entity rootEntity,
        DomainExpression expression,
        Node rootSubject,
        IReadOnlyDictionary<string, SqlValue> parameterValues,
        IReadOnlyDictionary<string, Entity> parameterEntities,
        Dictionary<string, CollectionLoadAccumulator> globalLoads,
        HashSet<string> usedParameterNames,
        out List<CollectionLoad> termLoads,
        out List<DomainExpression> ignoredNodes) {
        var temp = new Dictionary<string, CollectionLoadAccumulator>(StringComparer.Ordinal);
        var ignored = new List<DomainExpression>();
        var activePolicies = new HashSet<string>(StringComparer.Ordinal);
        var scopeRoot = rootEntity;

        Parameter ItemFor(string navigation) {
            if (globalLoads.TryGetValue(navigation, out var existing))
                return existing.Item;
            if (temp.TryGetValue(navigation, out var local))
                return local.Item;
            var name = "guardItem";
            var suffix = 2;
            while (!usedParameterNames.Add(name))
                name = "guardItem" + suffix++;
            return new Parameter(name);
        }

        CollectionLoadAccumulator AccumulatorFor(string navigation) {
            if (!temp.TryGetValue(navigation, out var accumulator)) {
                accumulator = new CollectionLoadAccumulator(ItemFor(navigation));
                temp[navigation] = accumulator;
            }
            return accumulator;
        }

        bool AddPredicate(string relationshipName, Entity target, DomainExpression body) {
            if (ContainsNestedCollection(target, body, new HashSet<string>(StringComparer.Ordinal)))
                return false;
            var navigation = DomainTypeMapping.ToPascalCase(relationshipName);
            if (globalLoads.TryGetValue(navigation, out var existing) && existing.Unfiltered)
                return true;
            var accumulator = AccumulatorFor(navigation);
            if (accumulator.Unfiltered)
                return true;
            if (accumulator.TakeBounds.Count > 0) {
                accumulator.Unfiltered = true;
                return true;
            }
            var predicate = TryTranslateGuardCollectionBody(
                rootEntity, rootSubject, target, accumulator.Item, body, parameterValues, parameterEntities);
            if (predicate is null)
                return false;
            accumulator.Predicates.Add(predicate);
            return true;
        }

        bool AddTakeBound(string relationshipName, Node bound) {
            var navigation = DomainTypeMapping.ToPascalCase(relationshipName);
            if (globalLoads.TryGetValue(navigation, out var existing) && existing.Unfiltered)
                return true;
            var accumulator = AccumulatorFor(navigation);
            if (accumulator.Unfiltered)
                return true;
            if (accumulator.Predicates.Count > 0) {
                accumulator.Unfiltered = true;
                return true;
            }
            accumulator.TakeBounds.Add(bound);
            return true;
        }

        bool AddUnfiltered(string relationshipName) {
            AccumulatorFor(DomainTypeMapping.ToPascalCase(relationshipName)).Unfiltered = true;
            return true;
        }

        bool TryAddBareCountComparison(Comparison comparison) {
            CountExpr? count = null;
            DomainExpression? other = null;
            ComparisonKind kind = comparison.Kind;
            if (comparison.Left is CountExpr { Body: null } leftCount && IsCollectionOf(scopeRoot, leftCount.RelationshipName)) {
                count = leftCount;
                other = comparison.Right;
            }
            else if (comparison.Right is CountExpr { Body: null } rightCount && IsCollectionOf(scopeRoot, rightCount.RelationshipName)) {
                count = rightCount;
                other = comparison.Left;
                kind = comparison.Kind switch {
                    ComparisonKind.LessThan => ComparisonKind.GreaterThan,
                    ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThanOrEqual,
                    ComparisonKind.GreaterThan => ComparisonKind.LessThan,
                    ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThanOrEqual,
                    _ => comparison.Kind,
                };
            }
            if (count is null || other is null || !ReferenceEquals(scopeRoot, rootEntity))
                return false;
            if (ContainsCollectionRead(rootEntity, other, new HashSet<string>(StringComparer.Ordinal)))
                return false;
            var translated = TryTranslateGuardValue(rootEntity, rootSubject, other, parameterValues, parameterEntities);
            if (translated is null || translated.Kind != SqlValueKind.Integer || translated.Nullable)
                return false;
            var plusOne = kind is ComparisonKind.Equal or ComparisonKind.NotEqual
                or ComparisonKind.GreaterThan or ComparisonKind.LessThanOrEqual;
            var bound = BuildCountTakeBound(translated.Node, plusOne);
            if (bound is null || !AddTakeBound(count.RelationshipName, bound))
                return false;
            ignored.Add(count);
            return true;
        }

        bool Walk(Entity scope, DomainExpression current) {
            switch (current) {
                case PropertyAccess property: {
                        if (scope.Navigations.Any(n => string.Equals(n.Name, property.Name, StringComparison.Ordinal))
                            || scope.Properties.Any(p => string.Equals(p.Name, property.Name, StringComparison.Ordinal)))
                            return true;
                        var policy = scope.Policies
                            .Concat(scope.Stages.SelectMany(stage => stage.Policies))
                            .FirstOrDefault(candidate => !candidate.IsInlineGuard
                                && string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                        if (policy is null)
                            return true;
                        var key = scope.Name + "." + policy.Name;
                        if (!activePolicies.Add(key))
                            return false;
                        try {
                            return Walk(scope, policy.Expression);
                        }
                        finally {
                            activePolicies.Remove(key);
                        }
                    }
                case Comparison comparison
                    when (comparison.Left is CountExpr { Body: null } leftBare
                            && IsCollectionOf(rootEntity, leftBare.RelationshipName))
                        || (comparison.Right is CountExpr { Body: null } rightBare
                            && IsCollectionOf(rootEntity, rightBare.RelationshipName)):
                    return TryAddBareCountComparison(comparison);
                case AnyExpr any when IsCollectionOf(scope, any.RelationshipName): {
                        if (!ReferenceEquals(scope, rootEntity)
                            || EntityTarget(scope, any.RelationshipName) is not { } target
                            || !AddPredicate(any.RelationshipName, target, any.Body))
                            return false;
                        ignored.Add(any);
                        return true;
                    }
                case NoneExpr none when IsCollectionOf(scope, none.RelationshipName): {
                        if (!ReferenceEquals(scope, rootEntity)
                            || EntityTarget(scope, none.RelationshipName) is not { } target
                            || !AddPredicate(none.RelationshipName, target, none.Body))
                            return false;
                        ignored.Add(none);
                        return true;
                    }
                case AllExpr all when IsCollectionOf(scope, all.RelationshipName): {
                        if (!ReferenceEquals(scope, rootEntity)
                            || EntityTarget(scope, all.RelationshipName) is not { } target
                            || ContainsNestedCollection(target, all.Body, new HashSet<string>(StringComparer.Ordinal)))
                            return false;
                        AddUnfiltered(all.RelationshipName);
                        ignored.Add(all);
                        return true;
                    }
                case CountExpr count when IsCollectionOf(scope, count.RelationshipName): {
                        if (!ReferenceEquals(scope, rootEntity))
                            return false;
                        if (count.Body is null) {
                            AddUnfiltered(count.RelationshipName);
                        }
                        else {
                            if (EntityTarget(scope, count.RelationshipName) is not { } target
                                || !AddPredicate(count.RelationshipName, target, count.Body))
                                return false;
                        }
                        ignored.Add(count);
                        return true;
                    }
                case SumExpr sum when IsCollectionOf(scope, sum.RelationshipName): {
                        if (!ReferenceEquals(scope, rootEntity))
                            return false;
                        AddUnfiltered(sum.RelationshipName);
                        ignored.Add(sum);
                        return true;
                    }
                case Exists exists: {
                        if (exists.Target is PropertyAccess existsProperty
                            && IsCollectionOf(scope, existsProperty.Name)) {
                            if (!ReferenceEquals(scope, rootEntity))
                                return false;
                            AddUnfiltered(existsProperty.Name);
                            ignored.Add(exists);
                            return true;
                        }
                        if (exists.Target is PropertyAccess)
                            return true;
                        return Walk(scope, exists.Target);
                    }
                case NotExists notExists: {
                        if (notExists.Target is PropertyAccess missingProperty
                            && IsCollectionOf(scope, missingProperty.Name)) {
                            if (!ReferenceEquals(scope, rootEntity))
                                return false;
                            AddUnfiltered(missingProperty.Name);
                            ignored.Add(notExists);
                            return true;
                        }
                        if (notExists.Target is PropertyAccess)
                            return true;
                        return Walk(scope, notExists.Target);
                    }
                case RelationshipNavigation navigation: {
                        if (IsCollectionOf(scope, navigation.RelationshipName))
                            return false;
                        if (EntityTarget(scope, navigation.RelationshipName) is { } target)
                            return Walk(target, navigation.TargetProperty);
                        return true;
                    }
                case OwnedAccess owned: {
                        if (EntityTarget(scope, owned.OwnedName) is { } target)
                            return Walk(target, owned.Inner);
                        return true;
                    }
                case AnyExpr or NoneExpr or AllExpr or CountExpr or SumExpr:
                    return false;
                default:
                    foreach (var child in current.Children.OfType<DomainExpression>())
                        if (!Walk(scope, child))
                            return false;
                    return true;
            }
        }

        if (!Walk(rootEntity, expression) || temp.Count == 0) {
            termLoads = [];
            ignoredNodes = [];
            return false;
        }
        termLoads = temp
            .Select(pair => new CollectionLoad(
                pair.Key,
                pair.Value.Item,
                pair.Value.Predicates,
                pair.Value.TakeBounds.Count == 1 ? pair.Value.TakeBounds[0] : null,
                pair.Value.Unfiltered || pair.Value.TakeBounds.Count > 1
                    || (pair.Value.Predicates.Count > 0 && pair.Value.TakeBounds.Count > 0)))
            .ToList();
        ignoredNodes = ignored;
        return true;
    }

    private static Node? BuildCountTakeBound(Node value, bool plusOne) {
        if (value is Constant { Value: long or int or short or byte or sbyte or uint or ulong or ushort } constant) {
            var raw = Convert.ToInt64(constant.Value, System.Globalization.CultureInfo.InvariantCulture);
            var clamped = plusOne
                ? raw >= int.MaxValue ? int.MaxValue : raw < 0 ? 0 : (int)(raw + 1)
                : raw <= 0 ? 0 : raw >= int.MaxValue ? int.MaxValue : (int)raw;
            return new Constant(clamped);
        }
        if (value is not (Variable or Member))
            return null;
        var intType = TypeReference.To(typeof(int));
        Node Casted(Node expression) => new TypeCast(expression, intType);
        if (plusOne) {
            return new Conditional(
                new GreaterThanOrEqual(value, new Constant((long)int.MaxValue)),
                new Constant(int.MaxValue),
                new Conditional(
                    new LessThan(value, new Constant(0L)),
                    new Constant(0),
                    Casted(new SN.Add(value, new Constant(1L)))));
        }
        return new Conditional(
            new LessThanOrEqual(value, new Constant(0L)),
            new Constant(0),
            new Conditional(
                new GreaterThanOrEqual(value, new Constant((long)int.MaxValue)),
                new Constant(int.MaxValue),
                Casted(value)));
    }

    private bool ContainsCollectionRead(Entity scope, DomainExpression current, HashSet<string> activePolicies) {
        switch (current) {
            case AnyExpr any when IsCollectionOf(scope, any.RelationshipName):
            case NoneExpr none when IsCollectionOf(scope, none.RelationshipName):
            case AllExpr all when IsCollectionOf(scope, all.RelationshipName):
            case CountExpr count when IsCollectionOf(scope, count.RelationshipName):
            case SumExpr sum when IsCollectionOf(scope, sum.RelationshipName):
                return true;
            case Exists exists when exists.Target is PropertyAccess existsProperty
                && IsCollectionOf(scope, existsProperty.Name):
                return true;
            case NotExists notExists when notExists.Target is PropertyAccess missingProperty
                && IsCollectionOf(scope, missingProperty.Name):
                return true;
            case PropertyAccess property: {
                    if (scope.Navigations.Any(n => string.Equals(n.Name, property.Name, StringComparison.Ordinal)
                        && n.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany))
                        return true;
                    if (scope.Properties.Any(p => string.Equals(p.Name, property.Name, StringComparison.Ordinal)))
                        return false;
                    var policy = scope.Policies
                        .Concat(scope.Stages.SelectMany(stage => stage.Policies))
                        .FirstOrDefault(candidate => !candidate.IsInlineGuard
                            && string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                    if (policy is null)
                        return false;
                    var key = scope.Name + "." + policy.Name;
                    if (!activePolicies.Add(key))
                        return false;
                    try {
                        return ContainsCollectionRead(scope, policy.Expression, activePolicies);
                    }
                    finally {
                        activePolicies.Remove(key);
                    }
                }
            case RelationshipNavigation navigation:
                return IsCollectionOf(scope, navigation.RelationshipName)
                    || (EntityTarget(scope, navigation.RelationshipName) is { } target
                        && ContainsCollectionRead(target, navigation.TargetProperty, activePolicies));
            default:
                return current.Children.OfType<DomainExpression>()
                    .Any(child => ContainsCollectionRead(scope, child, activePolicies));
        }
    }

    private bool ContainsNestedCollection(Entity scope, DomainExpression current, HashSet<string> activePolicies) {
        switch (current) {
            case AnyExpr any when IsCollectionOf(scope, any.RelationshipName):
            case NoneExpr none when IsCollectionOf(scope, none.RelationshipName):
            case AllExpr all when IsCollectionOf(scope, all.RelationshipName):
            case CountExpr count when IsCollectionOf(scope, count.RelationshipName):
            case SumExpr sum when IsCollectionOf(scope, sum.RelationshipName):
                return true;
            case Exists exists when exists.Target is PropertyAccess existsProperty
                && IsCollectionOf(scope, existsProperty.Name):
                return true;
            case NotExists notExists when notExists.Target is PropertyAccess missingProperty
                && IsCollectionOf(scope, missingProperty.Name):
                return true;
            case PropertyAccess property: {
                    if (scope.Navigations.Any(n => string.Equals(n.Name, property.Name, StringComparison.Ordinal)
                        && n.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany))
                        return true;
                    if (scope.Properties.Any(p => string.Equals(p.Name, property.Name, StringComparison.Ordinal)))
                        return false;
                    var policy = scope.Policies
                        .Concat(scope.Stages.SelectMany(stage => stage.Policies))
                        .FirstOrDefault(candidate => !candidate.IsInlineGuard
                            && string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                    if (policy is null)
                        return false;
                    var key = scope.Name + "." + policy.Name;
                    if (!activePolicies.Add(key))
                        return false;
                    try {
                        return ContainsNestedCollection(scope, policy.Expression, activePolicies);
                    }
                    finally {
                        activePolicies.Remove(key);
                    }
                }
            case RelationshipNavigation navigation: {
                    if (IsCollectionOf(scope, navigation.RelationshipName))
                        return true;
                    return EntityTarget(scope, navigation.RelationshipName) is { } target
                        && ContainsNestedCollection(target, navigation.TargetProperty, activePolicies);
                }
            case OwnedAccess owned:
                return EntityTarget(scope, owned.OwnedName) is { } ownedTarget
                    && ContainsNestedCollection(ownedTarget, owned.Inner, activePolicies);
            default:
                return current.Children.OfType<DomainExpression>()
                    .Any(child => ContainsNestedCollection(scope, child, activePolicies));
        }
    }

    private bool IsClientOnlyGuard(Entity entity, Action action, DomainExpression expression) =>
        IsClientOnlyExpression(entity, action, expression,
            action.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal));

    private bool IsClientOnlyExpression(Entity entity, Action action, DomainExpression expression, IReadOnlySet<string> parameters) {
        switch (expression) {
            case Literal:
            case ParameterAccess { Name: var name } when parameters.Contains(name):
                return true;
            case PropertyAccess property: {
                    if (parameters.Contains(property.Name))
                        return true;
                    if (entity.Properties.Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal))
                        || entity.Navigations.Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal))
                        || entity.Policies.Concat(entity.Stages.SelectMany(stage => stage.Policies))
                            .Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal)))
                        return false;
                    return IsEnumMemberLiteral(action, property.Name);
                }
            case MemberAccess access:
                return IsClientOnlyExpression(entity, action, access.Target, parameters);
            case FunctionCall call:
                return !_domain.Functions.Any(function => string.Equals(function.Name, call.Name, StringComparison.Ordinal))
                    && call.Arguments.All(argument => IsClientOnlyExpression(entity, action, argument, parameters));
            case Poly.DomainModeling.Ontology.And and:
                return IsClientOnlyExpression(entity, action, and.Left, parameters)
                    && IsClientOnlyExpression(entity, action, and.Right, parameters);
            case Poly.DomainModeling.Ontology.Or or:
                return IsClientOnlyExpression(entity, action, or.Left, parameters)
                    && IsClientOnlyExpression(entity, action, or.Right, parameters);
            case Poly.DomainModeling.Ontology.Not not:
                return IsClientOnlyExpression(entity, action, not.Operand, parameters);
            case Comparison comparison:
                return IsClientOnlyExpression(entity, action, comparison.Left, parameters)
                    && IsClientOnlyExpression(entity, action, comparison.Right, parameters);
            default:
                return false;
        }
    }

    private bool IsEnumMemberLiteral(Action action, string memberName) {
        foreach (var parameter in action.Parameters) {
            if (!_enumLookup.TryGetValue(parameter.Type.TypeName, out var enumType))
                continue;
            if (enumType.MemberNames.Contains(memberName, StringComparer.Ordinal))
                return true;
        }
        return false;
    }

    private LoweredExpression? TryLowerClientGuard(
        Entity entity, Action action, DomainExpression expression, LocalNames names) {
        try {
            var parameters = action.Parameters.ToDictionary(
                parameter => parameter.Name,
                parameter => (Node)new Parameter(parameter.Name),
                StringComparer.Ordinal);
            var enumNames = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in entity.Properties) {
                if (_enumLookup.ContainsKey(property.Type.TypeName))
                    enumNames[property.Name] = property.Type.TypeName;
            }
            foreach (var parameter in action.Parameters) {
                if (_enumLookup.ContainsKey(parameter.Type.TypeName))
                    enumNames[parameter.Name] = parameter.Type.TypeName;
            }
            var context = new LoweringContext(
                new ThisReference(),
                _analysis,
                _domain,
                Parameters: parameters,
                ActionParameterNames: action.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal),
                EnumPropertyNames: enumNames,
                ActionName: action.Name,
                NavigationNameResolver: name => DomainTypeMapping.ToPascalCase(name),
                IsCollectionNavigation: name => IsCollectionOf(entity, name),
                PropertyTypeResolver: name => entity.Properties
                        .FirstOrDefault(property => string.Equals(property.Name, name, StringComparison.Ordinal))?.Type.TypeName
                    ?? action.Parameters
                        .FirstOrDefault(parameter => string.Equals(parameter.Name, name, StringComparison.Ordinal))?.Type.TypeName,
                SourceEntityName: entity.Name,
                Names: names);
            return new DomainExpressionLoweringPass(context).LowerExpression(expression, new ThisReference());
        }
        catch (InvalidOperationException) {
            return null;
        }
        catch (NotSupportedException) {
            return null;
        }
    }

    /// <summary>The required-reference entry guards the entity method runs before its policy guards.</summary>
    private IReadOnlyList<Poly.DomainModeling.Ontology.Property> RequiredEntryGuardParameters(Entity entity, Action action) {
        var result = new List<Poly.DomainModeling.Ontology.Property>();
        foreach (var parameter in action.Parameters) {
            if (parameter.Constraints.Any(static constraint => constraint is OptionalConstraint))
                continue;
            if (IsValuePayloadType(parameter.Type.TypeName)
                || _enumLookup.ContainsKey(parameter.Type.TypeName)
                || TypeMappingRegistry.IsNonNullableClrValueType(StorageTypeName(parameter.Type.TypeName)))
                continue;
            if (!RequiredReferenceParameterNeedsEntryGuard(action, parameter.Name))
                continue;
            result.Add(parameter);
        }
        return result;
    }

    private bool IsValuePayloadType(string typeName) =>
        _domain.Types.OfType<ValueType>().Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || _domain.ImportedContracts.SelectMany(contract => contract.Types)
            .OfType<ValueType>()
            .Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal));

    private static bool RequiredReferenceParameterNeedsEntryGuard(Action action, string name) {
        if (action.Policies.Any(policy => DomainExpressionReferences(policy.Expression, name)))
            return true;
        return EffectsNeedEntryGuard(action.Effects, name);
    }

    private static bool EffectsNeedEntryGuard(IEnumerable<Effect> effects, string name) {
        foreach (var effect in effects) {
            switch (effect) {
                case AssignEffect assign when ExpressionNeedsEntryGuard(assign.Value, name):
                    return true;
                case ConditionalEffect conditional:
                    if (DomainExpressionReferences(conditional.Condition, name)
                        || EffectsNeedEntryGuard(conditional.ThenEffects, name)
                        || (conditional.ElseEffects is { Count: > 0 } elseEffects
                            && EffectsNeedEntryGuard(elseEffects, name)))
                        return true;
                    break;
                case CompositeEffect composite:
                    if (EffectsNeedEntryGuard(composite.Effects, name))
                        return true;
                    break;
                case ForEachEffect loop:
                    if ((loop.Where is not null && DomainExpressionReferences(loop.Where, name))
                        || EffectsNeedEntryGuard(loop.Body, name))
                        return true;
                    break;
                case CreateEntityInstance create:
                    if (create.Initializers.Any(binding => ExpressionNeedsEntryGuard(binding.Expression, name)))
                        return true;
                    break;
                case CreateEntityInRelationshipEffect createIn:
                    if (createIn.Initializers.Any(binding => ExpressionNeedsEntryGuard(binding.Expression, name)))
                        return true;
                    break;
                case InvokeActionEffect invoke:
                    if (invoke.ParameterBindings.Any(binding => ExpressionNeedsEntryGuard(binding.Expression, name)))
                        return true;
                    break;
            }
        }
        return false;
    }

    private static bool ExpressionNeedsEntryGuard(DomainExpression expression, string name) {
        if (!DomainExpressionReferences(expression, name))
            return false;
        if (expression is Poly.DomainModeling.Ontology.ParameterAccess { Name: var parameterName }
            && string.Equals(parameterName, name, StringComparison.Ordinal))
            return false;
        if (expression is Poly.DomainModeling.Ontology.PropertyAccess { Name: var propertyName }
            && string.Equals(propertyName, name, StringComparison.Ordinal))
            return false;
        return true;
    }

    private static bool DomainExpressionReferences(DomainExpression expression, string name) {
        if (expression is Poly.DomainModeling.Ontology.ParameterAccess { Name: var parameterName }
            && string.Equals(parameterName, name, StringComparison.Ordinal))
            return true;
        if (expression is Poly.DomainModeling.Ontology.PropertyAccess { Name: var propertyName }
            && string.Equals(propertyName, name, StringComparison.Ordinal))
            return true;
        if (expression is RelationshipNavigation navigation
            && string.Equals(navigation.RelationshipName, name, StringComparison.Ordinal))
            return true;
        if (expression is AnyExpr any
            && string.Equals(any.RelationshipName, name, StringComparison.Ordinal))
            return true;
        if (expression is AllExpr all
            && string.Equals(all.RelationshipName, name, StringComparison.Ordinal))
            return true;
        if (expression is NoneExpr none
            && string.Equals(none.RelationshipName, name, StringComparison.Ordinal))
            return true;
        if (expression is CountExpr count
            && string.Equals(count.RelationshipName, name, StringComparison.Ordinal))
            return true;
        if (expression is SumExpr sum
            && string.Equals(sum.RelationshipName, name, StringComparison.Ordinal))
            return true;
        foreach (var child in expression.Children) {
            if (child is DomainExpression nested && DomainExpressionReferences(nested, name))
                return true;
        }
        return false;
    }

    private static bool ReferencesEntityParameter(Node predicate, IReadOnlySet<string> parameterNames) {
        if (predicate is Variable variable && parameterNames.Contains(variable.Name))
            return true;
        foreach (var child in predicate.Children)
            if (ReferencesEntityParameter(child, parameterNames))
                return true;
        return false;
    }

    private static (string FailureKind, string Message, string ElementPath, string Guard) GuardFailure(
        Action action, Entity entity, Policy policy) {
        var elementPath = $"{entity.Name}.{action.Name}";
        if (policy.IsInlineGuard) {
            var guardText = StructuralExpressionPrinter.PrintExpression(policy.Expression);
            return ("Policy", $"'{action.Name}' blocked by guard '{guardText}'.", elementPath, guardText);
        }
        var realName = PolicyNegation.TryGetNegated(policy.Name, out var name) ? name : policy.Name;
        return ("Policy", $"'{action.Name}' blocked by policy '{realName}'.", elementPath, realName);
    }

    /// <summary>The root entity's collection navigations a term reads, including through named policies.</summary>
    private IReadOnlyList<string> RootCollectionReferences(Entity entity, DomainExpression expression) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        Walk(entity, expression);
        return [.. names];

        void Walk(Entity scope, DomainExpression current) {
            switch (current) {
                case AnyExpr any:
                    if (IsCollectionOf(scope, any.RelationshipName))
                        names.Add(any.RelationshipName);
                    if (EntityTarget(scope, any.RelationshipName) is { } anyTarget)
                        Walk(anyTarget, any.Body);
                    return;
                case NoneExpr none:
                    if (IsCollectionOf(scope, none.RelationshipName))
                        names.Add(none.RelationshipName);
                    if (EntityTarget(scope, none.RelationshipName) is { } noneTarget)
                        Walk(noneTarget, none.Body);
                    return;
                case AllExpr all:
                    if (IsCollectionOf(scope, all.RelationshipName))
                        names.Add(all.RelationshipName);
                    if (EntityTarget(scope, all.RelationshipName) is { } allTarget)
                        Walk(allTarget, all.Body);
                    return;
                case CountExpr count:
                    if (IsCollectionOf(scope, count.RelationshipName))
                        names.Add(count.RelationshipName);
                    if (count.Body is not null && EntityTarget(scope, count.RelationshipName) is { } countTarget)
                        Walk(countTarget, count.Body);
                    return;
                case SumExpr sum:
                    if (IsCollectionOf(scope, sum.RelationshipName))
                        names.Add(sum.RelationshipName);
                    return;
                case PropertyAccess property:
                    if (scope.Properties.All(p => !string.Equals(p.Name, property.Name, StringComparison.Ordinal))
                        && scope.Policies.FirstOrDefault(p => !p.IsInlineGuard
                            && string.Equals(p.Name, property.Name, StringComparison.Ordinal)) is { } policy
                        && active.Add(scope.Name + "." + policy.Name)) {
                        try {
                            Walk(scope, policy.Expression);
                        }
                        finally {
                            active.Remove(scope.Name + "." + policy.Name);
                        }
                    }
                    return;
                default:
                    foreach (var child in current.Children.OfType<DomainExpression>())
                        Walk(scope, child);
                    return;
            }
        }
    }

    private bool IsCollectionOf(Entity entity, string relationshipName) =>
        entity.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, relationshipName, StringComparison.Ordinal)) is { } relationship
        && relationship.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;

    private Entity? EntityTarget(Entity entity, string relationshipName) {
        var target = entity.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, relationshipName, StringComparison.Ordinal))?.Target.TypeName;
        return target is null
            ? null
            : _domain.Types.OfType<Entity>().FirstOrDefault(e =>
                string.Equals(e.Name, target, StringComparison.Ordinal));
    }
    private static Node GuardFailureReturn(Node resultType, SqlGuardTerm term) =>
        new Return(new Invoke(new Member(resultType, "Failure"),
            new Invoke(new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), term.FailureKind),
                new Constant(term.Message),
                new Constant(term.ElementPath),
                new Constant(term.Guard))));

    private bool IsReadOnlyBehaviorAction(Entity entity, BehaviorAction action) {
        var definitions = entity.Actions
            .Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .Where(candidate => string.Equals(candidate.Name, action.Name, StringComparison.Ordinal))
            .ToList();
        return definitions.Count > 0 && definitions.All(definition => IsReadOnlyEffects(definition.Effects));
    }

    private static bool IsReadOnlyEffects(IReadOnlyList<Effect> effects) => effects.All(IsReadOnlyEffect);

    private static bool IsReadOnlyEffect(Effect effect) => effect switch {
        ConditionalEffect conditional => IsReadOnlyEffects(conditional.ThenEffects)
            && IsReadOnlyEffects(conditional.ElseEffects ?? []),
        CompositeEffect composite => IsReadOnlyEffects(composite.Effects),
        ForEachEffect loop => IsReadOnlyEffects(loop.Body),
        AssignEffect => false,
        CreateEntityInstance => false,
        CreateEntityInRelationshipEffect => false,
        LinkEffect => false,
        UnlinkEffect => false,
        StageTransitionEffect => false,
        InvokeActionEffect => false,
        ForEachInvokeEffect => false,
        _ => false,
    };
}
