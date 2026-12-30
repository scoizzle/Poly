using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Extensions.Storage;

/// <summary>
/// Storage analysis pass that computes every guard/policy/aggregate-fact SQL translation decision once
/// and publishes <see cref="SqlGuardPlanMetadata"/> on the domain. It consumes <see cref="StorageMappingMetadata"/>
/// and the core <see cref="ActionEntryPlanMetadata"/>, plus entity direct-relationship facts; model-only
/// sessions without a storage library never register it. Refusals are recorded as typed facts, never
/// diagnostics, so existing in-memory fallback behavior is unchanged.
/// </summary>
public sealed class GuardSqlPass : INodeAnalyzer {
    public const string Id = "GuardSqlPass";
    public string PassName => Id;

    public IReadOnlyList<Type> Requires => [
        typeof(StorageMappingMetadata),
        typeof(ActionEntryPlanMetadata),
        typeof(DirectRelationshipMetadata),
    ];

    public IReadOnlyList<Type> Produces => [typeof(SqlGuardPlanMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(node);
        if (node is not Domain domain)
            return;

        var storage = context.RequireMetadata<StorageMappingMetadata>(domain).Storage;
        var typeMaps = RuntimeAnalysisCache.Session(domain).StorageTypeMaps;
        var env = new Environment(domain, storage, context, typeMaps);

        var actions = new List<SqlGuardActionPlan>();
        var policies = new List<SqlGuardPolicyPlan>();
        var guards = new List<SqlGuardGuardPlan>();
        var facts = new List<SqlGuardFactPlan>();
        var hydration = new List<SqlGuardHydrationRequirement>();

        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var policy in entity.Policies)
                PublishPolicy(entity, null, policy);
            foreach (var stage in entity.Stages)
                foreach (var policy in stage.Policies)
                    PublishPolicy(entity, stage.Name, policy);

            foreach (var action in entity.Actions)
                PublishAction(entity, action);
            foreach (var stage in entity.Stages)
                foreach (var action in stage.Actions)
                    PublishAction(entity, action);
        }

        context.SetMetadata(domain, new SqlGuardPlanMetadata(
            new SqlGuardPlan(actions, policies, guards, facts) { HydrationRequirements = hydration }));

        void PublishPolicy(Entity entity, string? stageName, Policy policy) {
            var translation = env.TranslatePredicate(entity.Name, policy.Expression, targetEntityName: null);
            var policyPlan = new SqlGuardPolicyPlan(entity, policy, stageName, translation);
            policies.Add(policyPlan);
            var paths = NavigationPaths(entity, policy.Expression);
            var path = DomainElementPath.Resolve(domain, policy);
            guards.Add(new SqlGuardGuardPlan(
                entity,
                ActionName: null,
                stageName,
                stageName is null ? SqlGuardSiteKind.EntityPolicyQuery : SqlGuardSiteKind.StagePolicyQuery,
                PolicyName: policy.Name,
                GuardName: policy.Name,
                path,
                policy.Expression,
                translation.Predicate,
                translation.Refusal,
                paths));
            if (translation.Refusal is not null) {
                hydration.Add(new SqlGuardHydrationRequirement(
                    entity.Name, null, stageName,
                    stageName is null ? SqlGuardSiteKind.EntityPolicyQuery : SqlGuardSiteKind.StagePolicyQuery,
                    policy.Name, null, path, paths, translation.Refusal));
            }
        }

        void PublishAction(Entity entity, Action action) {
            var entryPlan = context.RequireMetadata<ActionEntryPlanMetadata>(action).Plan;
            var parameters = BuildParameters(action, env);
            var bindings = env.Bind(parameters);
            var translations = new List<SqlGuardTranslation>();
            var seenTranslations = new HashSet<TranslationIdentity>();
            var actionGuards = new List<SqlGuardGuardPlan>();
            var actionFacts = new List<SqlGuardFactPlan>();
            var actionHydration = new List<SqlGuardHydrationRequirement>();

            void AddTranslation(SqlGuardTranslation translation) {
                if (seenTranslations.Add(new TranslationIdentity(translation.TargetEntityName, translation.Kind, translation.Expression)))
                    translations.Add(translation);
            }

            var rootPredicates = new List<(DomainExpression Expression, IReadOnlyDictionary<string, GuardNumericBounds>? Bounds, SqlGuardTranslation Translation)>();

            SqlGuardTranslation RootPredicate(
                DomainExpression expression, IReadOnlyDictionary<string, GuardNumericBounds>? bounds) {
                foreach (var cached in rootPredicates)
                    if (ReferenceEquals(cached.Expression, expression) && ReferenceEquals(cached.Bounds, bounds))
                        return cached.Translation;
                var result = env.TranslatePredicate(
                    entity.Name, expression, targetEntityName: null, parameters, bindings: bindings,
                    parameterBounds: bounds);
                rootPredicates.Add((expression, bounds, result));
                return result;
            }

            // Action policy guards apply across stage contexts; publish each once. A guard's parameter
            // bounds come only from guards the entity method evaluates before it.
            var actionParameterBounds = InitialParameterBounds(action);
            foreach (var guard in entryPlan.ActionPolicyGuards) {
                if (guard.Expression is null)
                    continue;
                var bounds = SnapshotBounds(actionParameterBounds);
                var translation = RootPredicate(guard.Expression, bounds);
                actionGuards.Add(GuardEntry(
                    entryPlan.StageName, SqlGuardSiteKind.ActionPolicy, guard, translation,
                    NavigationPaths(entity, guard.Expression)));
                RefineParameterBounds(actionParameterBounds, guard.Expression, entity, domain, context);
            }
            foreach (var stageContext in entryPlan.StageContexts) {
                var stageParameterBounds = SnapshotBounds(actionParameterBounds);
                foreach (var guard in stageContext.StagePolicyGuards) {
                    if (guard.Expression is null)
                        continue;
                    var bounds = SnapshotBounds(stageParameterBounds);
                    var translation = RootPredicate(guard.Expression, bounds);
                    actionGuards.Add(GuardEntry(
                        stageContext.StageName, SqlGuardSiteKind.StagePolicy, guard, translation,
                        NavigationPaths(entity, guard.Expression)));
                    RefineParameterBounds(stageParameterBounds, guard.Expression, entity, domain, context);
                }
            }

            // Publish only the expression translations QueryLoadPlanPass actually queries: collection
            // quantifier bodies (and their flattened conjunction conjuncts) at the item scope, and the
            // non-Count operand of a root-level Count comparison. Guard/fact/policy decisions are
            // already published on Guards/Facts/Policies, so translating every subexpression here was
            // pure allocation and dominated this pass.
            var collectionTranslations = new List<(DomainExpression Expression, Entity Scope)>();
            var countValueTranslations = new List<DomainExpression>();
            var seenCollectionTranslations = new HashSet<TranslationIdentity>();
            var seenCountValues = new HashSet<TranslationIdentity>();

            void AddCollectionTranslation(DomainExpression expression, Entity scope) {
                if (seenCollectionTranslations.Add(new TranslationIdentity(
                        scope.Name, SqlGuardTranslationKind.Predicate, expression)))
                    collectionTranslations.Add((expression, scope));
            }

            void AddConjunctionLeaves(DomainExpression expression, Entity target) {
                if (expression is not Poly.DomainModeling.Ontology.And)
                    return;
                foreach (var conjunct in FlattenConjuncts(expression))
                    AddCollectionTranslation(conjunct, target);
            }

            void AddCountValueTranslation(DomainExpression expression) {
                if (seenCountValues.Add(new TranslationIdentity(
                        null, SqlGuardTranslationKind.Value, expression)))
                    countValueTranslations.Add(expression);
            }

            void CollectQuantifier(DomainExpression body, Entity target, HashSet<string> activePolicies) {
                AddCollectionTranslation(body, target);
                AddConjunctionLeaves(body, target);
                Collect(body, target, activePolicies);
            }

            foreach (var guard in entryPlan.ActionPolicyGuards)
                if (guard.Expression is not null)
                    Collect(guard.Expression, entity, new HashSet<string>(StringComparer.Ordinal));
            foreach (var stageContext in entryPlan.StageContexts)
                foreach (var guard in stageContext.StagePolicyGuards)
                    if (guard.Expression is not null)
                        Collect(guard.Expression, entity, new HashSet<string>(StringComparer.Ordinal));
            foreach (var condition in EffectConditions(action.Effects))
                Collect(condition, entity, new HashSet<string>(StringComparer.Ordinal));
            foreach (var fact in entryPlan.AggregateCandidates)
                Collect(fact.Expression, entity, new HashSet<string>(StringComparer.Ordinal));

            var itemSubject = new Parameter(SqlGuardPlan.CanonicalItemParameterName);
            foreach (var (expression, scope) in collectionTranslations) {
                var predicate = env.TranslatePredicate(
                    entity.Name, expression, scope.Name, parameters, itemSubject, bindings);
                AddTranslation(predicate);
            }
            foreach (var expression in countValueTranslations) {
                var value = env.TranslateValue(entity.Name, expression, parameters, bindings: bindings);
                AddTranslation(value);
            }

            var actionPath = DomainElementPath.Resolve(domain, action);
            foreach (var fact in entryPlan.AggregateCandidates) {
                var (value, refusal) = TranslateFact(entity, fact);
                var paths = FactNavigationPaths(entity, fact);
                var factPlan = new SqlGuardFactPlan(
                    entity,
                    action,
                    entryPlan.StageName,
                    fact,
                    actionPath,
                    value,
                    refusal,
                    paths);
                actionFacts.Add(factPlan);
                facts.Add(factPlan);
                if (refusal is not null) {
                    var requirement = new SqlGuardHydrationRequirement(
                        entity.Name, action.Name, entryPlan.StageName, SqlGuardSiteKind.AggregateFact,
                        null, fact.ParameterName, actionPath, paths, refusal);
                    actionHydration.Add(requirement);
                    hydration.Add(requirement);
                }
            }

            foreach (var guard in actionGuards)
                guards.Add(guard);
            actions.Add(new SqlGuardActionPlan(
                entity, action, entryPlan.StageName, parameters, translations, actionGuards, actionFacts) {
                HydrationRequirements = actionHydration,
            });

            SqlGuardGuardPlan GuardEntry(string? stageName, SqlGuardSiteKind kind, ActionEntryGuard guard,
                SqlGuardTranslation translation, IReadOnlyList<string> paths) {
                var entry = new SqlGuardGuardPlan(
                    entity,
                    action.Name,
                    stageName,
                    kind,
                    guard.Policy?.Name,
                    guard.GuardName ?? guard.Guard ?? kind.ToString(),
                    guard.ElementPath,
                    guard.Expression!,
                    translation.Predicate,
                    translation.Refusal,
                    paths);
                if (translation.Refusal is not null) {
                    var requirement = new SqlGuardHydrationRequirement(
                        entity.Name, action.Name, stageName, kind,
                        entry.GuardName, null, entry.ElementPath, paths, translation.Refusal);
                    actionHydration.Add(requirement);
                    hydration.Add(requirement);
                }
                return entry;
            }

            (SqlGuardValue? Value, SqlGuardRefusal? Refusal) TranslateFact(Entity rootEntity, ActionAggregateFact fact) {
                if (fact.Kind != ActionAggregateFactKind.ReferenceScalar) {
                    var factTranslation = env.TranslateValue(rootEntity.Name, fact.Expression, parameters, bindings: bindings);
                    return (factTranslation.Value, factTranslation.Refusal);
                }
                var relationship = rootEntity.Navigations.FirstOrDefault(navigation =>
                    string.Equals(navigation.Name, fact.RelationshipName, StringComparison.Ordinal));
                var target = relationship is null
                    ? null
                    : domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, relationship.Target.TypeName, StringComparison.Ordinal));
                if (target is null || fact.ReferenceMember is null) {
                    return (null, new SqlGuardRefusal(
                        SqlGuardRefusalKind.AggregateFactNotPromised,
                        $"Aggregate fact '{fact.ParameterName}' has no resolvable reference target or member."));
                }
                DomainExpression expression;
                if (fact.ReferenceIsPolicy) {
                    var policy = target.Policies.Concat(target.Stages.SelectMany(stage => stage.Policies))
                        .FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, fact.ReferenceMember, StringComparison.Ordinal));
                    if (policy is null) {
                        return (null, new SqlGuardRefusal(
                            SqlGuardRefusalKind.AggregateFactNotPromised,
                            $"Aggregate fact '{fact.ParameterName}' references missing policy '{fact.ReferenceMember}'."));
                    }
                    expression = policy.Expression;
                }
                else {
                    expression = new PropertyAccess(fact.ReferenceMember);
                }
                var subject = new Member(new Variable(SqlGuardPlan.RootSubjectName),
                    DomainTypeMapping.ToPascalCase(fact.RelationshipName));
                var referenceTranslation = env.TranslateValue(
                    target.Name, expression, parameters, rootSubject: subject, bindings: bindings);
                return (referenceTranslation.Value, referenceTranslation.Refusal);
            }

            void Collect(DomainExpression expression, Entity scope, HashSet<string> activePolicies) {
                switch (expression) {
                    case AnyExpr any when RelationshipTarget(scope, any.RelationshipName) is { } target:
                        CollectQuantifier(any.Body, target, activePolicies);
                        return;
                    case NoneExpr none when RelationshipTarget(scope, none.RelationshipName) is { } target:
                        CollectQuantifier(none.Body, target, activePolicies);
                        return;
                    case AllExpr all when RelationshipTarget(scope, all.RelationshipName) is { } target:
                        CollectQuantifier(all.Body, target, activePolicies);
                        return;
                    case CountExpr count when RelationshipTarget(scope, count.RelationshipName) is { } target:
                        if (count.Body is not null)
                            CollectQuantifier(count.Body, target, activePolicies);
                        return;
                    case SumExpr:
                        return;
                    case Comparison comparison when ReferenceEquals(scope, entity):
                        if (comparison.Left is CountExpr leftCount
                            && IsCollectionNavigation(scope, leftCount.RelationshipName))
                            AddCountValueTranslation(comparison.Right);
                        else if (comparison.Right is CountExpr rightCount
                            && IsCollectionNavigation(scope, rightCount.RelationshipName))
                            AddCountValueTranslation(comparison.Left);
                        break;
                    case RelationshipNavigation navigation: {
                            var relationship = scope.Navigations.FirstOrDefault(n =>
                                string.Equals(n.Name, navigation.RelationshipName, StringComparison.Ordinal));
                            if (relationship is null || relationship.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany)
                                return;
                            if (env.FindEntity(relationship.Target.TypeName) is { } target)
                                Collect(navigation.TargetProperty, target, activePolicies);
                            return;
                        }
                    case OwnedAccess owned: {
                            if (RelationshipTarget(scope, owned.OwnedName) is { } target)
                                Collect(owned.Inner, target, activePolicies);
                            return;
                        }
                    case PropertyAccess property: {
                            if (scope.Navigations.Any(n => string.Equals(n.Name, property.Name, StringComparison.Ordinal))
                                || DirectRelationshipFacts.TryGetProperty(domain, scope, property.Name, context, out _))
                                return;
                            var policy = scope.Policies
                                .Concat(scope.Stages.SelectMany(stage => stage.Policies))
                                .FirstOrDefault(candidate => !candidate.IsInlineGuard
                                    && string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                            if (policy is null)
                                return;
                            var key = scope.Name + "." + policy.Name;
                            if (!activePolicies.Add(key))
                                return;
                            try {
                                Collect(policy.Expression, scope, activePolicies);
                            }
                            finally {
                                activePolicies.Remove(key);
                            }
                            return;
                        }
                    default:
                        break;
                }
                foreach (var child in expression.Children.OfType<DomainExpression>())
                    Collect(child, scope, activePolicies);
            }
        }

        IReadOnlyList<string> NavigationPaths(Entity root, DomainExpression expression) {
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void AddPath(string path) {
                if (seen.Add(path))
                    paths.Add(path);
            }
            void Walk(Entity scope, DomainExpression current, string prefix, HashSet<string> activePolicies) {
                switch (current) {
                    case AnyExpr any:
                        if (RelationshipTarget(scope, any.RelationshipName) is { } anyTarget) {
                            var path = Join(prefix, any.RelationshipName);
                            AddPath(path);
                            Walk(anyTarget, any.Body, path, activePolicies);
                        }
                        return;
                    case NoneExpr none:
                        if (RelationshipTarget(scope, none.RelationshipName) is { } noneTarget) {
                            var path = Join(prefix, none.RelationshipName);
                            AddPath(path);
                            Walk(noneTarget, none.Body, path, activePolicies);
                        }
                        return;
                    case AllExpr all:
                        if (RelationshipTarget(scope, all.RelationshipName) is { } allTarget) {
                            var path = Join(prefix, all.RelationshipName);
                            AddPath(path);
                            Walk(allTarget, all.Body, path, activePolicies);
                        }
                        return;
                    case CountExpr count:
                        if (RelationshipTarget(scope, count.RelationshipName) is { } countTarget) {
                            var path = Join(prefix, count.RelationshipName);
                            AddPath(path);
                            if (count.Body is not null)
                                Walk(countTarget, count.Body, path, activePolicies);
                        }
                        return;
                    case SumExpr sum:
                        if (RelationshipTarget(scope, sum.RelationshipName) is not null)
                            AddPath(Join(prefix, sum.RelationshipName));
                        return;
                    case Exists exists:
                        if (exists.Target is PropertyAccess existsProperty
                            && RelationshipTarget(scope, existsProperty.Name) is not null)
                            AddPath(Join(prefix, existsProperty.Name));
                        else
                            Walk(scope, exists.Target, prefix, activePolicies);
                        return;
                    case NotExists notExists:
                        if (notExists.Target is PropertyAccess missingProperty
                            && RelationshipTarget(scope, missingProperty.Name) is not null)
                            AddPath(Join(prefix, missingProperty.Name));
                        else
                            Walk(scope, notExists.Target, prefix, activePolicies);
                        return;
                    case RelationshipNavigation navigation: {
                            var relationship = scope.Navigations.FirstOrDefault(n =>
                                string.Equals(n.Name, navigation.RelationshipName, StringComparison.Ordinal));
                            var path = Join(prefix, navigation.RelationshipName);
                            if (relationship is not null) {
                                AddPath(path);
                                if (relationship.Cardinality is not (RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany)
                                    && env.FindEntity(relationship.Target.TypeName) is { } target)
                                    Walk(target, navigation.TargetProperty, path, activePolicies);
                            }
                            return;
                        }
                    case OwnedAccess owned:
                        if (RelationshipTarget(scope, owned.OwnedName) is { } ownedTarget) {
                            var path = Join(prefix, owned.OwnedName);
                            AddPath(path);
                            Walk(ownedTarget, owned.Inner, path, activePolicies);
                        }
                        return;
                    case PropertyAccess property: {
                            if (scope.Navigations.Any(n => string.Equals(n.Name, property.Name, StringComparison.Ordinal))
                                || DirectRelationshipFacts.TryGetProperty(domain, scope, property.Name, context, out _))
                                return;
                            var policy = scope.Policies
                                .Concat(scope.Stages.SelectMany(stage => stage.Policies))
                                .FirstOrDefault(candidate => !candidate.IsInlineGuard
                                    && string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                            if (policy is null)
                                return;
                            var key = scope.Name + "." + policy.Name;
                            if (!activePolicies.Add(key))
                                return;
                            try {
                                Walk(scope, policy.Expression, prefix, activePolicies);
                            }
                            finally {
                                activePolicies.Remove(key);
                            }
                            return;
                        }
                    default:
                        foreach (var child in current.Children.OfType<DomainExpression>())
                            Walk(scope, child, prefix, activePolicies);
                        return;
                }
            }
            Walk(root, expression, "", new HashSet<string>(StringComparer.Ordinal));
            return paths;

            static string Join(string prefix, string name) =>
                prefix.Length == 0 ? name : prefix + "." + name;
        }

        IReadOnlyList<string> FactNavigationPaths(Entity root, ActionAggregateFact fact) {
            if (fact.Kind == ActionAggregateFactKind.ReferenceScalar)
                return [fact.RelationshipName];
            return NavigationPaths(root, fact.Expression);
        }

        Entity? RelationshipTarget(Entity scope, string name) {
            var target = scope.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, name, StringComparison.Ordinal))?.Target.TypeName;
            return target is null ? null : env.FindEntity(target);
        }

        bool IsCollectionNavigation(Entity scope, string name) =>
            scope.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, name, StringComparison.Ordinal)) is {
                Cardinality: RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany,
            };
    }

    private static IEnumerable<DomainExpression> FlattenConjuncts(DomainExpression expression) {
        if (expression is Poly.DomainModeling.Ontology.And and) {
            foreach (var left in FlattenConjuncts(and.Left))
                yield return left;
            foreach (var right in FlattenConjuncts(and.Right))
                yield return right;
            yield break;
        }
        yield return expression;
    }

    private static Dictionary<string, GuardNumericBounds> InitialParameterBounds(Action action) {
        var bounds = new Dictionary<string, GuardNumericBounds>(StringComparer.Ordinal);
        foreach (var parameter in action.Parameters) {
            long min = long.MinValue;
            long max = long.MaxValue;
            foreach (var range in parameter.Constraints.OfType<RangeConstraint>()) {
                if (TryToLongBound(range.Minimum, out var lower))
                    min = Math.Max(min, lower);
                if (TryToLongBound(range.Maximum, out var upper))
                    max = Math.Min(max, upper);
            }
            if (min <= max)
                bounds[parameter.Name] = new GuardNumericBounds(min, max);
        }
        return bounds;
    }

    private static Dictionary<string, GuardNumericBounds> SnapshotBounds(
        Dictionary<string, GuardNumericBounds> bounds) =>
        new(bounds, StringComparer.Ordinal);

    private static void RefineParameterBounds(
        Dictionary<string, GuardNumericBounds> bounds, DomainExpression expression,
        Entity entity, Domain domain, INodeMetadataProvider analysis) {
        var activePolicies = new HashSet<string>(StringComparer.Ordinal);
        Walk(expression);

        void Walk(DomainExpression current) {
            switch (current) {
                case Poly.DomainModeling.Ontology.And and:
                    Walk(and.Left);
                    Walk(and.Right);
                    return;
                case PropertyAccess property: {
                        if (DirectRelationshipFacts.TryGetProperty(domain, entity, property.Name, analysis, out _))
                            return;
                        var policy = entity.Policies.Concat(entity.Stages.SelectMany(stage => stage.Policies))
                            .FirstOrDefault(candidate => !candidate.IsInlineGuard
                                && string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                        if (policy is not null) {
                            if (activePolicies.Add(policy.Name))
                                Walk(policy.Expression);
                            activePolicies.Remove(policy.Name);
                            return;
                        }
                        if (entity.Navigations.Any(navigation =>
                                string.Equals(navigation.Name, property.Name, StringComparison.Ordinal)))
                            return;
                        return;
                    }
                case Poly.DomainModeling.Ontology.Comparison comparison:
                    if (TryParameterReference(comparison.Left, entity, domain, analysis, out var leftName)
                        && TryToLongBound(LiteralValue(comparison.Right), out var rightBound)) {
                        ApplyBound(leftName, comparison.Kind, rightBound);
                    }
                    else if (TryParameterReference(comparison.Right, entity, domain, analysis, out var rightName)
                        && TryToLongBound(LiteralValue(comparison.Left), out var leftBound)) {
                        ApplyBound(rightName, FlipComparisonKind(comparison.Kind), leftBound);
                    }
                    return;
                default:
                    return;
            }
        }

        void ApplyBound(string name, ComparisonKind kind, long value) {
            if (!bounds.TryGetValue(name, out var current))
                return;
            var min = current.Min;
            var max = current.Max;
            switch (kind) {
                case ComparisonKind.GreaterThanOrEqual:
                    min = Math.Max(min, value);
                    break;
                case ComparisonKind.GreaterThan:
                    if (value == long.MaxValue)
                        return;
                    min = Math.Max(min, value + 1);
                    break;
                case ComparisonKind.LessThanOrEqual:
                    max = Math.Min(max, value);
                    break;
                case ComparisonKind.LessThan:
                    if (value == long.MinValue)
                        return;
                    max = Math.Min(max, value - 1);
                    break;
                case ComparisonKind.Equal:
                    min = Math.Max(min, value);
                    max = Math.Min(max, value);
                    break;
                default:
                    return;
            }
            if (min <= max)
                bounds[name] = new GuardNumericBounds(min, max);
            else
                bounds.Remove(name);
        }
    }

    private static bool TryParameterReference(
        DomainExpression expression, Entity entity, Domain domain, INodeMetadataProvider analysis,
        out string name) {
        name = "";
        switch (expression) {
            case ParameterAccess parameter:
                name = parameter.Name;
                return true;
            case PropertyAccess property: {
                    if (DirectRelationshipFacts.TryGetProperty(domain, entity, property.Name, analysis, out _)
                        || entity.Policies.Concat(entity.Stages.SelectMany(stage => stage.Policies))
                            .Any(candidate => !candidate.IsInlineGuard
                                && string.Equals(candidate.Name, property.Name, StringComparison.Ordinal))
                        || entity.Navigations.Any(navigation =>
                            string.Equals(navigation.Name, property.Name, StringComparison.Ordinal)))
                        return false;
                    name = property.Name;
                    return true;
                }
            default:
                return false;
        }
    }

    private static object? LiteralValue(DomainExpression expression) =>
        expression is Literal literal ? literal.Value : null;

    private static bool TryToLongBound(object? value, out long result) {
        switch (value) {
            case long l: result = l; return true;
            case int i: result = i; return true;
            case short s: result = s; return true;
            case byte b: result = b; return true;
            case sbyte sb: result = sb; return true;
            case ushort us: result = us; return true;
            case uint ui: result = ui; return true;
            case ulong ul when ul <= long.MaxValue: result = (long)ul; return true;
            case decimal d when d == decimal.Truncate(d) && d >= long.MinValue && d <= long.MaxValue:
                result = (long)d;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static ComparisonKind FlipComparisonKind(ComparisonKind kind) => kind switch {
        ComparisonKind.LessThan => ComparisonKind.GreaterThan,
        ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThanOrEqual,
        ComparisonKind.GreaterThan => ComparisonKind.LessThan,
        ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThanOrEqual,
        _ => kind,
    };

    private static List<SqlGuardParameter> BuildParameters(Action action, Environment env) {
        var parameters = new List<SqlGuardParameter>();
        foreach (var parameter in action.Parameters) {
            var nullable = parameter.Constraints.Any(static c => c is OptionalConstraint);
            var classified = GuardSqlTranslator.ClassifyType(env.Domain, env.Enums, env.TypeMaps, parameter.Type.TypeName);
            if (classified.Kind == SqlGuardValueKind.Entity) {
                parameters.Add(new SqlGuardParameter(
                    parameter.Name, classified.Kind, nullable, parameter.Type.TypeName, null, null, false, null));
                continue;
            }
            var normalize = classified.Kind == SqlGuardValueKind.DateTime
                && string.Equals(classified.ClrType, "DateTime", StringComparison.Ordinal);
            var canonical = normalize ? CanonicalNormalizedLocal(parameter.Name, action) : null;
            parameters.Add(new SqlGuardParameter(
                parameter.Name,
                classified.Kind,
                nullable,
                null,
                classified.EnumName,
                classified.ClrType,
                normalize,
                canonical));
        }
        return parameters;
    }

    private static string CanonicalNormalizedLocal(string parameterName, Action action) {
        var candidate = "__utc_" + parameterName;
        while (string.Equals(candidate, "x", StringComparison.Ordinal)
            || action.Parameters.Any(parameter => string.Equals(parameter.Name, candidate, StringComparison.Ordinal)))
            candidate = "_" + candidate;
        return candidate;
    }

    private static IEnumerable<DomainExpression> EffectConditions(IEnumerable<Effect> effects) {
        foreach (var effect in effects) {
            switch (effect) {
                case ConditionalEffect conditional:
                    yield return conditional.Condition;
                    foreach (var nested in EffectConditions(conditional.ThenEffects))
                        yield return nested;
                    foreach (var nested in EffectConditions(conditional.ElseEffects ?? []))
                        yield return nested;
                    break;
                case CompositeEffect composite:
                    foreach (var nested in EffectConditions(composite.Effects))
                        yield return nested;
                    break;
            }
        }
    }

    private sealed record TranslationIdentity(string? TargetEntityName, SqlGuardTranslationKind Kind, DomainExpression Expression) {
        public bool Equals(TranslationIdentity? other) =>
            other is not null
            && string.Equals(TargetEntityName, other.TargetEntityName, StringComparison.Ordinal)
            && Kind == other.Kind
            && ReferenceEquals(Expression, other.Expression);

        public override int GetHashCode() =>
            HashCode.Combine(TargetEntityName, Kind, System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Expression));
    }

    private sealed record ParameterBindings(
        IReadOnlyDictionary<string, SqlGuardValue> Values,
        IReadOnlyDictionary<string, Entity> Entities);

    private sealed class Environment {
        private static readonly IReadOnlyDictionary<string, SqlGuardValue> EmptyValues =
            new Dictionary<string, SqlGuardValue>(StringComparer.Ordinal);
        private static readonly IReadOnlyDictionary<string, Entity> EmptyEntities =
            new Dictionary<string, Entity>(StringComparer.Ordinal);
        private readonly IReadOnlyDictionary<string, StorageEntity> _storageLookup;
        private readonly IReadOnlyDictionary<string, EnumType> _enums;
        private readonly IReadOnlyDictionary<string, Entity> _entities;

        public Environment(Domain domain, StorageModel storage, INodeMetadataProvider analysis, TypeMappingRegistry typeMaps) {
            Domain = domain;
            Storage = storage;
            Analysis = analysis;
            TypeMaps = typeMaps;
            _storageLookup = storage.Entities.ToDictionary(entity => entity.Name, StringComparer.Ordinal);
            _enums = DomainEnums.ByName(domain);
            _entities = domain.Types.OfType<Entity>().ToDictionary(entity => entity.Name, StringComparer.Ordinal);
        }

        public Domain Domain { get; }
        public StorageModel Storage { get; }
        public INodeMetadataProvider Analysis { get; }
        public TypeMappingRegistry TypeMaps { get; }
        public IReadOnlyDictionary<string, EnumType> Enums => _enums;

        public Entity? FindEntity(string name) =>
            _entities.TryGetValue(name, out var entity) ? entity : null;

        public ParameterBindings Bind(IReadOnlyList<SqlGuardParameter> parameters) {
            var (values, entities) = ParameterValues(parameters);
            return new ParameterBindings(values, entities);
        }

        public (Dictionary<string, SqlGuardValue> Values, Dictionary<string, Entity> Entities) ParameterValues(
            IReadOnlyList<SqlGuardParameter> parameters) {
            var values = new Dictionary<string, SqlGuardValue>(StringComparer.Ordinal);
            var entities = new Dictionary<string, Entity>(StringComparer.Ordinal);
            foreach (var parameter in parameters) {
                if (parameter.Kind == SqlGuardValueKind.Entity
                    && parameter.EntityName is { } entityName
                    && _entities.TryGetValue(entityName, out var entity)) {
                    entities[parameter.Name] = entity;
                    values[parameter.Name] = new SqlGuardValue(
                        new Variable(parameter.Name), SqlGuardValueKind.Entity, parameter.Nullable, entityName);
                    continue;
                }
                var node = new Variable(parameter.IsNormalizedDateTime ? parameter.NormalizedLocalName! : parameter.Name);
                values[parameter.Name] = new SqlGuardValue(
                    node, parameter.Kind, parameter.Nullable, null, parameter.EnumName, parameter.ClrType);
            }
            return (values, entities);
        }

        public SqlGuardTranslation TranslatePredicate(string rootEntityName, DomainExpression expression,
            string? targetEntityName, IReadOnlyList<SqlGuardParameter>? parameters = null, Node? targetSubject = null,
            ParameterBindings? bindings = null,
            IReadOnlyDictionary<string, GuardNumericBounds>? parameterBounds = null) {
            var (values, entities) = ResolveBindings(parameters, bindings);
            var rootSubject = new Variable(SqlGuardPlan.RootSubjectName);
            try {
                var translator = NewTranslator(rootEntityName, rootSubject, values, entities, parameterBounds);
                var node = targetEntityName is null
                    ? translator.TranslateRootPredicate(expression)
                    : translator.TranslatePredicate(expression, targetEntityName, targetSubject!);
                return new SqlGuardTranslation(
                    rootEntityName, targetEntityName, SqlGuardTranslationKind.Predicate, expression, node, null, null);
            }
            catch (GuardSqlRefusalException ex) {
                return new SqlGuardTranslation(
                    rootEntityName, targetEntityName, SqlGuardTranslationKind.Predicate, expression, null, null, ex.Refusal);
            }
        }

        public SqlGuardTranslation TranslateValue(string rootEntityName, DomainExpression expression,
            IReadOnlyList<SqlGuardParameter>? parameters = null, Node? rootSubject = null,
            ParameterBindings? bindings = null) {
            var (values, entities) = ResolveBindings(parameters, bindings);
            rootSubject ??= new Variable(SqlGuardPlan.RootSubjectName);
            try {
                var translator = NewTranslator(rootEntityName, rootSubject, values, entities);
                var value = translator.TranslateRootValue(expression);
                return new SqlGuardTranslation(
                    rootEntityName, null, SqlGuardTranslationKind.Value, expression, null, value, null);
            }
            catch (GuardSqlRefusalException ex) {
                return new SqlGuardTranslation(
                    rootEntityName, null, SqlGuardTranslationKind.Value, expression, null, null, ex.Refusal);
            }
        }

        private (IReadOnlyDictionary<string, SqlGuardValue> Values, IReadOnlyDictionary<string, Entity> Entities)
            ResolveBindings(IReadOnlyList<SqlGuardParameter>? parameters, ParameterBindings? bindings) {
            if (bindings is not null)
                return (bindings.Values, bindings.Entities);
            if (parameters is null)
                return (EmptyValues, EmptyEntities);
            var (values, entities) = ParameterValues(parameters);
            return (values, entities);
        }

        private GuardSqlTranslator NewTranslator(
            string rootEntityName,
            Node rootSubject,
            IReadOnlyDictionary<string, SqlGuardValue> values,
            IReadOnlyDictionary<string, Entity> entities,
            IReadOnlyDictionary<string, GuardNumericBounds>? parameterBounds = null) =>
            new(Domain, Storage, _storageLookup, _enums, TypeMaps, Analysis,
                rootEntityName, rootSubject, values, entities, parameterBounds: parameterBounds);
    }
}
