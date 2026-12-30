using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Interpretation;

using Action = Poly.DomainModeling.Ontology.Action;
using SN = Poly.AbstractSyntax.Nodes;
using ReferenceEqualityComparer = Poly.Interpretation.ReferenceEqualityComparer;

namespace Poly.Extensions.Storage;

/// <summary>
/// Storage analysis pass that consumes the neutral <see cref="ActionReadPlanMetadata"/>,
/// <see cref="StorageMappingMetadata"/>, <see cref="SqlGuardPlanMetadata"/>,
/// <see cref="NavigationPlanMetadata"/> and <see cref="ActionEntryPlanMetadata"/> and publishes
/// the per-action/route/policy/subscription <see cref="QueryLoadPlanMetadata"/>:
/// filtered vs full collection includes, aggregate-fact projection vs loaded rows, column-width
/// and fan-out estimates, single-vs-split decision with an explicit reason, normalized DateTime
/// metadata, and forced row hydration for refused SQL guards/facts.
/// </summary>
public sealed class QueryLoadPlanPass : INodeAnalyzer {
    public const string Id = "QueryLoadPlanPass";
    public string PassName => Id;

    public IReadOnlyList<Type> Requires => [
        typeof(ActionReadPlanMetadata),
        typeof(StorageMappingMetadata),
        typeof(SqlGuardPlanMetadata),
        typeof(NavigationPlanMetadata),
        typeof(ActionEntryPlanMetadata),
        typeof(EntityStructureMetadata),
        typeof(DomainCatalogMetadata),
    ];

    public IReadOnlyList<Type> Produces => [typeof(QueryLoadPlanMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(node);
        if (node is not Domain domain)
            return;

        var storage = context.RequireMetadata<StorageMappingMetadata>(domain).Storage;
        var sqlGuards = context.RequireMetadata<SqlGuardPlanMetadata>(domain).Plan;
        var readPlans = context.RequireMetadata<ActionReadPlanMetadata>(domain);
        _ = context.RequireModuleMetadata<NavigationPlanMetadata>();
        _ = context.RequireMetadata<DomainCatalogMetadata>(domain);

        var planner = new LoadPlanner(domain, storage, sqlGuards, context);

        var actionPlans = new List<QueryLoadActionPlan>();
        var policyPlans = new List<QueryLoadPolicyPlan>();
        var subscriptionPlans = new List<QueryLoadSubscriptionPlan>();
        var entryPlans = new List<QueryLoadSubscriptionPlan>();
        var createPlans = new List<QueryLoadReadPlan>();

        foreach (var entity in domain.Types.OfType<Entity>()
                     .GroupBy(entity => entity.Name, StringComparer.Ordinal)
                     .Select(group => group.First())) {
            _ = context.RequireMetadata<EntityStructureMetadata>(entity);
            foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions)))
                actionPlans.Add(planner.BuildActionPlan(entity, action));

            foreach (var policy in entity.Policies.Concat(entity.Stages.SelectMany(stage => stage.Policies))) {
                var stageName = entity.Stages.FirstOrDefault(stage =>
                        stage.Policies.Any(candidate => ReferenceEquals(candidate, policy)))?.Name;
                policyPlans.Add(planner.BuildPolicyPlan(entity, policy, stageName));
            }
        }

        foreach (var readPlan in readPlans.SubscriptionPlans)
            subscriptionPlans.Add(planner.BuildSubscriptionPlan(readPlan));
        foreach (var readPlan in readPlans.SubscriptionEntryPlans)
            entryPlans.Add(planner.BuildSubscriptionEntryPlan(readPlan));
        foreach (var readPlan in readPlans.CreatePlans)
            createPlans.Add(planner.BuildReadPlan(readPlan));

        var metadata = new QueryLoadPlanMetadata(new QueryLoadPlan(
            actionPlans, policyPlans, subscriptionPlans, entryPlans, createPlans));
        context.SetMetadata(domain, metadata);
    }

    private sealed class LoadPlanner {
        private readonly Domain _domain;
        private readonly StorageModel _storage;
        private readonly SqlGuardPlan _sqlGuards;
        private readonly AnalysisContext _context;
        private readonly IReadOnlyDictionary<string, StorageEntity> _storageLookup;
        private readonly IReadOnlyDictionary<string, Entity> _entities;
        private readonly IReadOnlyDictionary<string, Entity> _entitiesByPascal;
        private readonly QueryShapeCalibration _calibration;

        public LoadPlanner(
            Domain domain, StorageModel storage, SqlGuardPlan sqlGuards, AnalysisContext context) {
            _domain = domain;
            _storage = storage;
            _sqlGuards = sqlGuards;
            _context = context;
            _storageLookup = storage.Entities.ToDictionary(entity => entity.Name, StringComparer.Ordinal);
            _entities = domain.Types.OfType<Entity>()
                .GroupBy(entity => entity.Name, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToDictionary(entity => entity.Name, StringComparer.Ordinal);
            _entitiesByPascal = _entities.Values.ToDictionary(
                entity => DomainTypeMapping.ToPascalCase(entity.Name), StringComparer.Ordinal);
            _calibration = QueryShapeCalibration.ForDialect(storage.Dialect.Name);
        }

        public QueryLoadActionPlan BuildActionPlan(Entity entity, Action action) {
            var entryPlan = _context.RequireMetadata<ActionEntryPlanMetadata>(action).Plan;
            var readPlan = _context.RequireMetadata<ActionReadPlanMetadata>(_domain).FindActionPlan(entity, action)
                ?? throw new InvalidOperationException(
                    $"ActionReadPlanMetadata has no plan for action '{entity.Name}.{action.Name}'.");
            var actionGuardPlan = _sqlGuards.FindActionPlan(entity, action);
            var unique = entryPlan.IsUniqueDefinition && actionGuardPlan is not null;
            var hydrationRequirements = _sqlGuards.HydrationRequirements
                .Where(requirement =>
                    string.Equals(requirement.EntityName, entity.Name, StringComparison.Ordinal)
                    && string.Equals(requirement.ActionName, action.Name, StringComparison.Ordinal)
                    && requirement.SiteKind is SqlGuardSiteKind.ActionPolicy
                        or SqlGuardSiteKind.StagePolicy or SqlGuardSiteKind.AggregateFact)
                .ToList();

            var preliminaryFacts = new List<QueryLoadFactDecision>();
            foreach (var fact in entryPlan.AggregateCandidates) {
                var factPlan = actionGuardPlan?.FindFact(fact);
                var sql = factPlan?.Value?.Node;
                var refusal = factPlan?.Refusal;
                var isLowerable = factPlan is { Refusal: null, Value: not null };
                var typeFits = factPlan?.Value is { Nullable: false } value
                    && value.Kind == (fact.Kind is ActionAggregateFactKind.Count or ActionAggregateFactKind.Sum
                        ? SqlGuardValueKind.Integer
                        : SqlGuardValueKind.Boolean);
                var baseProjectable = isLowerable && typeFits;
                var paths = factPlan?.HydrationNavigationPaths ?? [];
                preliminaryFacts.Add(new QueryLoadFactDecision(
                    fact,
                    isLowerable,
                    refusal,
                    sql,
                    baseProjectable,
                    !baseProjectable,
                    paths));
            }
            // A refused fact forces its paths to load rows. A refused guard does too unless every
            // navigation path it reads is already promised by a projected aggregate fact: then the
            // facts method evaluates the guard in memory from the projected scalars and needs no rows.
            var projectedFactPaths = preliminaryFacts
                .Where(fact => fact.Projectable)
                .SelectMany(fact => fact.NavigationPaths)
                .ToList();
            var factHydrationPaths = preliminaryFacts
                .Where(fact => !fact.Projectable)
                .SelectMany(fact => fact.NavigationPaths)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var guardHydrationPaths = hydrationRequirements
                .Where(requirement => requirement.SiteKind != SqlGuardSiteKind.AggregateFact)
                .SelectMany(requirement => requirement.NavigationPaths)
                .Where(path => !projectedFactPaths.Any(factPath => PathsOverlap(path, factPath)))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var hydrationPaths = factHydrationPaths
                .Concat(guardHydrationPaths)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var factDecisions = preliminaryFacts
                .Select(fact =>
                {
                    var rowHydrationForced = !fact.Projectable
                        || fact.NavigationPaths.Any(path => HydrationOverlaps(path, hydrationPaths));
                    return fact with {
                        Projectable = fact.Projectable && !rowHydrationForced,
                        RowHydrationForced = rowHydrationForced,
                    };
                })
                .ToList();
            var projectedFacts = factDecisions
                .Where(decision => decision.Projectable)
                .Select(decision => decision.Fact)
                .ToList();
            var normalized = actionGuardPlan is null
                ? []
                : BuildNormalized(actionGuardPlan);

            QueryLoadActionPlan BuildVariant(
                IReadOnlyList<ActionAggregateFact> decidedFacts, bool projectsFacts) {
                var decided = new HashSet<DomainExpression>(
                    decidedFacts.SelectMany(fact => fact.Occurrences),
                    ReferenceEqualityComparer.Instance);
                var derived = unique && actionGuardPlan is not null
                    ? new CollectionDeriver(
                        _domain, _entities, _storageLookup, _context, hydrationPaths,
                        entryPlan, action, entity, actionGuardPlan, decided).Derive()
                    : DerivedCollectionPlan.Empty;
                var filteredReads = readPlan.Filter(
                    derived.IgnoredGuardNodes,
                    derived.IgnoredEffectConditionNodes,
                    decided);
                // A refused guard/fact needs row hydration for its navigation. A derived filtered
                // include from a partial-conjunction translation is already a safe superset of the
                // rows the guard can match, so it satisfies that obligation without an unfiltered
                // full include; only paths with no surviving safe filtered include force full rows.
                var fullHydrationPaths = hydrationPaths
                    .Where(path => !derived.CollectionIncludes.Any(include => PathsOverlap(include.Navigation, path))
                        || TopLevelReadOverlaps(filteredReads, path))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                filteredReads = EnsureHydrationPaths(readPlan, filteredReads, fullHydrationPaths);
                var includes = derived.CollectionIncludes
                    .Where(include => !HydrationOverlaps(include.Navigation, fullHydrationPaths))
                    .Where(include => !TopLevelReadIntersects(filteredReads, include.Navigation))
                    .ToList();
                var rootPlans = BuildRootPlans(filteredReads, includes);
                var thisRoot = rootPlans.FirstOrDefault(root =>
                        string.Equals(root.Name, "this", StringComparison.Ordinal))
                    ?? rootPlans.FirstOrDefault()
                    ?? new QueryLoadRootPlan("this", entity.Name, [], EmptyEstimates(), QueryLoadShape.Single,
                        QueryLoadSplitReason.None, null, false);
                return new QueryLoadActionPlan(
                    entity,
                    action,
                    entryPlan.StageName,
                    filteredReads,
                    includes,
                    derived.IgnoredGuardNodes,
                    derived.IgnoredEffectConditionNodes,
                    decided,
                    factDecisions,
                    projectsFacts,
                    normalized,
                    hydrationPaths,
                    thisRoot.IncludePaths,
                    rootPlans,
                    thisRoot.Estimates,
                    thisRoot.Shape,
                    thisRoot.SplitReason,
                    thisRoot.SplitExplanation,
                    thisRoot.HasInversePair,
                    derived.HasGuardCollectionPlan) {
                    FactHydrationNavigationPaths = factHydrationPaths,
                    GuardHydrationNavigationPaths = guardHydrationPaths,
                    FullHydrationNavigationPaths = fullHydrationPaths,
                };
            }

            QueryLoadActionPlan primary;
            QueryLoadActionPlan? fallback = null;
            if (projectedFacts.Count > 0) {
                primary = BuildVariant(projectedFacts, projectsFacts: true);
                fallback = BuildVariant([], projectsFacts: false) with {
                    Facts = factDecisions.Select(decision => decision with { Projectable = false }).ToList(),
                };
                primary = primary with { LoadedRowsFallback = fallback };
            }
            else if (unique) {
                primary = BuildVariant([], projectsFacts: false);
            }
            else {
                primary = BuildVariant([], projectsFacts: false);
            }
            return primary;
        }

        public QueryLoadPolicyPlan BuildPolicyPlan(Entity entity, Policy policy, string? stageName) {
            var readPlan = _context.RequireMetadata<ActionReadPlanMetadata>(_domain)
                .FindPolicyPlan(entity, policy.Name)
                ?? new ActionReadPlan(ActionReadPlanKind.Policy, entity.Name, policy.Name, [], [], []);
            var guardPolicy = _sqlGuards.FindPolicyPlan(entity, policy)
                ?? _sqlGuards.FindPolicyPlan(entity.Name, policy.Name, stageName);
            var hydrationPaths = _sqlGuards.HydrationRequirements
                .Where(requirement =>
                    string.Equals(requirement.EntityName, entity.Name, StringComparison.Ordinal)
                    && requirement.SiteKind is SqlGuardSiteKind.EntityPolicyQuery or SqlGuardSiteKind.StagePolicyQuery
                    && string.Equals(requirement.GuardName, policy.Name, StringComparison.Ordinal)
                    && string.Equals(requirement.StageName, stageName, StringComparison.Ordinal))
                .SelectMany(requirement => requirement.NavigationPaths)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var rootPlans = BuildRootPlans(readPlan, []);
            var thisRoot = rootPlans.FirstOrDefault(root =>
                    string.Equals(root.Name, "this", StringComparison.Ordinal))
                ?? new QueryLoadRootPlan("this", entity.Name, [], EmptyEstimates(), QueryLoadShape.Single,
                    QueryLoadSplitReason.None, null, false);
            var predicate = guardPolicy?.Translation.Predicate;
            var refusal = guardPolicy?.Translation.Refusal;
            return new QueryLoadPolicyPlan(
                entity,
                policy,
                policy.Name,
                stageName,
                predicate,
                refusal,
                refusal is null && predicate is not null,
                hydrationPaths,
                readPlan,
                thisRoot.IncludePaths,
                rootPlans,
                thisRoot.Estimates,
                thisRoot.Shape,
                thisRoot.SplitReason,
                thisRoot.SplitExplanation,
                thisRoot.HasInversePair);
        }

        public QueryLoadSubscriptionPlan BuildSubscriptionPlan(ActionReadPlan readPlan) {
            var rootPlans = BuildRootPlans(readPlan, []);
            var thisRoot = rootPlans.FirstOrDefault(root =>
                    string.Equals(root.Name, "this", StringComparison.Ordinal))
                ?? new QueryLoadRootPlan("this", readPlan.Entity, [], EmptyEstimates(), QueryLoadShape.Single,
                    QueryLoadSplitReason.None, null, false);
            return new QueryLoadSubscriptionPlan(
                readPlan.Entity,
                readPlan.Name,
                readPlan.IncludeRelationship,
                readPlan,
                thisRoot.IncludePaths,
                rootPlans,
                thisRoot.Estimates,
                thisRoot.Shape,
                thisRoot.SplitReason,
                thisRoot.SplitExplanation,
                thisRoot.HasInversePair);
        }

        public QueryLoadSubscriptionPlan BuildSubscriptionEntryPlan(ActionReadPlan readPlan) {
            var plan = BuildSubscriptionPlan(readPlan);
            return plan with { SubscriptionEntry = readPlan.SubscriptionEntry };
        }

        public QueryLoadReadPlan BuildReadPlan(ActionReadPlan readPlan) {
            var rootPlans = BuildRootPlans(readPlan, []);
            var thisRoot = rootPlans.FirstOrDefault(root =>
                    string.Equals(root.Name, "this", StringComparison.Ordinal))
                ?? rootPlans.FirstOrDefault()
                ?? new QueryLoadRootPlan("this", readPlan.Entity, [], EmptyEstimates(), QueryLoadShape.Single,
                    QueryLoadSplitReason.None, null, false);
            return new QueryLoadReadPlan(
                readPlan,
                thisRoot.IncludePaths,
                rootPlans,
                thisRoot.Estimates,
                thisRoot.Shape,
                thisRoot.SplitReason,
                thisRoot.SplitExplanation,
                thisRoot.HasInversePair);
        }

        private static IReadOnlyList<QueryLoadNormalizedDateTimeParameter> BuildNormalized(SqlGuardActionPlan actionPlan) =>
            [.. actionPlan.Parameters
                .Where(parameter => parameter.IsNormalizedDateTime)
                .Select(parameter => new QueryLoadNormalizedDateTimeParameter(
                    parameter.Name,
                    parameter.NormalizedLocalName!,
                    parameter.Name + "Utc"))];

        private IReadOnlyList<QueryLoadRootPlan> BuildRootPlans(
            ActionReadPlan readPlan, IReadOnlyList<QueryLoadCollectionInclude> includes) {
            var plans = new List<QueryLoadRootPlan>();
            foreach (var root in readPlan.Roots) {
                var rootIncludes = string.Equals(root.Name, "this", StringComparison.Ordinal)
                    ? includes
                    : [];
                plans.Add(BuildRootPlan(root.Name, root.Entity, root.Children, rootIncludes));
            }
            return plans;
        }

        private QueryLoadRootPlan BuildRootPlan(
            string rootName,
            string rootEntity,
            IReadOnlyList<ActionReadNode> reads,
            IReadOnlyList<QueryLoadCollectionInclude> includes) {
            var plan = BuildIncludePlan(rootEntity, reads, out var hasInversePair);
            var paths = new List<List<LoadedIncludeNode>>();
            void Collect(LoadedIncludeNode node, List<LoadedIncludeNode> path) {
                foreach (var child in node.Children) {
                    path.Add(child);
                    if (child.Children.Count == 0)
                        paths.Add([.. path]);
                    else
                        Collect(child, path);
                    path.RemoveAt(path.Count - 1);
                }
            }
            Collect(plan, []);

            var includePaths = paths.Select(PathOf).ToList();
            var collectionBranches = new Dictionary<string, int?>(StringComparer.Ordinal);
            var maxJoinDepth = 1;
            var columnWidth = _storageLookup.TryGetValue(rootEntity, out var rootStore)
                ? rootStore.Columns.Count
                : 1;
            var countedEntities = new HashSet<string>(StringComparer.Ordinal) { rootEntity };
            void AddWidth(string? entityName) {
                if (entityName is null || !countedEntities.Add(entityName))
                    return;
                if (_storageLookup.TryGetValue(entityName, out var store))
                    columnWidth += store.Columns.Count;
            }
            void AddBranch(string key, int? bound, int depth) {
                if (collectionBranches.TryGetValue(key, out var existing)) {
                    if (existing is null || bound is null)
                        collectionBranches[key] = null;
                    else
                        collectionBranches[key] = Math.Max(existing.Value, bound.Value);
                }
                else {
                    collectionBranches[key] = bound;
                }
                maxJoinDepth = Math.Max(maxJoinDepth, depth);
            }
            foreach (var path in paths) {
                for (var i = 0; i < path.Count; i++) {
                    AddWidth(path[i].TargetEntity);
                    if (!path[i].IsCollection)
                        continue;
                    var depth = path.Take(i + 1).Count(step => step.IsCollection);
                    AddBranch(i + ":" + string.Join('/', path.Take(i + 1).Select(step => step.Navigation)), null, depth);
                }
            }
            foreach (var include in includes) {
                var includeNav = FindStorageNavigation(_storageLookup.GetValueOrDefault(rootEntity), include.Navigation);
                if (includeNav is { IsEmitted: false })
                    continue;
                int? takeBound = include.TakeBound is Constant { Value: int bound } ? bound
                    : include.TakeBound is Constant { Value: long longBound } ? (int)Math.Min(int.MaxValue, longBound)
                    : null;
                AddBranch("0:" + include.Navigation, takeBound, 1);
                if (includeNav is not null)
                    AddWidth(includeNav.TargetEntityName);
            }
            var bounds = collectionBranches.Values.ToList();
            var branchPaths = collectionBranches.Keys.ToList();
            long fanOut = 1;
            foreach (var bound in bounds) {
                if (bound is null)
                    fanOut *= _calibration.UnboundedBranchEstimate;
                else
                    fanOut *= Math.Max(1, bound.Value);
            }
            var rows = fanOut * Math.Max(1, maxJoinDepth);
            var columnValues = rows * Math.Max(1, columnWidth);
            var (shape, reason) = QueryLoadShapePlanner.Decide(
                collectionBranches.Count, bounds, maxJoinDepth, columnWidth, _calibration);
            var estimates = new QueryLoadEstimates(
                collectionBranches.Count,
                maxJoinDepth,
                columnWidth,
                fanOut,
                rows,
                columnValues,
                bounds,
                branchPaths);
            var explanation = shape == QueryLoadShape.Split
                ? $"Split query: {reason} (collectionBranches={collectionBranches.Count}, fanOut={fanOut}, joinDepth={maxJoinDepth}, columnWidth={columnWidth})."
                : null;
            return new QueryLoadRootPlan(
                rootName, rootEntity, includePaths, estimates, shape, reason, explanation, hasInversePair);
        }

        private static QueryLoadIncludePath PathOf(IReadOnlyList<LoadedIncludeNode> path) =>
            new([.. path.Select((step, index) => new QueryLoadIncludeStep(
                step.Navigation,
                step.IsCollection,
                step.TargetEntity,
                NullForgiving: index > 0 && !path[index - 1].IsCollection))]);

        private LoadedIncludeNode BuildIncludePlan(
            string rootEntity, IReadOnlyList<ActionReadNode> reads, out bool hasCollectionInversePair) {
            var root = new LoadedIncludeNode("", false, rootEntity);
            var hasInversePair = false;
            void Add(LoadedIncludeNode parent, string entityName, IReadOnlyList<ActionReadNode> nodes,
                StorageNavigation? incoming) {
                _storageLookup.TryGetValue(entityName, out var store);
                foreach (var read in nodes) {
                    var navigation = FindStorageNavigation(store, read.Navigation);
                    if (navigation is not null && !navigation.IsEmitted)
                        continue;
                    var isInverse = incoming?.InversePropertyName is { } back
                        && string.Equals(read.Navigation, back, StringComparison.Ordinal);
                    if (isInverse && (!read.IsCollection || incoming!.IsCollection))
                        continue;
                    if (isInverse)
                        hasInversePair = true;
                    var child = parent.Children.FirstOrDefault(candidate =>
                        string.Equals(candidate.Navigation, read.Navigation, StringComparison.Ordinal));
                    if (child is null) {
                        child = new LoadedIncludeNode(read.Navigation, read.IsCollection, read.TargetEntity);
                        parent.Children.Add(child);
                    }
                    Add(child, read.TargetEntity, read.Children, navigation);
                }
            }
            Add(root, rootEntity, reads, incoming: null);
            hasCollectionInversePair = hasInversePair;
            return root;
        }

        private static StorageNavigation? FindStorageNavigation(StorageEntity? store, string navigation) {
            if (store is null)
                return null;
            return store.CollectionNavigations.Concat(store.ReferenceNavigations)
                .FirstOrDefault(candidate => string.Equals(candidate.PropertyName, navigation, StringComparison.Ordinal));
        }

        private static QueryLoadEstimates EmptyEstimates() =>
            new(0, 1, 1, 1, 1, 1, [], []);

        private static bool TopLevelReadOverlaps(ActionReadPlan reads, string path) {
            var thisRoot = reads.Roots.FirstOrDefault(root =>
                string.Equals(root.Name, "this", StringComparison.Ordinal));
            return thisRoot is not null && thisRoot.Children.Any(node => PathsOverlap(node.Navigation, path));
        }

        private static bool TopLevelReadIntersects(ActionReadPlan reads, string navigation) {
            var thisRoot = reads.Roots.FirstOrDefault(root =>
                string.Equals(root.Name, "this", StringComparison.Ordinal));
            return thisRoot is not null && thisRoot.Children.Any(node =>
                string.Equals(node.Navigation, navigation, StringComparison.Ordinal));
        }

        private static ActionReadPlan EnsureHydrationPaths(
            ActionReadPlan basePlan, ActionReadPlan filteredPlan, IReadOnlyList<string> hydrationPaths) {
            if (hydrationPaths.Count == 0)
                return filteredPlan;
            var roots = new List<ActionReadRoot>();
            foreach (var filteredRoot in filteredPlan.Roots) {
                var baseRoot = basePlan.Roots.FirstOrDefault(root =>
                    string.Equals(root.Name, filteredRoot.Name, StringComparison.Ordinal));
                if (baseRoot is null) {
                    roots.Add(filteredRoot);
                    continue;
                }
                var children = filteredRoot.Children.ToList();
                foreach (var path in hydrationPaths) {
                    var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries)
                        .Select(DomainTypeMapping.ToPascalCase)
                        .ToArray();
                    if (segments.Length == 0)
                        continue;
                    EnsurePath(baseRoot.Children, children, segments, 0);
                }
                roots.Add(filteredRoot with { Children = children });
            }
            return filteredPlan with { Roots = roots };

            static void EnsurePath(
                IReadOnlyList<ActionReadNode> baseNodes,
                List<ActionReadNode> target,
                string[] segments,
                int index) {
                var wanted = segments[index];
                var baseNode = baseNodes.FirstOrDefault(node =>
                    string.Equals(node.Navigation, wanted, StringComparison.OrdinalIgnoreCase));
                if (baseNode is null)
                    return;
                var existingIndex = target.FindIndex(node =>
                    string.Equals(node.Navigation, wanted, StringComparison.OrdinalIgnoreCase));
                if (existingIndex < 0) {
                    target.Add(baseNode with { Requirements = [] });
                    existingIndex = target.Count - 1;
                }
                if (index + 1 >= segments.Length)
                    return;
                var existing = target[existingIndex];
                var children = existing.Children.ToList();
                EnsurePath(baseNode.Children, children, segments, index + 1);
                target[existingIndex] = existing with {
                    Children = children,
                    ItemsDescended = existing.IsCollection && children.Count > 0,
                };
            }
        }

        private static bool PathsOverlap(string left, string right) {
            var a = NormalizePath(left);
            var b = NormalizePath(right);
            return string.Equals(a, b, StringComparison.Ordinal)
                || a.StartsWith(b + ".", StringComparison.Ordinal)
                || b.StartsWith(a + ".", StringComparison.Ordinal);
        }

        private static bool HydrationOverlaps(string path, IReadOnlyList<string> hydrationPaths) {
            if (hydrationPaths.Count == 0)
                return false;
            var normalized = NormalizePath(path);
            foreach (var hydrated in hydrationPaths) {
                var other = NormalizePath(hydrated);
                if (string.Equals(normalized, other, StringComparison.Ordinal)
                    || normalized.StartsWith(other + ".", StringComparison.Ordinal)
                    || other.StartsWith(normalized + ".", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static string NormalizePath(string path) =>
            string.Join('.', path.Split('.', StringSplitOptions.RemoveEmptyEntries)
                .Select(DomainTypeMapping.ToPascalCase));

        private sealed class LoadedIncludeNode(string navigation, bool isCollection, string targetEntity) {
            public string Navigation { get; } = navigation;
            public bool IsCollection { get; } = isCollection;
            public string TargetEntity { get; } = targetEntity;
            public List<LoadedIncludeNode> Children { get; } = [];
        }
    }

    private sealed record DerivedCollectionPlan(
        bool HasGuardCollectionPlan,
        IReadOnlySet<DomainExpression> IgnoredGuardNodes,
        IReadOnlySet<DomainExpression> IgnoredEffectConditionNodes,
        IReadOnlyList<QueryLoadCollectionInclude> CollectionIncludes) {
        public static DerivedCollectionPlan Empty { get; } = new(
            false,
            new HashSet<DomainExpression>(),
            new HashSet<DomainExpression>(),
            []);
    }

    /// <summary>
    /// Derives filtered/bounded collection includes from the action's guards and effect conditions
    /// using the published <see cref="SqlGuardActionPlan"/> translations instead of retranslating.
    /// The derivation mirrors the historical emit-time rules exactly, but records its result in
    /// the load plan and excludes any path a refused guard/fact must keep row-hydrated.
    /// </summary>
    private sealed class CollectionDeriver {
        private readonly Domain _domain;
        private readonly IReadOnlyDictionary<string, Entity> _entities;
        private readonly IReadOnlyDictionary<string, StorageEntity> _storageLookup;
        private readonly INodeMetadataProvider _analysis;
        private readonly IReadOnlyList<string> _hydrationPaths;
        private readonly ActionEntryPlan _entryPlan;
        private readonly Action _definition;
        private readonly Entity _entity;
        private readonly SqlGuardActionPlan _actionPlan;
        private readonly IReadOnlySet<DomainExpression> _decided;

        public CollectionDeriver(
            Domain domain,
            IReadOnlyDictionary<string, Entity> entities,
            IReadOnlyDictionary<string, StorageEntity> storageLookup,
            INodeMetadataProvider analysis,
            IReadOnlyList<string> hydrationPaths,
            ActionEntryPlan entryPlan,
            Action definition,
            Entity entity,
            SqlGuardActionPlan actionPlan,
            IReadOnlySet<DomainExpression> decided) {
            _domain = domain;
            _entities = entities;
            _storageLookup = storageLookup;
            _analysis = analysis;
            _hydrationPaths = hydrationPaths;
            _entryPlan = entryPlan;
            _definition = definition;
            _entity = entity;
            _actionPlan = actionPlan;
            _decided = decided;
        }

        private sealed record GuardCollectionInclude(
            string Navigation, string ItemParameterName, Node? Predicate, Node? TakeBound);

        private sealed record CollectionLoadTerm(Node? Predicate, Node? TakeBound);

        private sealed record CollectionLoad(
            string Navigation, string ItemParameterName, IReadOnlyList<CollectionLoadTerm> Terms, bool Unfiltered);

        private sealed class CollectionLoadAccumulator(string itemParameterName) {
            public string ItemParameterName { get; } = itemParameterName;
            public List<CollectionLoadTerm> Terms { get; } = [];
            public bool Unfiltered { get; set; }
        }

        private sealed record GuardSpec(
            DomainExpression? Expression,
            Node? PredicateOverride,
            Node? StageCondition,
            bool AlwaysState,
            bool IsClientOnly);

        public DerivedCollectionPlan Derive() {
            var stageStore = _storageLookup.GetValueOrDefault(_entity.Name);
            var stageEnumTypeName = stageStore?.StageEnumTypeName;
            var stageName = _entryPlan.StageName;
            var hasStageGate = stageName is not null && stageEnumTypeName is not null;
            var stagesWithPolicies = stageName is not null
                ? _entity.Stages.Where(stage => string.Equals(stage.Name, stageName, StringComparison.Ordinal)).ToList()
                : stageEnumTypeName is not null ? _entity.Stages.ToList() : [];
            var effectConditions = EffectConditions(_definition.Effects).ToList();
            if (_definition.Policies.Count == 0 && !hasStageGate
                && !(stageName is not null && stagesWithPolicies.Any(stage => stage.Policies.Count > 0))
                && !(stageName is null && stagesWithPolicies.Any(stage => stage.Policies.Count > 0))
                && effectConditions.Count == 0)
                return DerivedCollectionPlan.Empty;

            var vacuous = new HashSet<DomainExpression>(
                _entryPlan.VacuousGuardOperands, ReferenceEqualityComparer.Instance);
            var skipped = new HashSet<DomainExpression>(vacuous, ReferenceEqualityComparer.Instance);
            skipped.UnionWith(_decided);
            var ignored = new HashSet<DomainExpression>(vacuous, ReferenceEqualityComparer.Instance);
            var collectionLoads = new Dictionary<string, CollectionLoadAccumulator>(StringComparer.Ordinal);
            foreach (var spec in GuardSpecs(stageName, hasStageGate, stageEnumTypeName, stagesWithPolicies)) {
                if (spec.Expression is null)
                    continue;
                if (!spec.AlwaysState && spec.StageCondition is null && spec.IsClientOnly)
                    continue;
                if (RootCollectionReferences(_entity, spec.Expression).Count == 0)
                    continue;
                if (TryDeriveCollectionIncludes(
                        _entity, spec.Expression, _actionPlan,
                        collectionLoads, skipped, out var termLoads, out var termIgnored)) {
                    foreach (var node in termIgnored)
                        ignored.Add(node);
                    MergeCollectionLoads(collectionLoads, termLoads);
                }
            }
            var effectIgnored = new HashSet<DomainExpression>(_decided, ReferenceEqualityComparer.Instance);
            if (effectConditions.Count > 0 && _entryPlan.EffectMutatedRelationships is { } mutated) {
                foreach (var condition in effectConditions) {
                    var references = RootCollectionReferences(_entity, condition);
                    if (references.Count == 0 || references.Any(mutated.Contains))
                        continue;
                    if (TryDeriveCollectionIncludes(
                            _entity, condition, _actionPlan,
                            collectionLoads, _decided, out var termLoads, out var termIgnored)) {
                        foreach (var node in termIgnored)
                            effectIgnored.Add(node);
                        MergeCollectionLoads(collectionLoads, termLoads);
                    }
                }
            }
            if (ignored.Count == 0 && effectIgnored.Count == 0)
                return DerivedCollectionPlan.Empty;
            var collectionIncludes = collectionLoads
                .Select(pair => MergedInclude(pair.Key, pair.Value))
                .Select(include => new QueryLoadCollectionInclude(
                    include.Navigation,
                    include.ItemParameterName,
                    include.Predicate,
                    include.TakeBound,
                    include.Predicate is not null || include.TakeBound is not null,
                    FromEffectCondition: false,
                    [include.Navigation]))
                .ToList();
            return new DerivedCollectionPlan(true, ignored, effectIgnored, collectionIncludes);
        }

        private IEnumerable<GuardSpec> GuardSpecs(
            string? stageName, bool hasStageGate, string? stageEnumTypeName, IReadOnlyList<Stage> stagesWithPolicies) {
            if (hasStageGate) {
                var gate = _entryPlan.StageGateGuard;
                yield return new GuardSpec(
                    null,
                    new Equal(
                        new Member(new Variable("x"), "CurrentStage"),
                        new Member(new NamedTypeReference(stageEnumTypeName!), stageName!)),
                    null,
                    true,
                    false);
                _ = gate;
            }
            foreach (var guard in _entryPlan.ActionPolicyGuards)
                yield return new GuardSpec(guard.Expression, null, null, false, guard.IsClientOnly);
            if (stageName is not null) {
                foreach (var guard in _entryPlan.StageContext(stageName).StagePolicyGuards)
                    yield return new GuardSpec(guard.Expression, null, null, false, guard.IsClientOnly);
            }
            else if (stageEnumTypeName is not null) {
                foreach (var stage in stagesWithPolicies) {
                    foreach (var guard in _entryPlan.StageContext(stage.Name).StagePolicyGuards) {
                        yield return new GuardSpec(
                            guard.Expression,
                            null,
                            new NotEqual(
                                new Member(new Variable("x"), "CurrentStage"),
                                new Member(new NamedTypeReference(stageEnumTypeName), stage.Name)),
                            true,
                            guard.IsClientOnly);
                    }
                }
            }
        }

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
                            && scope.Policies.FirstOrDefault(policy => !policy.IsInlineGuard
                                && string.Equals(policy.Name, property.Name, StringComparison.Ordinal)) is { } policy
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

        private bool TryGetEffectiveProperty(Entity entity, string name, out Property property) =>
            DirectRelationshipFacts.TryGetProperty(_domain, entity, name, _analysis, out property);

        private bool IsCollectionOf(Entity entity, string relationshipName) =>
            entity.Navigations.FirstOrDefault(navigation =>
                string.Equals(navigation.Name, relationshipName, StringComparison.Ordinal)) is { } relationship
            && relationship.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;

        private Entity? EntityTarget(Entity entity, string relationshipName) {
            var target = entity.Navigations.FirstOrDefault(navigation =>
                string.Equals(navigation.Name, relationshipName, StringComparison.Ordinal))?.Target.TypeName;
            return target is null
                ? null
                : _domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, target, StringComparison.Ordinal));
        }

        private static QueryLoadCollectionInclude MergedInclude(string navigation, CollectionLoadAccumulator load) {
            var terms = load.Terms;
            if (load.Unfiltered || terms.Count == 0)
                return MakeInclude(navigation, load.ItemParameterName, null, null);
            if (terms.Count == 1)
                return MakeInclude(navigation, load.ItemParameterName, terms[0].Predicate, terms[0].TakeBound);
            if (terms.All(term => term.Predicate is null)) {
                return terms.All(term => term.TakeBound is Constant { Value: int })
                    ? MakeInclude(navigation, load.ItemParameterName, null,
                        new Constant(terms.Max(term => (int)((Constant)term.TakeBound!).Value!)))
                    : MakeInclude(navigation, load.ItemParameterName, null, null);
            }
            if (terms.Any(term => term.Predicate is null))
                return MakeInclude(navigation, load.ItemParameterName, null, null);
            return MakeInclude(navigation, load.ItemParameterName,
                terms.Select(term => term.Predicate!).Aggregate((left, right) => (Node)new SN.Or(left, right)),
                null);

            static QueryLoadCollectionInclude MakeInclude(string nav, string item, Node? predicate, Node? take) =>
                new(nav, item, predicate, take, predicate is not null || take is not null, false, []);
        }

        private static void MergeCollectionLoads(
            Dictionary<string, CollectionLoadAccumulator> global,
            IReadOnlyList<CollectionLoad> termLoads) {
            foreach (var load in termLoads) {
                if (!global.TryGetValue(load.Navigation, out var accumulator)) {
                    accumulator = new CollectionLoadAccumulator(load.ItemParameterName);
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
            SqlGuardActionPlan actionPlan,
            Dictionary<string, CollectionLoadAccumulator> globalLoads,
            IReadOnlySet<DomainExpression> vacuous,
            out List<CollectionLoad> termLoads,
            out List<DomainExpression> ignoredNodes) {
            var temp = new Dictionary<string, CollectionLoadAccumulator>(StringComparer.Ordinal);
            var ignored = new List<DomainExpression>();
            var activePolicies = new HashSet<string>(StringComparer.Ordinal);
            var scopeRoot = rootEntity;

            CollectionLoadAccumulator AccumulatorFor(string navigation) {
                if (!temp.TryGetValue(navigation, out var accumulator)) {
                    accumulator = new CollectionLoadAccumulator(SqlGuardPlan.CanonicalItemParameterName);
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
                var predicate = TryTranslateGuardCollectionBody(actionPlan, target, body);
                if (predicate is null && allowPartialConjunction) {
                    predicate = TryTranslateGuardCollectionConjunction(actionPlan, target, body);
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
                var translated = TryRenderGuardValue(actionPlan, rootEntity.Name, other);
                if (translated is null || translated.Kind != SqlGuardValueKind.Integer || translated.Nullable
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
                if (vacuous.Contains(current))
                    return true;
                switch (current) {
                    case PropertyAccess property: {
                            if (scope.Navigations.Any(navigation => string.Equals(navigation.Name, property.Name, StringComparison.Ordinal))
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
                        when vacuous.Contains(comparison.Left) || vacuous.Contains(comparison.Right): {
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
                .Select(pair => new CollectionLoad(
                    pair.Key, pair.Value.ItemParameterName, pair.Value.Terms, pair.Value.Unfiltered))
                .ToList();
            ignoredNodes = ignored;
            return true;
        }

        private static Node? TryTranslateGuardCollectionBody(
            SqlGuardActionPlan actionPlan, Entity targetEntity, DomainExpression expression) {
            var translation = actionPlan.FindTranslation(
                targetEntity.Name, SqlGuardTranslationKind.Predicate, expression);
            if (translation?.Predicate is not { } predicate)
                return null;
            return predicate;
        }

        private static Node? TryTranslateGuardCollectionConjunction(
            SqlGuardActionPlan actionPlan, Entity targetEntity, DomainExpression expression) {
            var conjuncts = new List<DomainExpression>();
            CollectConjuncts(expression, conjuncts);
            if (conjuncts.Count < 2)
                return null;
            Node? combined = null;
            foreach (var conjunct in conjuncts) {
                var translated = TryTranslateGuardCollectionBody(actionPlan, targetEntity, conjunct);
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

        private static SqlGuardValue? TryRenderGuardValue(
            SqlGuardActionPlan actionPlan, string rootEntityName, DomainExpression expression) {
            _ = rootEntityName;
            var translation = actionPlan.FindTranslation(null, SqlGuardTranslationKind.Value, expression);
            return translation?.Value;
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
                        if (scope.Navigations.Any(navigation => string.Equals(navigation.Name, property.Name, StringComparison.Ordinal)
                            && navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany))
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
                        if (scope.Navigations.Any(navigation => string.Equals(navigation.Name, property.Name, StringComparison.Ordinal)
                            && navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany))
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

        private static IReadOnlyList<QueryLoadNormalizedDateTimeParameter> BuildNormalized(SqlGuardActionPlan actionPlan) =>
            [.. actionPlan.Parameters
                .Where(parameter => parameter.IsNormalizedDateTime)
                .Select(parameter => new QueryLoadNormalizedDateTimeParameter(
                    parameter.Name,
                    parameter.NormalizedLocalName!,
                    parameter.Name + "Utc"))];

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
    }
}
