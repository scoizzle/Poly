using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Extensions.Storage;

/// <summary>How a storage load is shaped into SQL statements.</summary>
public enum QueryLoadShape {
    Single,
    Split,
}

/// <summary>The explicit reason a query uses a single statement or splits into several.</summary>
public enum QueryLoadSplitReason {
    /// <summary>A single statement was chosen: zero/one collection branch or bounded enough rows/width.</summary>
    None,
    /// <summary>Two or more unbounded collection branches would multiply rows; the query splits.</summary>
    TwoUnboundedCollectionBranches,
    /// <summary>The product of collection branch fan-outs exceeds the single-query fan-out bound.</summary>
    FanOutExceeded,
    /// <summary>The estimated joined row count exceeds the single-query row bound.</summary>
    RowEstimateExceeded,
    /// <summary>The estimated joined column values exceed the single-query column-width bound.</summary>
    ColumnValuesExceeded,
}

/// <summary>Thresholds for deciding single-vs-split query shape, calibratable per SQL dialect.</summary>
public sealed record QueryShapeCalibration(
    int UnboundedBranchEstimate,
    int MaxSingleQueryFanOut,
    int MaxSingleQueryRows,
    int MaxSingleQueryColumnValues) {
    /// <summary>SQLite and generic defaults: conservative because extra split round trips cost more.</summary>
    public static QueryShapeCalibration Default { get; } = new(
        UnboundedBranchEstimate: 8,
        MaxSingleQueryFanOut: 16,
        MaxSingleQueryRows: 64,
        MaxSingleQueryColumnValues: 512);

    /// <summary>Returns the calibration for one dialect name, preserving current SQLite/default values.</summary>
    public static QueryShapeCalibration ForDialect(string? dialectName) => dialectName switch {
        // SQL Server and MySQL share the conservative defaults until their measured round-trip
        // costs justify a different calibration; the seam exists per dialect by name.
        "sqlserver" or "mysql" => Default,
        _ => Default,
    };
}

/// <summary>
/// One place for the single-query versus split-query thresholds (#1717), moved into storage so
/// query load plans are published during analysis. SQLite understates the cost of split round
/// trips, so the defaults stay conservative.
/// </summary>
public static class QueryLoadShapePlanner {
    public const int UnboundedBranchEstimate = 8;
    public const int MaxSingleQueryFanOut = 16;
    public const int MaxSingleQueryRows = 64;
    public const int MaxSingleQueryColumnValues = 512;

    /// <summary>True when the load should use <c>AsSplitQuery()</c> under default calibration.</summary>
    public static bool ShouldSplit(int collectionBranchCount, IReadOnlyList<int?> branchBounds, int joinDepth, int columnWidth) =>
        ShouldSplit(collectionBranchCount, branchBounds, joinDepth, columnWidth, QueryShapeCalibration.Default);

    /// <summary>True when the load should use <c>AsSplitQuery()</c> under the dialect's calibration.</summary>
    public static bool ShouldSplit(
        int collectionBranchCount,
        IReadOnlyList<int?> branchBounds,
        int joinDepth,
        int columnWidth,
        QueryShapeCalibration calibration) {
        ArgumentNullException.ThrowIfNull(calibration);
        return Decide(collectionBranchCount, branchBounds, joinDepth, columnWidth, calibration).Shape == QueryLoadShape.Split;
    }

    /// <summary>Computes the shape and the explicit reason for one estimated query.</summary>
    public static (QueryLoadShape Shape, QueryLoadSplitReason Reason) Decide(
        int collectionBranchCount,
        IReadOnlyList<int?> branchBounds,
        int joinDepth,
        int columnWidth,
        QueryShapeCalibration calibration) {
        ArgumentNullException.ThrowIfNull(calibration);
        if (collectionBranchCount <= 1)
            return (QueryLoadShape.Single, QueryLoadSplitReason.None);
        var unbounded = 0;
        long fanOut = 1;
        foreach (var bound in branchBounds) {
            if (bound is null) {
                unbounded++;
                fanOut *= calibration.UnboundedBranchEstimate;
            }
            else {
                fanOut *= Math.Max(1, bound.Value);
            }
        }
        if (unbounded >= 2)
            return (QueryLoadShape.Split, QueryLoadSplitReason.TwoUnboundedCollectionBranches);
        if (fanOut > calibration.MaxSingleQueryFanOut)
            return (QueryLoadShape.Split, QueryLoadSplitReason.FanOutExceeded);
        var rows = fanOut * Math.Max(1, joinDepth);
        if (rows > calibration.MaxSingleQueryRows)
            return (QueryLoadShape.Split, QueryLoadSplitReason.RowEstimateExceeded);
        var columnValues = rows * Math.Max(1, columnWidth);
        return columnValues > calibration.MaxSingleQueryColumnValues
            ? (QueryLoadShape.Split, QueryLoadSplitReason.ColumnValuesExceeded)
            : (QueryLoadShape.Single, QueryLoadSplitReason.None);
    }
}

/// <summary>One step of an EF include path (navigation name, collection or reference, target entity).</summary>
public sealed record QueryLoadIncludeStep(string Navigation, bool IsCollection, string TargetEntity, bool NullForgiving);

/// <summary>A rendered structural include path (Include/ThenInclude chain) from the query root.</summary>
public sealed record QueryLoadIncludePath(IReadOnlyList<QueryLoadIncludeStep> Steps);

/// <summary>A filtered (or bounded/full) collection include derived from a guard or effect term.</summary>
public sealed record QueryLoadCollectionInclude(
    string Navigation,
    string ItemParameterName,
    Node? Predicate,
    Node? TakeBound,
    bool IsFiltered,
    bool FromEffectCondition,
    IReadOnlyList<string> SourceNavigationPaths) {
    /// <summary>The item parameter name the SQL guard translation uses; Product maps it to a unique local.</summary>
    public string CanonicalItemName => ItemParameterName;
}

/// <summary>Estimated values feeding the single-vs-split decision and published for inspection.</summary>
public sealed record QueryLoadEstimates(
    int CollectionBranchCount,
    int JoinDepth,
    int ColumnWidth,
    long FanOut,
    long EstimatedRows,
    long EstimatedColumnValues,
    IReadOnlyList<int?> BranchBounds,
    IReadOnlyList<string> CollectionBranchPaths);

/// <summary>The load shape for one root of a query (e.g. this or an entity-reference parameter).</summary>
public sealed record QueryLoadRootPlan(
    string Name,
    string Entity,
    IReadOnlyList<QueryLoadIncludePath> IncludePaths,
    QueryLoadEstimates Estimates,
    QueryLoadShape Shape,
    QueryLoadSplitReason SplitReason,
    string? SplitExplanation,
    bool HasInversePair) {
    public bool Split => Shape == QueryLoadShape.Split;
}

/// <summary>Normalized DateTime parameter metadata rendered as handler locals.</summary>
public sealed record QueryLoadNormalizedDateTimeParameter(
    string ParameterName,
    string CanonicalSqlName,
    string PreferredLocalName);

/// <summary>One aggregate-fact decision: projected scalar subquery vs loaded rows, and hydration state.</summary>
public sealed record QueryLoadFactDecision(
    ActionAggregateFact Fact,
    bool IsSqlLowerable,
    SqlGuardRefusal? Refusal,
    Node? Sql,
    bool Projectable,
    bool RowHydrationForced,
    IReadOnlyList<string> NavigationPaths) {
    public string ParameterName => Fact.ParameterName;
}

/// <summary>A generic read/query plan for a policy, create route or subscription site.</summary>
public sealed record QueryLoadReadPlan(
    ActionReadPlan Reads,
    IReadOnlyList<QueryLoadIncludePath> IncludePaths,
    IReadOnlyList<QueryLoadRootPlan> RootPlans,
    QueryLoadEstimates Estimates,
    QueryLoadShape Shape,
    QueryLoadSplitReason SplitReason,
    string? SplitExplanation,
    bool HasInversePair) {
    public bool Split => Shape == QueryLoadShape.Split;
    public QueryLoadRootPlan? FindRoot(string name) =>
        RootPlans.FirstOrDefault(root => string.Equals(root.Name, name, StringComparison.Ordinal));
}

/// <summary>One action's query load plan: effective reads, filtered includes, facts, shape and reasons.</summary>
public sealed record QueryLoadActionPlan(
    Entity Entity,
    Action Action,
    string? StageName,
    ActionReadPlan Reads,
    IReadOnlyList<QueryLoadCollectionInclude> CollectionIncludes,
    IReadOnlySet<DomainExpression> IgnoredGuardNodes,
    IReadOnlySet<DomainExpression> IgnoredEffectConditionNodes,
    IReadOnlySet<DomainExpression> DecidedNodes,
    IReadOnlyList<QueryLoadFactDecision> Facts,
    bool ProjectsAggregateFacts,
    IReadOnlyList<QueryLoadNormalizedDateTimeParameter> NormalizedDateTimes,
    IReadOnlyList<string> HydrationNavigationPaths,
    IReadOnlyList<QueryLoadIncludePath> IncludePaths,
    IReadOnlyList<QueryLoadRootPlan> RootPlans,
    QueryLoadEstimates Estimates,
    QueryLoadShape Shape,
    QueryLoadSplitReason SplitReason,
    string? SplitExplanation,
    bool HasInversePair,
    bool HasGuardCollectionPlan) {
    /// <summary>When facts are projected, the rows-loaded variant used if projection is unavailable.</summary>
    public QueryLoadActionPlan? LoadedRowsFallback { get; init; }

    /// <summary>Navigation paths whose rows are forced by a refused aggregate fact.</summary>
    public IReadOnlyList<string> FactHydrationNavigationPaths { get; init; } = [];

    /// <summary>Navigation paths whose rows are forced by a refused guard without a safe filtered include.</summary>
    public IReadOnlyList<string> GuardHydrationNavigationPaths { get; init; } = [];

    /// <summary>Navigation paths this load variant hydrates with an unfiltered full include.</summary>
    public IReadOnlyList<string> FullHydrationNavigationPaths { get; init; } = [];

    public bool Split => Shape == QueryLoadShape.Split;

    public IReadOnlyList<string> ProjectedFactParameters =>
        Facts.Where(fact => fact.Projectable).Select(fact => fact.ParameterName).ToList();

    public QueryLoadRootPlan? FindRoot(string name) =>
        RootPlans.FirstOrDefault(root => string.Equals(root.Name, name, StringComparison.Ordinal));
}

/// <summary>One entity/stage policy's query plan: SQL predicate or in-memory fallback reads/shape.</summary>
public sealed record QueryLoadPolicyPlan(
    Entity Entity,
    Policy Policy,
    string PolicyName,
    string? StageName,
    Node? Predicate,
    SqlGuardRefusal? Refusal,
    bool IsSqlLowerable,
    IReadOnlyList<string> HydrationNavigationPaths,
    ActionReadPlan Reads,
    IReadOnlyList<QueryLoadIncludePath> IncludePaths,
    IReadOnlyList<QueryLoadRootPlan> RootPlans,
    QueryLoadEstimates Estimates,
    QueryLoadShape Shape,
    QueryLoadSplitReason SplitReason,
    string? SplitExplanation,
    bool HasInversePair) {
    public bool Split => Shape == QueryLoadShape.Split;
}

/// <summary>One subscription watcher/entry read plan and query shape.</summary>
public sealed record QueryLoadSubscriptionPlan(
    string Entity,
    string Name,
    bool IncludeRelationship,
    ActionReadPlan Reads,
    IReadOnlyList<QueryLoadIncludePath> IncludePaths,
    IReadOnlyList<QueryLoadRootPlan> RootPlans,
    QueryLoadEstimates Estimates,
    QueryLoadShape Shape,
    QueryLoadSplitReason SplitReason,
    string? SplitExplanation,
    bool HasInversePair) {
    public bool Split => Shape == QueryLoadShape.Split;
    public SubscriptionPlanEntry? SubscriptionEntry { get; init; }
}

/// <summary>The complete domain query load plan published by <see cref="QueryLoadPlanPass"/>.</summary>
public sealed record QueryLoadPlan(
    IReadOnlyList<QueryLoadActionPlan> Actions,
    IReadOnlyList<QueryLoadPolicyPlan> Policies,
    IReadOnlyList<QueryLoadSubscriptionPlan> Subscriptions,
    IReadOnlyList<QueryLoadSubscriptionPlan> SubscriptionEntries,
    IReadOnlyList<QueryLoadReadPlan> Creates) {
    public QueryLoadActionPlan? FindActionPlan(Entity entity, Action action) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        foreach (var plan in Actions)
            if (ReferenceEquals(plan.Action, action))
                return plan;
        return FindActionPlan(entity.Name, action.Name);
    }

    public QueryLoadActionPlan? FindActionPlan(Entity entity, string actionName) {
        ArgumentNullException.ThrowIfNull(entity);
        return FindActionPlan(entity.Name, actionName);
    }

    public QueryLoadActionPlan? FindActionPlan(string entityName, string actionName) =>
        Actions.FirstOrDefault(plan =>
            string.Equals(plan.Entity.Name, entityName, StringComparison.Ordinal)
            && string.Equals(plan.Action.Name, actionName, StringComparison.Ordinal));

    public QueryLoadPolicyPlan? FindPolicyPlan(Entity entity, Policy policy) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(policy);
        foreach (var plan in Policies)
            if (ReferenceEquals(plan.Policy, policy))
                return plan;
        return Policies.FirstOrDefault(plan =>
            string.Equals(plan.Entity.Name, entity.Name, StringComparison.Ordinal)
            && string.Equals(plan.PolicyName, policy.Name, StringComparison.Ordinal));
    }

    public QueryLoadPolicyPlan? FindPolicyPlan(Entity entity, string policyName) {
        ArgumentNullException.ThrowIfNull(entity);
        return FindPolicyPlan(entity.Name, policyName);
    }

    public QueryLoadPolicyPlan? FindPolicyPlan(string entityName, string policyName) =>
        Policies.FirstOrDefault(plan =>
            string.Equals(plan.Entity.Name, entityName, StringComparison.Ordinal)
            && string.Equals(plan.PolicyName, policyName, StringComparison.Ordinal));

    public QueryLoadSubscriptionPlan? FindSubscriptionPlan(string entityName, string name, bool includeRelationship = true) =>
        Subscriptions.FirstOrDefault(plan =>
            string.Equals(plan.Entity, entityName, StringComparison.Ordinal)
            && string.Equals(plan.Name, name, StringComparison.Ordinal)
            && plan.IncludeRelationship == includeRelationship);

    public QueryLoadSubscriptionPlan? FindSubscriptionEntryPlan(SubscriptionPlanEntry entry) {
        ArgumentNullException.ThrowIfNull(entry);
        return SubscriptionEntries.FirstOrDefault(plan =>
            ReferenceEquals(plan.SubscriptionEntry, entry)
            || plan.SubscriptionEntry is { } candidate
                && string.Equals(candidate.SubscriptionId, entry.SubscriptionId, StringComparison.Ordinal)
                && string.Equals(candidate.ConsumerEntityName, entry.ConsumerEntityName, StringComparison.Ordinal));
    }

    public QueryLoadReadPlan? FindCreatePlan(string entityName) =>
        Creates.FirstOrDefault(plan => string.Equals(plan.Reads.Entity, entityName, StringComparison.Ordinal));
}

/// <summary>Per-domain published query load plan (<see cref="QueryLoadPlanPass"/>).</summary>
public sealed record QueryLoadPlanMetadata(QueryLoadPlan Plan) : IAnalysisMetadata;

/// <summary>Shared fail-closed accessors for <see cref="QueryLoadPlanMetadata"/>.</summary>
public static class QueryLoadPlanExtensions {
    public static QueryLoadPlan? GetQueryLoadPlan(this INodeMetadataProvider provider, Domain domain) {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(domain);
        return provider.GetMetadata<QueryLoadPlanMetadata>(domain)?.Plan;
    }

    public static QueryLoadPlan RequireQueryLoadPlan(this INodeMetadataProvider provider, Domain domain) {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(domain);
        return provider.RequireMetadata<QueryLoadPlanMetadata>(domain).Plan;
    }
}
