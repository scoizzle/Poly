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

// MinimalApiGenerator (GuardSql) — the action handler loads the row once by route key and the entity
// method is the single state/collection guard evaluator, returning the exact typed failure. Only the
// leading parameter-only guards are evaluated in C# before the query so a bad payload never loses to
// a missing row; value-payload, required entry and entity-reference key guards keep that precedence.
public sealed partial class MinimalApiGenerator {
    private sealed record GuardCollectionInclude(string Navigation, Parameter Item, Node? Predicate, Node? TakeBound);

    /// <summary>One read of a guarded collection: the rows matching <see cref="Predicate"/> (every row
    /// when null), of which the read needs at most <see cref="TakeBound"/> (all when null).</summary>
    private sealed record CollectionLoadTerm(Node? Predicate, Node? TakeBound);

    private sealed record CollectionLoad(
        string Navigation, Parameter Item, IReadOnlyList<CollectionLoadTerm> Terms, bool Unfiltered);

    private sealed class CollectionLoadAccumulator(Parameter item) {
        public Parameter Item { get; } = item;
        public List<CollectionLoadTerm> Terms { get; } = [];
        public bool Unfiltered { get; set; }
    }

    private sealed record GuardCollectionPlan(
        IReadOnlySet<DomainExpression> IgnoredNodes,
        IReadOnlySet<DomainExpression> IgnoredEffectConditionNodes,
        IReadOnlyList<GuardCollectionInclude> CollectionIncludes,
        IReadOnlyList<NormalizedDateTimeParameter> NormalizedDateTimes);

    private sealed record ActionGuardPlan(Action Definition, bool HasStageGate);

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
                (nameof(Poly.DomainModeling.Lowering.FailureKind.Stage),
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

    /// <summary>The unique action definition a handler can pre-validate, and whether a stage gate precedes its policies.</summary>
    private ActionGuardPlan? FindActionGuardPlan(Entity entity, BehaviorAction action) {
        if (ResolveActionDefinition(entity, action) is not { } resolved)
            return null;
        return new ActionGuardPlan(resolved.Definition, resolved.HasStageGate);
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
                    if (!TryGetEffectiveProperty(scope, property.Name, out _)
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

    /// <summary>
    /// Derives filtered/bounded collection includes from the action's collection guards so the single
    /// route-key load does not fetch an entire guarded collection when only the guard's matching rows or
    /// count bound matter. Nodes a term cannot translate stay unignored so the read plan keeps a full load.
    /// </summary>
    private GuardCollectionPlan? FindGuardCollectionPlan(Entity entity, BehaviorAction action,
        IEnumerable<string>? reservedNames = null, IReadOnlySet<DomainExpression>? decided = null) {
        if (ResolveActionDefinition(entity, action) is not { } resolved)
            return null;
        var definition = resolved.Definition;
        var effectConditions = EffectConditions(definition.Effects).ToList();
        if (definition.Policies.Count == 0 && !resolved.HasStageGate
            && !(resolved.StageName is not null && resolved.Stage?.Policies.Count > 0)
            && !(resolved.StageName is null && resolved.StageEnumTypeName is not null
                && entity.Stages.Any(stage => stage.Policies.Count > 0))
            && effectConditions.Count == 0)
            return null;

        var parameterEntities = ParameterEntitiesOf(definition);
        var usedParameterNames = GuardLocalNames(definition, reservedNames);
        var normalizedDateTimes = new List<NormalizedDateTimeParameter>();
        var parameterValues = BuildPolicyParameterValues(
            definition, parameterEntities, usedParameterNames, normalizedDateTimes);
        // A term the entity method never evaluates, or one the handler already decides in SQL (an aggregate fact
        // the facts method takes), loads nothing.
        var skipped = new HashSet<DomainExpression>(
            ActionAggregateFacts.VacuousGuardOperands(_domain, entity, definition, _analysis),
            Poly.Interpretation.ReferenceEqualityComparer.Instance);
        if (decided is not null)
            skipped.UnionWith(decided);
        IReadOnlySet<DomainExpression> vacuous = skipped;
        var ignored = new HashSet<DomainExpression>(vacuous, Poly.Interpretation.ReferenceEqualityComparer.Instance);
        var collectionLoads = new Dictionary<string, CollectionLoadAccumulator>(StringComparer.Ordinal);
        var subject = new Variable("x");
        foreach (var spec in GuardSpecs(entity, resolved)) {
            if (spec.Expression is null)
                continue;
            if (!spec.AlwaysState && spec.StageCondition is null
                && ActionArgumentValidation.IsClientOnlyGuard(entity, definition, _domain, _analysis, spec.Expression))
                continue;
            if (RootCollectionReferences(entity, spec.Expression).Count == 0)
                continue;
            if (TryDeriveCollectionIncludes(
                    entity, spec.Expression, subject, parameterValues, parameterEntities,
                    collectionLoads, usedParameterNames, vacuous, out var termLoads, out var termIgnored)) {
                foreach (var node in termIgnored)
                    ignored.Add(node);
                MergeCollectionLoads(collectionLoads, termLoads);
            }
        }
        // An effect condition reads the loaded rows as they are when no effect of the action can
        // change that relationship first, so it bounds its read exactly like a guard term.
        var effectIgnored = new HashSet<DomainExpression>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        if (decided is not null)
            effectIgnored.UnionWith(decided);
        if (effectConditions.Count > 0 && ActionAggregateFacts.EffectMutatedRelationships(definition.Effects) is { } mutated) {
            foreach (var condition in effectConditions) {
                var references = RootCollectionReferences(entity, condition);
                if (references.Count == 0 || references.Any(mutated.Contains))
                    continue;
                if (TryDeriveCollectionIncludes(
                        entity, condition, subject, parameterValues, parameterEntities,
                        collectionLoads, usedParameterNames, vacuous: decided, out var termLoads, out var termIgnored)) {
                    foreach (var node in termIgnored)
                        effectIgnored.Add(node);
                    MergeCollectionLoads(collectionLoads, termLoads);
                }
            }
        }
        if (ignored.Count == 0 && effectIgnored.Count == 0)
            return null;
        var collectionIncludes = collectionLoads
            .Select(pair => MergedInclude(pair.Key, pair.Value))
            .ToList();
        return new GuardCollectionPlan(ignored, effectIgnored, collectionIncludes, normalizedDateTimes);
    }

    /// <summary>
    /// The one include that serves every read of a navigation. A single read keeps its filter and
    /// bound. Bare count reads with constant bounds share the largest bound. Filtered reads share the
    /// disjunction of their filters without a bound: a row limit on the union could drop the rows one
    /// read needs. Anything else loads the whole collection.
    /// </summary>
    private static GuardCollectionInclude MergedInclude(string navigation, CollectionLoadAccumulator load) {
        var terms = load.Terms;
        if (load.Unfiltered || terms.Count == 0)
            return new GuardCollectionInclude(navigation, load.Item, null, null);
        if (terms.Count == 1)
            return new GuardCollectionInclude(navigation, load.Item, terms[0].Predicate, terms[0].TakeBound);
        if (terms.All(term => term.Predicate is null)) {
            return terms.All(term => term.TakeBound is Constant { Value: int })
                ? new GuardCollectionInclude(navigation, load.Item, null,
                    new Constant(terms.Max(term => (int)((Constant)term.TakeBound!).Value!)))
                : new GuardCollectionInclude(navigation, load.Item, null, null);
        }
        if (terms.Any(term => term.Predicate is null))
            return new GuardCollectionInclude(navigation, load.Item, null, null);
        return new GuardCollectionInclude(navigation, load.Item,
            terms.Select(term => term.Predicate!).Aggregate((left, right) => (Node)new SN.Or(left, right)),
            null);
    }

    private static void MergeCollectionLoads(
        Dictionary<string, CollectionLoadAccumulator> global,
        IReadOnlyList<CollectionLoad> termLoads) {
        foreach (var load in termLoads) {
            if (!global.TryGetValue(load.Navigation, out var accumulator)) {
                accumulator = new CollectionLoadAccumulator(load.Item);
                global[load.Navigation] = accumulator;
            }
            if (load.Unfiltered)
                accumulator.Unfiltered = true;
            else
                accumulator.Terms.AddRange(load.Terms);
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
        IReadOnlySet<DomainExpression>? vacuous,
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

        bool AddPredicate(string relationshipName, Entity target, DomainExpression body, bool allowPartialConjunction,
            Node? takeBound = null) {
            if (ContainsNestedCollection(target, body, new HashSet<string>(StringComparer.Ordinal)))
                return false;
            var navigation = DomainTypeMapping.ToPascalCase(relationshipName);
            if (globalLoads.TryGetValue(navigation, out var existing) && existing.Unfiltered)
                return true;
            var accumulator = AccumulatorFor(navigation);
            if (accumulator.Unfiltered)
                return true;
            var predicate = TryTranslateGuardCollectionBody(
                rootEntity, rootSubject, target, accumulator.Item, body, parameterValues, parameterEntities);
            if (predicate is null && allowPartialConjunction) {
                // any/none over a conjunction only needs every row that can satisfy the whole body.
                // Filtering by the conjunction's translatable terms keeps a superset of matching rows,
                // so the entity action still evaluates the exact guard over loaded rows. A row limit
                // on that superset could keep only rows that fail the rest of the body.
                predicate = TryTranslateGuardCollectionConjunction(
                    rootEntity, rootSubject, target, accumulator.Item, body, parameterValues, parameterEntities);
                takeBound = null;
            }
            if (predicate is null)
                return false;
            accumulator.Terms.Add(new CollectionLoadTerm(predicate, takeBound));
            return true;
        }

        bool AddTakeBound(string relationshipName, Node bound) {
            var navigation = DomainTypeMapping.ToPascalCase(relationshipName);
            if (globalLoads.TryGetValue(navigation, out var existing) && existing.Unfiltered)
                return true;
            var accumulator = AccumulatorFor(navigation);
            if (accumulator.Unfiltered)
                return true;
            accumulator.Terms.Add(new CollectionLoadTerm(null, bound));
            return true;
        }

        bool AddUnfiltered(string relationshipName) {
            AccumulatorFor(DomainTypeMapping.ToPascalCase(relationshipName)).Unfiltered = true;
            return true;
        }

        // `count c [where p] <op> n` only needs min(count, n or n+1) matching rows: the comparison has
        // the same outcome over that many rows as over all of them.
        bool TryAddCountComparison(Comparison comparison) {
            CountExpr? count = null;
            DomainExpression? other = null;
            ComparisonKind kind = comparison.Kind;
            if (comparison.Left is CountExpr leftCount && IsCollectionOf(scopeRoot, leftCount.RelationshipName)) {
                count = leftCount;
                other = comparison.Right;
            }
            else if (comparison.Right is CountExpr rightCount && IsCollectionOf(scopeRoot, rightCount.RelationshipName)) {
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
            // EF cannot translate a filtered include's row limit correlated to the root row.
            if (translated is null || translated.Kind != SqlValueKind.Integer || translated.Nullable
                || translated.Node is Member)
                return false;
            var plusOne = kind is ComparisonKind.Equal or ComparisonKind.NotEqual
                or ComparisonKind.GreaterThan or ComparisonKind.LessThanOrEqual;
            var bound = BuildCountTakeBound(translated.Node, plusOne);
            if (bound is null)
                return false;
            if (count.Body is null) {
                if (!AddTakeBound(count.RelationshipName, bound))
                    return false;
            }
            else if (EntityTarget(rootEntity, count.RelationshipName) is not { } target
                || !AddPredicate(count.RelationshipName, target, count.Body, allowPartialConjunction: false, bound)) {
                return false;
            }
            ignored.Add(count);
            return true;
        }

        bool Walk(Entity scope, DomainExpression current) {
            if (vacuous is not null && vacuous.Contains(current))
                return true;
            switch (current) {
                case PropertyAccess property: {
                        if (scope.Navigations.Any(n => string.Equals(n.Name, property.Name, StringComparison.Ordinal))
                            || TryGetEffectiveProperty(scope, property.Name, out _))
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
                    when vacuous is not null && (vacuous.Contains(comparison.Left) || vacuous.Contains(comparison.Right)): {
                        // A count the entity never evaluates, or one the handler projects, bounds no load.
                        foreach (var child in comparison.Children.OfType<DomainExpression>())
                            if (!Walk(scope, child))
                                return false;
                        return true;
                    }
                case Comparison comparison
                    when (comparison.Left is CountExpr { Body: null } leftBare
                            && IsCollectionOf(rootEntity, leftBare.RelationshipName))
                        || (comparison.Right is CountExpr { Body: null } rightBare
                            && IsCollectionOf(rootEntity, rightBare.RelationshipName)):
                    return TryAddCountComparison(comparison);
                case Comparison comparison
                    when ReferenceEquals(scope, rootEntity)
                        && ((comparison.Left is CountExpr { Body: not null } leftFiltered
                                && IsCollectionOf(rootEntity, leftFiltered.RelationshipName))
                            || (comparison.Right is CountExpr { Body: not null } rightFiltered
                                && IsCollectionOf(rootEntity, rightFiltered.RelationshipName))): {
                        if (TryAddCountComparison(comparison))
                            return true;
                        foreach (var child in comparison.Children.OfType<DomainExpression>())
                            if (!Walk(scope, child))
                                return false;
                        return true;
                    }
                case AnyExpr any when IsCollectionOf(scope, any.RelationshipName): {
                        if (!ReferenceEquals(scope, rootEntity)
                            || EntityTarget(scope, any.RelationshipName) is not { } target
                            || !AddPredicate(any.RelationshipName, target, any.Body, allowPartialConjunction: true,
                                new Constant(1)))
                            return false;
                        ignored.Add(any);
                        return true;
                    }
                case NoneExpr none when IsCollectionOf(scope, none.RelationshipName): {
                        if (!ReferenceEquals(scope, rootEntity)
                            || EntityTarget(scope, none.RelationshipName) is not { } target
                            || !AddPredicate(none.RelationshipName, target, none.Body, allowPartialConjunction: true,
                                new Constant(1)))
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
                                || !AddPredicate(count.RelationshipName, target, count.Body, allowPartialConjunction: false))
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
            .Select(pair => new CollectionLoad(pair.Key, pair.Value.Item, pair.Value.Terms, pair.Value.Unfiltered))
            .ToList();
        ignoredNodes = ignored;
        return true;
    }

    private Node? TryTranslateGuardCollectionConjunction(
        Entity rootEntity,
        Node rootSubject,
        Entity targetEntity,
        Node targetSubject,
        DomainExpression expression,
        IReadOnlyDictionary<string, SqlValue> parameterValues,
        IReadOnlyDictionary<string, Entity> parameterEntities) {
        var conjuncts = new List<DomainExpression>();
        CollectConjuncts(expression, conjuncts);
        if (conjuncts.Count < 2)
            return null;
        Node? combined = null;
        foreach (var conjunct in conjuncts) {
            var translated = TryTranslateGuardCollectionBody(
                rootEntity, rootSubject, targetEntity, targetSubject, conjunct, parameterValues, parameterEntities);
            if (translated is null)
                continue;
            combined = combined is null ? translated : new SN.And(combined, translated);
        }
        return combined;
    }

    private static void CollectConjuncts(DomainExpression expression, List<DomainExpression> into) {
        if (expression is Poly.DomainModeling.Ontology.And and) {
            CollectConjuncts(and.Left, into);
            CollectConjuncts(and.Right, into);
            return;
        }
        into.Add(expression);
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
                    if (TryGetEffectiveProperty(scope, property.Name, out _))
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
                    if (TryGetEffectiveProperty(scope, property.Name, out _))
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


    private bool IsReadOnlyBehaviorAction(Entity entity, BehaviorAction action) {
        var definitions = entity.Actions
            .Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .Where(candidate => string.Equals(candidate.Name, action.Name, StringComparison.Ordinal))
            .ToList();
        return definitions.Count > 0 && definitions.All(definition => IsReadOnlyEffects(entity, definition.Effects));
    }

    private bool IsReadOnlyEffects(Entity entity, IReadOnlyList<Effect> effects) =>
        effects.All(effect => IsReadOnlyEffect(entity, effect));

    private bool IsReadOnlyEffect(Entity entity, Effect effect) => effect switch {
        ConditionalEffect conditional => IsReadOnlyEffects(entity, conditional.ThenEffects)
            && IsReadOnlyEffects(entity, conditional.ElseEffects ?? []),
        CompositeEffect composite => IsReadOnlyEffects(entity, composite.Effects),
        ForEachEffect loop => IsReadOnlyEffects(entity, loop.Body),
        AssignEffect => false,
        CreateEntityInstance => false,
        CreateEntityInRelationshipEffect => false,
        LinkEffect => false,
        UnlinkEffect => false,
        StageTransitionEffect => false,
        InvokeActionEffect invoke when _analysis.GetMetadata<CrossDomainInvokeMetadata>(invoke) is { } cross =>
            cross.Action.IsReadOnly,
        InvokeActionEffect => false,
        ForEachInvokeEffect => false,
        _ => false,
    };
}
