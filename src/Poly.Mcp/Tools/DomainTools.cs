using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;

using ModelContextProtocol.Server;

using Poly.AbstractSyntax.Analysis;
using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Queries;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Storage;
using Poly.Mcp.Sessions;
using Poly.Mcp.Surface;

namespace Poly.Mcp.Tools;

// ── Shared response types ──────────────────────────────────────

/// <summary>
/// Response envelope for V3 MCP tool responses.
/// Combines a concise human-readable message with structured data for agents/UI.
/// </summary>
internal sealed record DomainToolResponse(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("sessionId")] string? SessionId = null,
    [property: JsonPropertyName("revision")] long? Revision = null,
    [property: JsonPropertyName("data")] object? Data = null,
    [property: JsonPropertyName("diagnostics")] IReadOnlyList<string>? Diagnostics = null,
    [property: JsonPropertyName("affordances")] IReadOnlyList<string>? Affordances = null
);

/// <summary>
/// Structured overview payload for <c>get_domain_overview</c>.
/// </summary>
internal sealed record DomainOverviewData(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("entityCount")] int EntityCount,
    [property: JsonPropertyName("entityNames")] IReadOnlyList<string> EntityNames,
    [property: JsonPropertyName("primitiveCount")] int PrimitiveCount,
    [property: JsonPropertyName("relationshipCount")] int RelationshipCount,
    [property: JsonPropertyName("valueTypeCount")] int ValueTypeCount,
    [property: JsonPropertyName("commitGroups")] IReadOnlyList<CommitGroupFact>? CommitGroups = null,
    [property: JsonPropertyName("actionWrites")] IReadOnlyList<ActionWriteFact>? ActionWrites = null,
    [property: JsonPropertyName("sqlGuardRefusals")] IReadOnlyList<SqlGuardRefusalFact>? SqlGuardRefusals = null
) {
    /// <summary>Every workspace domain's overview, present only on a multi-domain directory workspace.</summary>
    [JsonPropertyName("domains"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DomainOverviewData>? Domains { get; init; }
}

/// <summary>
/// Structured entity detail payload for <c>get_entity_detail</c>.
/// </summary>
internal sealed record EntityDetailData(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("properties")] IReadOnlyList<PropertyData> Properties,
    [property: JsonPropertyName("stages")] IReadOnlyList<StageData> Stages,
    [property: JsonPropertyName("actions")] IReadOnlyList<ActionData> Actions,
    [property: JsonPropertyName("policies")] IReadOnlyList<string> Policies,
    [property: JsonPropertyName("navigations")] IReadOnlyList<NavigationData>? Navigations = null,
    [property: JsonPropertyName("visibility")] string? Visibility = null,
    [property: JsonPropertyName("actor")] ActorData? Actor = null
) {
    [JsonPropertyName("commitGroups"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CommitGroupFact>? CommitGroups { get; init; }

    [JsonPropertyName("actionWrites"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ActionWriteFact>? ActionWrites { get; init; }

    [JsonPropertyName("sqlGuardRefusals"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SqlGuardRefusalFact>? SqlGuardRefusals { get; init; }
}

internal sealed record ActorData(
    [property: JsonPropertyName("principalKey")] string PrincipalKeyProperty,
    [property: JsonPropertyName("claims")] IReadOnlyList<string> ClaimProperties,
    [property: JsonPropertyName("storageMode")] string? StorageMode
);

internal sealed record PropertyData(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type")] string TypeName,
    [property: JsonPropertyName("constraintCount")] int ConstraintCount
);

internal sealed record SubscriptionData(
    [property: JsonPropertyName("relationshipName")] string RelationshipName,
    [property: JsonPropertyName("stageNames")] IReadOnlyList<string> StageNames,
    [property: JsonPropertyName("quantifier")] string Quantifier,
    [property: JsonPropertyName("effectCount")] int EffectCount
);

internal sealed record StageData(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("actions")] IReadOnlyList<string> Actions,
    [property: JsonPropertyName("subscriptions")] IReadOnlyList<SubscriptionData> Subscriptions
);

internal sealed record ActionData(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("parameters")] IReadOnlyList<string> Parameters,
    [property: JsonPropertyName("effectCount")] int EffectCount,
    [property: JsonPropertyName("visibility")] string? Visibility = null
);

/// <summary>
/// Structured analysis payload for <c>get_domain_analysis</c>.
/// </summary>
internal sealed record NavigationData(
    [property: JsonPropertyName("relationshipName")] string RelationshipName,
    [property: JsonPropertyName("relatedEntity")] string RelatedEntityName,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("cardinality")] string Cardinality,
    [property: JsonPropertyName("sourceOwnsTarget")] bool SourceOwnsTarget
);

internal sealed record AnalysisData(
    [property: JsonPropertyName("errorCount")] int ErrorCount,
    [property: JsonPropertyName("warningCount")] int WarningCount,
    [property: JsonPropertyName("infoCount")] int InfoCount,
    [property: JsonPropertyName("hintCount")] int HintCount,
    [property: JsonPropertyName("hasErrors")] bool HasErrors,
    [property: JsonPropertyName("messages")] IReadOnlyList<string> Messages,
    [property: JsonPropertyName("entityCount")] int EntityCount = 0,
    [property: JsonPropertyName("relationshipCount")] int RelationshipCount = 0,
    [property: JsonPropertyName("rootEntityNames")] IReadOnlyList<string>? RootEntityNames = null,
    [property: JsonPropertyName("createInCount")] int CreateInCount = 0,
    [property: JsonPropertyName("subscriptionCount")] int SubscriptionCount = 0,
    [property: JsonPropertyName("actionSummary")] IReadOnlyList<ActionFact>? ActionSummary = null,
    [property: JsonPropertyName("hasStorageMapping")] bool HasStorageMapping = false,
    [property: JsonPropertyName("aggregateRootCount")] int AggregateRootCount = 0,
    [property: JsonPropertyName("aggregates")] IReadOnlyList<AggregateFact>? Aggregates = null,
    [property: JsonPropertyName("subscriptionPlans")] IReadOnlyList<SubscriptionPlanFact>? SubscriptionPlans = null,
    [property: JsonPropertyName("commitGroups")] IReadOnlyList<CommitGroupFact>? CommitGroups = null,
    [property: JsonPropertyName("diagnosticFacts")] IReadOnlyList<DiagnosticFact>? DiagnosticFacts = null,
    [property: JsonPropertyName("actionInvariants")] IReadOnlyList<ActionInvariantFact>? ActionInvariants = null,
    [property: JsonPropertyName("guardClosedProperties")] IReadOnlyList<GuardClosedFact>? GuardClosedProperties = null,
    [property: JsonPropertyName("actionWrites")] IReadOnlyList<ActionWriteFact>? ActionWrites = null,
    [property: JsonPropertyName("sqlGuardRefusals")] IReadOnlyList<SqlGuardRefusalFact>? SqlGuardRefusals = null
);

/// <summary>
/// One action in one stage context (<see cref="StageName"/> is null for a stage-less entity), as the
/// analysis proved it: the guard policies that hold, each property's narrowed range and merged
/// constraints, and the postcondition each assign must respect. Read-only (#367 C-5).
/// </summary>
internal sealed record ActionInvariantFact(
    [property: JsonPropertyName("entityName")] string EntityName,
    [property: JsonPropertyName("actionName")] string ActionName,
    [property: JsonPropertyName("stageName")] string? StageName,
    [property: JsonPropertyName("preconditions")] IReadOnlyList<string> Preconditions,
    [property: JsonPropertyName("properties")] IReadOnlyList<PropertyInvariantFact> Properties,
    [property: JsonPropertyName("postconditions")] IReadOnlyList<PostconditionFact> Postconditions
);

/// <summary>A property inside an action context: numeric bounds (null = unbounded) and constraint text.</summary>
internal sealed record PropertyInvariantFact(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("min")] decimal? Min,
    [property: JsonPropertyName("max")] decimal? Max,
    [property: JsonPropertyName("constraints")] IReadOnlyList<string> Constraints
);

/// <summary>What an assign to <see cref="TargetProperty"/> must satisfy, and the range its value can take.</summary>
internal sealed record PostconditionFact(
    [property: JsonPropertyName("targetProperty")] string TargetProperty,
    [property: JsonPropertyName("declaringAction")] string DeclaringAction,
    [property: JsonPropertyName("min")] decimal? Min,
    [property: JsonPropertyName("max")] decimal? Max,
    [property: JsonPropertyName("constraints")] IReadOnlyList<string> Constraints
);

/// <summary>Properties of one entity whose every writer is proven to keep them within their declared constraints.</summary>
internal sealed record GuardClosedFact(
    [property: JsonPropertyName("entityName")] string EntityName,
    [property: JsonPropertyName("propertyNames")] IReadOnlyList<string> PropertyNames
);

/// <summary>
/// One diagnostic with its anchor: severity, code, and the written element path. The
/// string <c>messages</c> list is the human-readable twin of this; a reader that needs to
/// link a consequence back to the element it came from reads this.
/// </summary>
internal sealed record DiagnosticFact(
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("elementPath")] string ElementPath,
    [property: JsonPropertyName("message")] string Message
);

internal sealed record ActionFact(
    [property: JsonPropertyName("entityName")] string EntityName,
    [property: JsonPropertyName("actionName")] string ActionName,
    [property: JsonPropertyName("stageName")] string? StageName,
    [property: JsonPropertyName("resultType")] string? ResultTypeName
);

/// <summary>Aggregate ownership fact: one root plus its transitive members.</summary>
internal sealed record AggregateFact(
    [property: JsonPropertyName("rootName")] string RootName,
    [property: JsonPropertyName("memberNames")] IReadOnlyList<string> MemberNames
);

/// <summary>
/// Stage (or entity-level, when <see cref="StageName"/> is null) subscription plan
/// for a relationship — which target stages it watches and with which quantifiers.
/// </summary>
internal sealed record SubscriptionPlanFact(
    [property: JsonPropertyName("entityName")] string EntityName,
    [property: JsonPropertyName("stageName")] string? StageName,
    [property: JsonPropertyName("relationshipName")] string RelationshipName,
    [property: JsonPropertyName("targetStageNames")] IReadOnlyList<string> TargetStageNames,
    [property: JsonPropertyName("quantifiers")] IReadOnlyList<string> Quantifiers,
    [property: JsonPropertyName("observableKinds")] IReadOnlyList<string>? ObservableKinds = null,
    [property: JsonPropertyName("observableNames")] IReadOnlyList<string>? ObservableNames = null,
    [property: JsonPropertyName("producerEntityNames")] IReadOnlyList<string>? ProducerEntityNames = null,
    [property: JsonPropertyName("receiverKeyPropertyNames")] IReadOnlyList<string>? ReceiverKeyPropertyNames = null,
    [property: JsonPropertyName("carriedFields")] IReadOnlyList<string>? CarriedFields = null,
    [property: JsonPropertyName("commitGroups")] IReadOnlyList<string>? CommitGroups = null,
    [property: JsonPropertyName("firesOnCreate")] bool FiresOnCreate = false,
    [property: JsonPropertyName("isBoundary")] bool IsBoundary = false,
    [property: JsonPropertyName("boundaryReasons")] IReadOnlyList<string>? BoundaryReasons = null,
    [property: JsonPropertyName("requiresCycleBackstop")] bool RequiresCycleBackstop = false,
    [property: JsonPropertyName("cycleTerminationProven")] bool CycleTerminationProven = true
);

/// <summary>One inferred commit group rooted at a producer aggregate root observable and its inline subscriber steps.</summary>
internal sealed record CommitGroupFact(
    [property: JsonPropertyName("commitGroup")] string CommitGroup,
    [property: JsonPropertyName("producerDomainName")] string ProducerDomainName,
    [property: JsonPropertyName("producerEntityName")] string ProducerEntityName,
    [property: JsonPropertyName("producerContractName")] string? ProducerContractName,
    [property: JsonPropertyName("observableKind")] string ObservableKind,
    [property: JsonPropertyName("observableName")] string ObservableName,
    [property: JsonPropertyName("isBoundary")] bool IsBoundary,
    [property: JsonPropertyName("boundaryReason")] string? BoundaryReason,
    [property: JsonPropertyName("requiresCycleBackstop")] bool RequiresCycleBackstop,
    [property: JsonPropertyName("cycleTerminationProven")] bool CycleTerminationProven,
    [property: JsonPropertyName("subscriberSteps")] IReadOnlyList<CommitGroupStepFact> SubscriberSteps,
    [property: JsonPropertyName("producerAggregateRoot")] string? ProducerAggregateRoot = null,
    [property: JsonPropertyName("memberObservables")] IReadOnlyList<CommitGroupObservableFact>? MemberObservables = null,
    [property: JsonPropertyName("crossesAggregateBoundary")] bool CrossesAggregateBoundary = false,
    [property: JsonPropertyName("crossAggregateWrites")] IReadOnlyList<CommitGroupWriteFact>? CrossAggregateWrites = null
);

internal sealed record CommitGroupObservableFact(
    [property: JsonPropertyName("producerEntityName")] string ProducerEntityName,
    [property: JsonPropertyName("producerAggregateRoot")] string ProducerAggregateRoot,
    [property: JsonPropertyName("observableKind")] string ObservableKind,
    [property: JsonPropertyName("observableName")] string ObservableName,
    [property: JsonPropertyName("subscriptionIds")] IReadOnlyList<string> SubscriptionIds
);

internal sealed record CommitGroupWriteFact(
    [property: JsonPropertyName("subscriptionId")] string SubscriptionId,
    [property: JsonPropertyName("consumerDomainName")] string ConsumerDomainName,
    [property: JsonPropertyName("consumerEntityName")] string ConsumerEntityName,
    [property: JsonPropertyName("consumerStageName")] string? ConsumerStageName,
    [property: JsonPropertyName("consumerAggregateRoot")] string ConsumerAggregateRoot,
    [property: JsonPropertyName("targetDomainName")] string TargetDomainName,
    [property: JsonPropertyName("targetEntityName")] string TargetEntityName,
    [property: JsonPropertyName("targetAggregateRoot")] string TargetAggregateRoot,
    [property: JsonPropertyName("effectKind")] string EffectKind
);

internal sealed record ActionWriteFact(
    [property: JsonPropertyName("entityName")] string EntityName,
    [property: JsonPropertyName("actionName")] string ActionName,
    [property: JsonPropertyName("stageName")] string? StageName,
    [property: JsonPropertyName("aggregateRoot")] string AggregateRoot,
    [property: JsonPropertyName("crossesAggregateBoundary")] bool CrossesAggregateBoundary,
    [property: JsonPropertyName("writes")] IReadOnlyList<AggregateWriteTargetFact> Writes
);

internal sealed record SqlGuardRefusalFact(
    [property: JsonPropertyName("siteKind")] string SiteKind,
    [property: JsonPropertyName("entityName")] string EntityName,
    [property: JsonPropertyName("actionName")] string? ActionName,
    [property: JsonPropertyName("stageName")] string? StageName,
    [property: JsonPropertyName("guardName")] string? GuardName,
    [property: JsonPropertyName("factName")] string? FactName,
    [property: JsonPropertyName("elementPath")] string ElementPath,
    [property: JsonPropertyName("reasonKind")] string ReasonKind,
    [property: JsonPropertyName("message")] string Message
);

internal sealed record AggregateWriteTargetFact(
    [property: JsonPropertyName("domainName")] string DomainName,
    [property: JsonPropertyName("entityName")] string EntityName,
    [property: JsonPropertyName("aggregateRoot")] string AggregateRoot,
    [property: JsonPropertyName("effectKind")] string EffectKind,
    [property: JsonPropertyName("crossesAggregateBoundary")] bool CrossesAggregateBoundary
);

internal sealed record CommitGroupStepFact(
    [property: JsonPropertyName("subscriptionId")] string SubscriptionId,
    [property: JsonPropertyName("consumerDomainName")] string ConsumerDomainName,
    [property: JsonPropertyName("consumerEntityName")] string ConsumerEntityName,
    [property: JsonPropertyName("consumerStageName")] string? ConsumerStageName,
    [property: JsonPropertyName("relationshipName")] string RelationshipName,
    [property: JsonPropertyName("observableKind")] string ObservableKind,
    [property: JsonPropertyName("observableName")] string ObservableName,
    [property: JsonPropertyName("peerBinding")] string? PeerBinding,
    [property: JsonPropertyName("carriedFields")] IReadOnlyList<string> CarriedFields,
    [property: JsonPropertyName("firesOnCreate")] bool FiresOnCreate,
    [property: JsonPropertyName("commitGroup")] string CommitGroup,
    [property: JsonPropertyName("isBoundary")] bool IsBoundary,
    [property: JsonPropertyName("boundaryReason")] string? BoundaryReason,
    [property: JsonPropertyName("requiresCycleBackstop")] bool RequiresCycleBackstop,
    [property: JsonPropertyName("cycleTerminationProven")] bool CycleTerminationProven
);

/// <summary>
/// One finding from a dry-run DSL validation. The code is what a reader categorizes on,
/// and the path anchors it to the written element when the proposal analyzed far enough
/// to keep its tree.
/// </summary>
internal sealed record DslFinding(
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("elementPath")] string ElementPath,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("line"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Line = null,
    [property: JsonPropertyName("column"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Column = null
);

/// <summary>
/// Structured payload for <c>validate_dsl</c>, and for a rejected <c>apply_dsl</c>.
/// Counts describe the proposed domain; a rejected proposal has no accepted tree, so its
/// <see cref="EntityCount"/> and <see cref="RelationshipCount"/> are zero.
/// </summary>
internal sealed record DslValidationData(
    [property: JsonPropertyName("domainName")] string DomainName,
    [property: JsonPropertyName("valid")] bool Valid,
    [property: JsonPropertyName("entityCount")] int EntityCount,
    [property: JsonPropertyName("relationshipCount")] int RelationshipCount,
    [property: JsonPropertyName("errorCount")] int ErrorCount,
    [property: JsonPropertyName("warningCount")] int WarningCount,
    [property: JsonPropertyName("hintCount")] int HintCount,
    [property: JsonPropertyName("findings")] IReadOnlyList<DslFinding> Findings
);

/// <summary>Structured payload for <c>get_domain_report</c>.</summary>
internal sealed record DomainReportData(
    [property: JsonPropertyName("markdown")] string Markdown,
    [property: JsonPropertyName("entityCount")] int EntityCount);

// ── Tool classes ───────────────────────────────────────────────

/// <summary>
/// Tools for managing V3 domain sessions.
/// </summary>
internal sealed class SessionTool(ISessionStore store, ILogger<SessionTool> logger) {
    /// <summary>
    /// Creates a new domain session with the canonical built-in primitive types.
    /// The bootstrapped domain includes canonical primitives (Boolean, Number, Text, Uuid, Binary)
    /// plus Temporal types (Date, Time, DateTime, Duration) loaded implicitly at Load.
    /// Returns a sessionId that must be passed to other tools.
    /// </summary>
    public DomainToolResponse CreateDomainSession(
        [Description("Name for the new domain (e.g. 'Orders', 'Inventory')")] string domainName) {
        if (!DslTokenReader.IsIdentifier(domainName))
            return new DomainToolResponse(
                Success: false,
                Message: InvalidNameMessage(domainName),
                Affordances: ["create_domain_session"]);
        var (sessionId, state) = store.Create(domainName);
        logger.LogInformation("create_domain_session {Domain} -> {SessionId}", domainName, sessionId);
        return new DomainToolResponse(
            Success: true,
            Message: $"Domain '{domainName}' created with built-in types.",
            SessionId: sessionId,
            Revision: state.Revision,
            Affordances: ["add", "get_domain_overview"]
        );
    }

    private static string InvalidNameMessage(string? name) =>
        $"Name '{name}' is not a valid name: use a letter or '_' followed by letters, digits or '_', and not a DSL keyword "
        + "(a property may also be named Text, Number or Boolean when its type is a primitive). This is the rule apply_dsl uses.";
}

/// <summary>
/// Tools for querying V3 domain state.
/// </summary>
internal sealed class QueryTool(ISessionStore store, ILogger<QueryTool> logger) {
    /// <summary>
    /// Returns a high-level overview of the domain: entity/primitive/relationship counts and entity names.
    /// </summary>
    public DomainToolResponse GetDomainOverview(
        [Description("Session ID returned by create_domain_session")] string sessionId) {
        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);
        logger.LogDebug("get_domain_overview {SessionId}", sessionId);
        return GetDomainOverview(sessionId, state.Domain, state.LatestAnalysis, state.Revision);
    }

    /// <summary>Overview of one domain in a session's workspace.</summary>
    internal DomainToolResponse GetDomainOverview(string sessionId, Domain domain, AnalysisResult? analysis, long revision) {
        var overviewData = OverviewData(domain, analysis);
        var overview = DomainQueries.Overview(domain);
        return new DomainToolResponse(
            Success: true,
            Message: $"Domain '{overview.Name}': {overview.EntityCount} entities, {overview.PrimitiveTypeCount} primitives, {overview.RelationshipCount} relationships.",
            SessionId: sessionId,
            Revision: revision,
            Data: overviewData,
            Affordances: overview.EntityCount == 0
                ? ["add"]
                : ["get_entity_detail", "add"]
        );
    }

    /// <summary>The overview payload for one domain, shared by the primary and workspace-domain endpoints.</summary>
    internal static DomainOverviewData OverviewData(Domain domain, AnalysisResult? analysis) {
        var overview = DomainQueries.Overview(domain);
        var entityNames = DomainQueries.ListEntities(domain);
        var overviewGroups = analysis is null
            ? []
            : BuildCommitGroups(analysis, domain);
        var overviewPlan = analysis?.GetMetadata<CommitGroupPlanMetadata>(domain);
        var overviewWrites = overviewPlan is null ? [] : BuildActionWrites(overviewPlan);
        var overviewRefusals = BuildSqlGuardRefusals(analysis, domain);
        return new DomainOverviewData(
            overview.Name, overview.EntityCount, entityNames,
            overview.PrimitiveTypeCount, overview.RelationshipCount,
            overview.ValueTypeCount,
            overviewGroups.Count > 0 ? overviewGroups : null,
            overviewWrites.Count > 0 ? overviewWrites : null,
            overviewRefusals.Count > 0 ? overviewRefusals : null
        );
    }

    /// <summary>
    /// Returns details about a specific entity: properties, stages, actions, and policies.
    /// </summary>
    public DomainToolResponse GetEntityDetail(
        [Description("Session ID")] string sessionId,
        [Description("Name of the entity to inspect")] string entityName) {
        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);
        return GetEntityDetail(sessionId, state.Domain, state.LatestAnalysis, entityName, state.Revision);
    }

    /// <summary>Entity detail for one domain in a session's workspace.</summary>
    internal DomainToolResponse GetEntityDetail(
        string sessionId, Domain domain, AnalysisResult? analysis, string entityName, long revision) {
        var detail = DomainQueries.GetEntity(domain, entityName, analysis);
        if (detail is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Entity '{entityName}' not found.",
                SessionId: sessionId,
                Affordances: ["get_domain_overview", "add"]
            );

        var entityGroups = analysis is null
            ? []
            : BuildCommitGroups(analysis, domain)
                .Where(g => string.Equals(g.ProducerEntityName, detail.Name, StringComparison.Ordinal)
                    || string.Equals(g.ProducerAggregateRoot, detail.Name, StringComparison.Ordinal)
                    || (g.MemberObservables?.Any(o =>
                        string.Equals(o.ProducerEntityName, detail.Name, StringComparison.Ordinal)
                        || string.Equals(o.ProducerAggregateRoot, detail.Name, StringComparison.Ordinal)) ?? false)
                    || g.SubscriberSteps.Any(s => string.Equals(s.ConsumerEntityName, detail.Name, StringComparison.Ordinal))
                    || (g.CrossAggregateWrites?.Any(w =>
                        string.Equals(w.ConsumerEntityName, detail.Name, StringComparison.Ordinal)
                        || string.Equals(w.ConsumerAggregateRoot, detail.Name, StringComparison.Ordinal)
                        || string.Equals(w.TargetEntityName, detail.Name, StringComparison.Ordinal)
                        || string.Equals(w.TargetAggregateRoot, detail.Name, StringComparison.Ordinal)) ?? false))
                .ToList();
        var entityWrites = analysis is null
            ? []
            : BuildActionWrites(analysis.GetMetadata<CommitGroupPlanMetadata>(domain))
                .Where(w => string.Equals(w.EntityName, detail.Name, StringComparison.Ordinal))
                .ToList();
        var entityRefusals = BuildSqlGuardRefusals(analysis, domain)
            .Where(r => string.Equals(r.EntityName, detail.Name, StringComparison.Ordinal))
            .ToList();
        var entityNode = domain.Types.OfType<Entity>()
            .FirstOrDefault(candidate => string.Equals(candidate.Name, detail.Name, StringComparison.Ordinal));
        string? ActionVisibility(string actionName) => entityNode?.Actions
            .Concat(entityNode.Stages.SelectMany(stage => stage.Actions))
            .FirstOrDefault(action => string.Equals(action.Name, actionName, StringComparison.Ordinal)) is { } action
                ? InspectService.VisibilityName(action.Visibility)
                : null;
        var data = new EntityDetailData(
            detail.Name,
            detail.Properties.Select(p => new PropertyData(p.Name, p.TypeName, p.ConstraintCount)).ToList(),
            detail.Stages.Select(s => new StageData(
                s.Name, s.ActionNames,
                s.Subscriptions.Select(sub => new SubscriptionData(
                    sub.RelationshipName, sub.StageNames, sub.Quantifier, sub.EffectCount)).ToList())).ToList(),
            detail.Actions.Select(a => new ActionData(a.Name, a.ParameterNames, a.EffectCount, ActionVisibility(a.Name))).ToList(),
            detail.Policies.Select(p => p.Name).ToList(),
            detail.Navigations.Select(n => new NavigationData(
                n.RelationshipName, n.RelatedEntityName, n.Role, n.Cardinality, n.SourceOwnsTarget)).ToList(),
            entityNode is null ? null : InspectService.VisibilityName(entityNode.Visibility),
            detail.Actor is { } actor
                ? new ActorData(actor.PrincipalKeyProperty, actor.ClaimProperties, actor.Mode?.ToString())
                : null
        ) {
            CommitGroups = entityGroups.Count > 0 ? entityGroups : null,
            ActionWrites = entityWrites.Count > 0 ? entityWrites : null,
            SqlGuardRefusals = entityRefusals.Count > 0 ? entityRefusals : null,
        };

        // Stage actions live under Stages[].ActionNames; reporting only the entity-level
        // count reads as "0 actions" for an entity whose actions are all stage actions.
        var stageActionCount = detail.Stages.Sum(s => s.ActionNames.Count);
        return new DomainToolResponse(
            Success: true,
            Message: $"Entity '{entityName}': {detail.Properties.Count} properties, {detail.Stages.Count} stages, "
                + $"{detail.Actions.Count} entity-level actions, {stageActionCount} stage actions.",
            SessionId: sessionId,
            Revision: revision,
            Data: data,
            Affordances: ["add", "get_domain_overview"]
        );
    }

    /// <summary>
    /// Returns analysis diagnostics and structured domain facts for the current domain state.
    /// Structured facts (roots, aggregates, topology, action names, subscription plans) are
    /// derived from LatestAnalysis metadata.
    /// </summary>
    public DomainToolResponse GetDomainAnalysis(
        [Description("Session ID")] string sessionId) {
        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);
        return GetDomainAnalysis(sessionId, state.Domain, state.LatestAnalysis, state.Revision);
    }

    /// <summary>Analysis facts for one domain in a session's workspace.</summary>
    internal DomainToolResponse GetDomainAnalysis(string sessionId, Domain domain, AnalysisResult? analysis, long revision) {
        if (analysis is null)
            return new DomainToolResponse(
                Success: false,
                Message: "No analysis available.",
                SessionId: sessionId,
                Affordances: ["get_domain_overview"]
            );

        var summary = DomainQueries.GetAnalysisSummary(analysis, domain);

        // SA′.3: Count hint diagnostics separately from infoCount (Hint ≠ Information severity).
        var hintCount = analysis.Diagnostics
            .Count(d => d.Severity == DiagnosticSeverity.Hint);

        // ── Structured facts from LatestAnalysis metadata ──

        var entityCount = domain.Types.OfType<Entity>().Count();
        var relationshipCount = analysis.GetAllRelationships(domain).Count;

        // Root entities from the resolved ownership aggregate: a parentless entity is a
        // root there. The structure bag alone only knows "declares a required reference",
        // which is a different question and reads as non-root for reference-only shapes
        // (Lead.account) that the aggregate resolves as roots.
        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)?.Aggregate;
        var rootEntityNames = aggregate is not null
            ? aggregate.Entities.Where(e => e.IsRoot).Select(e => e.Name).ToList()
            : domain.Types.OfType<Entity>()
                .Where(e => analysis.GetStructure(e)?.IsRoot == true)
                .Select(e => e.Name)
                .ToList();

        // Topology summary from EffectTopologyMetadata
        var topology = analysis.GetMetadata<EffectTopologyMetadata>(domain)?.Topology;
        var createInCount = topology?.CreateInRelations.Count ?? 0;
        var subscriptionCount = topology?.Subscriptions.Count ?? 0;

        // Action names from the published behavior bag
        var behavior = analysis.GetMetadata<BehaviorMetadata>(domain)?.Behavior;
        var actionSummary = behavior?.Entities
            .SelectMany(e => e.Actions.Select(a => new ActionFact(
                EntityName: e.Name,
                ActionName: a.Name,
                StageName: a.StageName,
                ResultTypeName: a.ResultTypeName)))
            .ToList();

        // Infrastructure boolean
        var hasStorage = analysis.GetMetadata<StorageMappingMetadata>(domain) is not null;

        // Aggregate ownership from OwnershipAggregateMetadata (OwnershipAggregatePass)
        // Aggregate ownership (OwnershipAggregateMetadata) — `aggregate` is read above for roots.
        var aggregates = new List<AggregateFact>();
        if (aggregate is not null) {
            var aggregateByName = aggregate.Entities.ToDictionary(e => e.Name, StringComparer.Ordinal);
            foreach (var root in aggregate.Entities.Where(e => e.IsRoot).OrderBy(e => e.Name)) {
                // Transitive members: entities whose parent chain leads to this root.
                var members = new List<string>();
                foreach (var candidate in aggregate.Entities.Where(e => !e.IsRoot)) {
                    // Visited guard: a parent chain that never settles (a cycle in the
                    // aggregate) must not spin here; such members are simply not
                    // reachable from this root.
                    var visited = new HashSet<string>(StringComparer.Ordinal) { candidate.Name };
                    var cursor = candidate;
                    while (cursor?.AggregateParentName is not null) {
                        if (string.Equals(cursor.AggregateParentName, root.Name, StringComparison.Ordinal)) {
                            members.Add(candidate.Name);
                            break;
                        }
                        if (!visited.Add(cursor.AggregateParentName))
                            break;
                        cursor = aggregateByName.GetValueOrDefault(cursor.AggregateParentName);
                    }
                }
                members.Sort(StringComparer.Ordinal);
                aggregates.Add(new AggregateFact(root.Name, members));
            }
        }

        // Stages (and entity-level subscriptions) with non-empty dispatch plans —
        // SubscriptionDispatchPlanMetadata published by RuntimeContractAnalyzer.
        var domainPlan = analysis.GetMetadata<DomainSubscriptionPlanMetadata>(domain);
        var planEntries = domainPlan?.Entries ?? [];
        SubscriptionPlanFact PlanFact(
            string entityName, string? stageName, string relName,
            IReadOnlyList<SubscriptionDispatchPlanEntry> entries) {
            var matching = planEntries.Where(entry =>
                    string.Equals(entry.ConsumerEntityName, entityName, StringComparison.Ordinal)
                    && string.Equals(entry.ConsumerStageName, stageName, StringComparison.Ordinal)
                    && string.Equals(entry.RelationshipName, relName, StringComparison.Ordinal))
                .ToList();
            var receiverKeys = matching
                .Select(entry => entry.ReceiverKeyPropertyName)
                .Where(key => !string.IsNullOrEmpty(key))
                .Select(key => key!)
                .Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal).ToList();
            var boundaryReasons = matching
                .Select(entry => entry.BoundaryReason)
                .Where(reason => !string.IsNullOrEmpty(reason))
                .Select(reason => reason!)
                .Distinct(StringComparer.Ordinal).OrderBy(reason => reason, StringComparer.Ordinal).ToList();
            return new SubscriptionPlanFact(
                entityName,
                stageName,
                relName,
                entries.SelectMany(e => e.StageNames).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList(),
                entries.Select(e => e.Quantifier.ToString()).Distinct().OrderBy(q => q, StringComparer.Ordinal).ToList(),
                ObservableKinds: matching.Select(entry => entry.ObservableKind.ToString()).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList() is { Count: > 0 } kinds ? kinds : null,
                ObservableNames: matching.Select(entry => entry.ObservableName).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList() is { Count: > 0 } names ? names : null,
                ProducerEntityNames: matching.Select(entry => entry.ProducerEntityName).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList() is { Count: > 0 } producers ? producers : null,
                ReceiverKeyPropertyNames: receiverKeys.Count > 0 ? receiverKeys : null,
                CarriedFields: matching.SelectMany(entry => entry.CarriedFields).Distinct().OrderBy(f => f, StringComparer.Ordinal).ToList() is { Count: > 0 } fields ? fields : null,
                CommitGroups: matching.Select(entry => entry.CommitGroup).Distinct().OrderBy(g => g, StringComparer.Ordinal).ToList() is { Count: > 0 } groups ? groups : null,
                FiresOnCreate: matching.Any(entry => entry.FiresOnCreate),
                IsBoundary: matching.Any(entry => entry.IsBoundary),
                BoundaryReasons: boundaryReasons.Count > 0 ? boundaryReasons : null,
                RequiresCycleBackstop: matching.Any(entry => entry.RequiresCycleBackstop),
                CycleTerminationProven: matching.All(entry => entry.CycleTerminationProven));
        }

        var subscriptionPlans = new List<SubscriptionPlanFact>();
        foreach (var entity in domain.Types.OfType<Entity>()) {
            var entityPlan = analysis.GetMetadata<SubscriptionDispatchPlanMetadata>(entity);
            if (entityPlan is not null) {
                foreach (var (relName, entries) in entityPlan.ByRelationshipName) {
                    subscriptionPlans.Add(PlanFact(entity.Name, null, relName, entries));
                }
            }
            foreach (var stage in entity.Stages) {
                var stagePlan = analysis.GetMetadata<SubscriptionDispatchPlanMetadata>(stage);
                if (stagePlan is not null) {
                    foreach (var (relName, entries) in stagePlan.ByRelationshipName) {
                        subscriptionPlans.Add(PlanFact(entity.Name, stage.Name, relName, entries));
                    }
                }
            }
        }

        // Commit groups: one producer aggregate root observable with ordered inline subscriber steps.
        var commitGroups = BuildCommitGroups(analysis, domain);
        var actionWrites = BuildActionWrites(analysis.GetMetadata<CommitGroupPlanMetadata>(domain));
        var sqlGuardRefusals = BuildSqlGuardRefusals(analysis, domain);

        var actionInvariants = new List<ActionInvariantFact>();
        var guardClosed = new List<GuardClosedFact>();
        foreach (var entity in domain.Types.OfType<Entity>().OrderBy(e => e.Name, StringComparer.Ordinal)) {
            var closed = analysis.GetStructure(entity)?.GuardClosedPropertyNames;
            if (closed is { Count: > 0 })
                guardClosed.Add(new GuardClosedFact(entity.Name, closed.Order(StringComparer.Ordinal).ToList()));

            var actions = entity.Actions.Concat(entity.Stages.SelectMany(s => s.Actions))
                .OrderBy(a => a.Name, StringComparer.Ordinal);
            foreach (var action in actions) {
                var meta = analysis.GetMetadata<ActionInvariantMetadata>(action);
                if (meta is null) continue;
                foreach (var ctx in meta.StageContexts.OrderBy(c => c.StageName, StringComparer.Ordinal))
                    actionInvariants.Add(ToInvariantFact(entity, action, ctx));
            }
        }

        var data = new AnalysisData(
            summary.ErrorCount, summary.WarningCount, summary.InfoCount, hintCount,
            summary.ErrorCount > 0, summary.Messages,
            EntityCount: entityCount,
            RelationshipCount: relationshipCount,
            RootEntityNames: rootEntityNames.Count > 0 ? rootEntityNames : null,
            CreateInCount: createInCount,
            SubscriptionCount: subscriptionCount,
            ActionSummary: actionSummary?.Count > 0 ? actionSummary : null,
            HasStorageMapping: hasStorage,
            AggregateRootCount: aggregates.Count,
            Aggregates: aggregates.Count > 0 ? aggregates : null,
            SubscriptionPlans: subscriptionPlans.Count > 0 ? subscriptionPlans : null,
            CommitGroups: commitGroups.Count > 0 ? commitGroups : null,
            DiagnosticFacts: summary.Findings?.Select(f => new DiagnosticFact(
                f.Severity, f.Code, f.ElementPath, f.Message)).ToList() is { Count: > 0 } facts ? facts : null,
            ActionInvariants: actionInvariants.Count > 0 ? actionInvariants : null,
            GuardClosedProperties: guardClosed.Count > 0 ? guardClosed : null,
            ActionWrites: actionWrites.Count > 0 ? actionWrites : null,
            SqlGuardRefusals: sqlGuardRefusals.Count > 0 ? sqlGuardRefusals : null
        );

        var message = summary.ErrorCount > 0
            ? $"{summary.ErrorCount} error(s), {summary.WarningCount} warning(s). See diagnostics for details."
            : $"{summary.InfoCount} info(s), {summary.WarningCount} warning(s). {hintCount} hint(s). No errors.";

        return new DomainToolResponse(
            Success: true,
            Message: message,
            SessionId: sessionId,
            Revision: revision,
            Data: data,
            Diagnostics: summary.Messages.Count > 0 ? summary.Messages : null,
            Affordances: ["get_domain_overview"]
        );
    }

    internal static List<SqlGuardRefusalFact> BuildSqlGuardRefusals(AnalysisResult? analysis, Domain domain) {
        if (analysis is null)
            return [];
        var plan = analysis.GetSqlGuardPlan(domain);
        if (plan is null)
            return [];
        var result = new List<SqlGuardRefusalFact>();
        foreach (var guard in plan.Guards) {
            if (guard.Refusal is not { } refusal)
                continue;
            result.Add(new SqlGuardRefusalFact(
                guard.SiteKind.ToString(),
                guard.Entity.Name,
                guard.ActionName,
                guard.StageName,
                guard.PolicyName ?? guard.GuardName,
                null,
                guard.ElementPath,
                refusal.Kind.ToString(),
                refusal.Message));
        }
        foreach (var fact in plan.Facts) {
            if (fact.Refusal is not { } refusal)
                continue;
            result.Add(new SqlGuardRefusalFact(
                Poly.Extensions.Storage.SqlGuardSiteKind.AggregateFact.ToString(),
                fact.Entity.Name,
                fact.Action.Name,
                fact.StageName,
                null,
                fact.Fact.ParameterName,
                fact.ElementPath,
                refusal.Kind.ToString(),
                refusal.Message));
        }
        return result;
    }

    internal static List<CommitGroupFact> BuildCommitGroups(AnalysisResult analysis, Domain domain) {
        var plan = analysis.GetMetadata<CommitGroupPlanMetadata>(domain);
        var subscriptionPlan = analysis.GetMetadata<DomainSubscriptionPlanMetadata>(domain);
        var entriesById = (subscriptionPlan?.Entries ?? [])
            .GroupBy(entry => entry.SubscriptionId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        if (plan is not null) {
            return plan.CommitGroups.Select(group => {
                var entries = group.SubscriptionIds
                    .Select(id => entriesById.GetValueOrDefault(id))
                    .Where(entry => entry is not null)
                    .Select(entry => entry!)
                    .ToList();
                var firstEntry = entries.FirstOrDefault();
                return new CommitGroupFact(
                    CommitGroup: group.CommitGroup,
                    ProducerDomainName: group.ProducerDomainName,
                    ProducerEntityName: group.ProducerEntityName,
                    ProducerContractName: firstEntry?.ProducerContractName,
                    ObservableKind: group.ObservableKind.ToString(),
                    ObservableName: group.ObservableName,
                    IsBoundary: group.IsBoundary,
                    BoundaryReason: group.BoundaryReason,
                    RequiresCycleBackstop: group.RequiresCycleBackstop,
                    CycleTerminationProven: group.CycleTerminationProven,
                    SubscriberSteps: entries.Select(entry => ToStepFact(entry)).ToList(),
                    ProducerAggregateRoot: group.ProducerAggregateRoot,
                    MemberObservables: group.MemberObservables.Select(observable => new CommitGroupObservableFact(
                        observable.ProducerEntityName,
                        observable.ProducerAggregateRoot,
                        observable.ObservableKind.ToString(),
                        observable.ObservableName,
                        observable.SubscriptionIds)).ToList(),
                    CrossesAggregateBoundary: group.CrossesAggregateBoundary,
                    CrossAggregateWrites: group.CrossAggregateWrites.Count == 0
                        ? null
                        : group.CrossAggregateWrites.Select(write => new CommitGroupWriteFact(
                            write.SubscriptionId,
                            write.ConsumerDomainName,
                            write.ConsumerEntityName,
                            write.ConsumerStageName,
                            write.ConsumerAggregateRoot,
                            write.TargetDomainName,
                            write.TargetEntityName,
                            write.TargetAggregateRoot,
                            write.EffectKind)).ToList());
            }).ToList();
        }
        return (subscriptionPlan?.Entries ?? [])
            .GroupBy(entry => entry.CommitGroup, StringComparer.Ordinal)
            .Select(group => {
                var first = group.First();
                return new CommitGroupFact(
                    CommitGroup: group.Key,
                    ProducerDomainName: first.ProducerDomainName,
                    ProducerEntityName: first.ProducerEntityName,
                    ProducerContractName: first.ProducerContractName,
                    ObservableKind: first.ObservableKind.ToString(),
                    ObservableName: first.ObservableName,
                    IsBoundary: group.Any(entry => entry.IsBoundary),
                    BoundaryReason: group.Select(entry => entry.BoundaryReason).FirstOrDefault(reason => !string.IsNullOrEmpty(reason)),
                    RequiresCycleBackstop: group.Any(entry => entry.RequiresCycleBackstop),
                    CycleTerminationProven: group.All(entry => entry.CycleTerminationProven),
                    SubscriberSteps: group.Select(entry => ToStepFact(entry)).ToList());
            })
            .ToList();
    }

    private static CommitGroupStepFact ToStepFact(SubscriptionPlanEntry entry) =>
        new(
            entry.SubscriptionId,
            entry.ConsumerDomainName,
            entry.ConsumerEntityName,
            entry.ConsumerStageName,
            entry.RelationshipName,
            entry.ObservableKind.ToString(),
            entry.ObservableName,
            entry.PeerBinding,
            entry.CarriedFields,
            entry.FiresOnCreate,
            entry.CommitGroup,
            entry.IsBoundary,
            entry.BoundaryReason,
            entry.RequiresCycleBackstop,
            entry.CycleTerminationProven);

    internal static List<ActionWriteFact> BuildActionWrites(CommitGroupPlanMetadata? plan) =>
        plan is null
            ? []
            : plan.ActionWrites.Select(write => new ActionWriteFact(
                write.EntityName,
                write.ActionName,
                write.StageName,
                write.AggregateRoot,
                write.CrossesAggregateBoundary,
                write.Writes.Select(target => new AggregateWriteTargetFact(
                    target.DomainName,
                    target.EntityName,
                    target.AggregateRoot,
                    target.EffectKind,
                    target.CrossesAggregateBoundary)).ToList())).ToList();

    // Read-only projection of ActionInvariantMetadata. Ordering is fixed: properties by name (ordinal),
    // constraints in the analysis' own order, postconditions in effect order, preconditions in policy order.
    private static ActionInvariantFact ToInvariantFact(Entity entity, Poly.DomainModeling.Ontology.Action action, ActionStageInvariant ctx) {
        var properties = ctx.MergedConstraints.Keys
            .Concat(ctx.NarrowedRanges.Keys)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .Select(name => {
                ctx.NarrowedRanges.TryGetValue(name, out var range);
                ctx.MergedConstraints.TryGetValue(name, out var merged);
                return new PropertyInvariantFact(
                    name, range?.Min, range?.Max,
                    (merged ?? []).Select(DescribeConstraint).ToList());
            })
            .Where(p => p.Min is not null || p.Max is not null || p.Constraints.Count > 0)
            .ToList();
        var postconditions = ctx.Postconditions.Select(p => new PostconditionFact(
            p.TargetProperty, p.DeclaringAction.Name, p.ValueRange?.Min, p.ValueRange?.Max,
            p.Constraints.Select(DescribeConstraint).ToList())).ToList();
        return new ActionInvariantFact(
            entity.Name, action.Name, ctx.StageName,
            ctx.Preconditions.Select(p => p.Name).ToList(), properties, postconditions);
    }

    private static string DescribeConstraint(Constraint c) =>
        ConstraintKinds.Of(c)?.Describe(c) ?? c.GetType().Name;

    /// <summary>
    /// Returns a human-readable Markdown report of the domain. A projection over the same
    /// facts the machine exports read, so the two cannot drift.
    /// </summary>
    public DomainToolResponse GetDomainReport(
        [Description("Session ID")] string sessionId) {
        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);
        logger.LogDebug("get_domain_report {SessionId}", sessionId);

        if (state.LatestAnalysis is null)
            return new DomainToolResponse(
                Success: false,
                Message: "No analysis available.",
                SessionId: sessionId,
                Affordances: ["apply_dsl", "validate_dsl", "get_domain_overview"]);

        if (state.LatestAnalysis.HasErrors)
            return new DomainToolResponse(
                Success: false,
                Message: "Domain has analysis errors; no report was generated.",
                SessionId: sessionId,
                Diagnostics: state.LatestAnalysis.Diagnostics
                    .Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.Message)
                    .ToList(),
                Affordances: ["get_domain_analysis", "validate_dsl"]);

        var markdown = McpDocumentExport.Produce(state, sessionId, DocumentExportArtifact.MarkdownType, out var failure);
        if (failure is not null)
            return failure;
        var entityCount = state.Domain.Types.OfType<Entity>().Count();
        return new DomainToolResponse(
            Success: true,
            Message: $"Domain report generated for '{state.Domain.Name}': {entityCount} entities.",
            SessionId: sessionId,
            Revision: state.Revision,
            Data: new DomainReportData(markdown!, entityCount),
            Affordances: ["get_domain_overview", "get_entity_detail", "export_dsl"]);
    }

    private static DomainToolResponse Failure_NotFound(string sessionId) =>
        new(Success: false, Message: $"Session '{sessionId}' not found.",
            Affordances: ["create_domain_session", "list_sessions"]);
}

/// <summary>
/// Tools for evaluating policy guards on domain entities:
/// <c>evaluate_policy</c> runs against an instance from <c>create_instance</c>.
/// </summary>
internal sealed class PolicyTool(ISessionStore store, ILogger<PolicyTool> logger) {
    /// <summary>
    /// Evaluates a named policy on a store instance from <c>create_instance</c>.
    /// </summary>
    public DomainToolResponse EvaluatePolicy(
        [Description("Session ID")] string sessionId,
        [Description("Name of the entity that has the policy")] string entityName,
        [Description("Name of the policy to evaluate")] string policyName,
        [Description("Instance ID from create_instance. Required.")] string instanceId,
        [Description("Optional host-supplied principal for this evaluation.")] Principal? principal = null) {
        if (!store.TryGet(sessionId, out var state))
            return new DomainToolResponse(
                Success: false,
                Message: $"Session '{sessionId}' not found.",
                Affordances: ["create_domain_session", "list_sessions"]);
        logger.LogDebug("evaluate_policy {SessionId} {Entity}.{Policy}", sessionId, entityName, policyName);

        var entity = state.Domain.Types.OfType<Entity>()
            .FirstOrDefault(e => string.Equals(e.Name, entityName, StringComparison.Ordinal));
        if (entity is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Entity '{entityName}' not found.",
                SessionId: sessionId,
                Affordances: ["get_domain_overview", "add"]);

        var policy = entity.Policies
            .FirstOrDefault(p => string.Equals(p.Name, policyName, StringComparison.Ordinal));
        if (policy is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Policy '{policyName}' not found on entity '{entityName}'.",
                SessionId: sessionId,
                Affordances: ["get_entity_detail"]);

        if (string.IsNullOrWhiteSpace(instanceId))
            return new DomainToolResponse(
                Success: false,
                Message: "instanceId is required. Create the subject with create_instance, then pass that id.",
                SessionId: sessionId,
                Affordances: ["create_instance", "list_instances"]);

        if (state.ExecutorIfCreated is not { } executor
            || !executor.TryGet(instanceId, out var existingInstance) || existingInstance is null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Instance '{instanceId}' not found in session. Create it first via create_instance.",
                SessionId: sessionId,
                Affordances: ["create_instance", "list_instances"]);

        if (!string.Equals(existingInstance.EntityName, entityName, StringComparison.Ordinal))
            return new DomainToolResponse(
                Success: false,
                Message: $"Instance '{instanceId}' is for entity '{existingInstance.EntityName}', not '{entityName}'.",
                SessionId: sessionId,
                Affordances: ["get_entity_detail", "list_instances"]);

        (bool Result, DomainToolResponse? Failure) evaluation =
            executor.TryEvaluatePolicy(existingInstance, policy.Name, principal) switch {
                PolicyEvaluated evaluated => (evaluated.Value, null),
                PolicyRefused refused => (false, new DomainToolResponse(
                    Success: false,
                    Message: $"Evaluation failed: {refused.Message}",
                    SessionId: sessionId,
                    Affordances: ["get_entity_detail"])),
                null => throw new InvalidOperationException("Policy evaluation returned no result."),
            };
        if (evaluation.Failure is not null)
            return evaluation.Failure;
        var result = evaluation.Result;

        var data = new { policyName, entityName, instanceId, result };

        return new DomainToolResponse(
            Success: true,
            Message: result ? "Policy passed (true)." : "Policy failed (false).",
            SessionId: sessionId,
            Revision: state.Revision,
            Data: data,
            Affordances: ["get_entity_detail"]);
    }

}

/// <summary>
/// Tools for batch DSL operations: validate_dsl (dry run), apply_dsl (parse + evolve),
/// and export_dsl (print). These provide bulk authoring alongside the unified add/remove
/// incremental tools.
/// </summary>
internal sealed class DslTool(ISessionStore store, ILogger<DslTool> logger) {
    /// <summary>
    /// Validates a .poly document without touching the session: parse, evolve a fresh
    /// domain, and analyze it. This is the iteration half of the authoring loop — an
    /// agent can fix a rejected document without losing the applied domain or instances.
    /// </summary>
    public DomainToolResponse ValidateDsl(
        [Description("Session ID returned by create_domain_session")] string sessionId,
        [Description("Phase 1a/1b .poly DSL text to validate; the session domain is not changed")] string polyText) {
        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);
        logger.LogDebug("validate_dsl {SessionId}", sessionId);

        if (string.IsNullOrWhiteSpace(polyText))
            return DslFailure(sessionId, "DSL text is empty. Provide a .poly document with at least a domain header.");

        var compile = CompileDsl(store, polyText);
        if (!compile.Succeeded)
            return Rejected(sessionId, compile, state.Revision);

        var data = BuildValidationData(compile);
        return new DomainToolResponse(
            Success: data.Valid,
            Message: data.Valid
                ? $"Document is valid: {data.EntityCount} entities, {data.RelationshipCount} relationships, {data.WarningCount} warning(s)."
                : $"Document is invalid: {data.ErrorCount} error(s), {data.WarningCount} warning(s). Fix the findings and validate again.",
            SessionId: sessionId,
            Revision: state.Revision,
            Data: data,
            Diagnostics: data.Findings.Count > 0
                ? data.Findings.Select(FormatFinding).ToList()
                : null,
            Affordances: data.Valid
                ? ["apply_dsl", "export_dsl"]
                : ["get_dsl_guide", "validate_dsl"]);
    }

    /// <summary>
    /// Applies a Phase 1a/1b .poly DSL text to the session, replacing the current domain.
    /// Parses the text, evolves a fresh domain, and — if analysis succeeds — replaces the
    /// session domain with the result. On failure nothing changes and the response carries
    /// the same structured findings as <c>validate_dsl</c>.
    /// </summary>
    public DomainToolResponse ApplyDsl(
        [Description("Session ID returned by create_domain_session")] string sessionId,
        [Description("Phase 1a/1b .poly DSL text to parse and apply")] string polyText) =>
        ApplyDslAtRevision(sessionId, polyText, expectedRevision: null);

    /// <summary>
    /// <see cref="ApplyDsl"/> that also writes nothing when the session has moved past
    /// <paramref name="expectedRevision"/>, so a read-modify-write caller cannot lose an update.
    /// </summary>
    public DomainToolResponse ApplyDslAtRevision(string sessionId, string polyText, long? expectedRevision) {
        // ── 0. Fail fast on missing session or empty text ─────
        if (!store.TryGet(sessionId, out var parseState))
            return Failure_NotFound(sessionId);
        logger.LogDebug("apply_dsl {SessionId}", sessionId);

        if (string.IsNullOrWhiteSpace(polyText))
            return DslFailure(sessionId, "DSL text is empty. Provide a .poly document with at least a domain header.");

        // ── 1. Parse and analyze a fresh domain (no session mutation yet) ──
        var compile = CompileDsl(store, polyText);
        if (!compile.Succeeded)
            return Rejected(sessionId, compile, parseState.Revision);

        var domainName = compile.DomainName;

        // ── 2. Atomically replace the session domain ─────────────
        var applied = compile.Core;
        var replaced = store.Replace(
            sessionId, applied.Domain!, applied.Analysis!, applied.Session!, polyText, expectedRevision,
            applied.Diagnostics, compile.Gate);
        if (!replaced) {
            if (expectedRevision is not null && store.TryGet(sessionId, out _))
                return new DomainToolResponse(
                    Success: false,
                    Message: $"Session '{sessionId}' changed since revision {expectedRevision}; nothing was written.",
                    SessionId: sessionId);
            return new DomainToolResponse(
                Success: false,
                Message: $"Session '{sessionId}' not found.",
                Affordances: ["create_domain_session", "list_sessions"]);
        }

        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);

        var entityCount = applied.Domain!.Types.OfType<Entity>().Count();
        var relCount = applied.Analysis!.GetAllRelationships(applied.Domain).Count;
        var message = $"Domain '{domainName}' applied: {entityCount} entities, {relCount} relationships.";

        // Build a compact snapshot for the response
        var snapshot = BuildSnapshot(applied.Domain, applied.Analysis, state.Revision);

        return new DomainToolResponse(
            Success: true,
            Message: message,
            SessionId: sessionId,
            Revision: state.Revision,
            Data: snapshot,
            Affordances: entityCount > 0
                ? ["get_entity_detail", "get_domain_overview", "get_domain_analysis", "create_instance", "evaluate_policy", "invoke_action", "export_dsl", "apply_dsl"]
                : ["get_domain_overview", "add"]);
    }

    /// <summary>
    /// Exports the current session domain as .poly DSL text.
    /// </summary>
    public DomainToolResponse ExportDsl(
        [Description("Session ID")] string sessionId) {
        if (!store.TryGet(sessionId, out var state))
            return Failure_NotFound(sessionId);

        // The shipped DSL has no ManyToMany syntax (the incremental add tool can
        // author one in-session). Degrading the cardinality to `many` would silently
        // change the domain on round-trip — fail closed and name the relationship.
        var manyToMany = state.Domain.Types
            .OfType<Entity>()
            .SelectMany(e => e.Navigations)
            .FirstOrDefault(n => n.Cardinality == RelationshipCardinality.ManyToMany);
        if (manyToMany is not null)
            return new DomainToolResponse(
                Success: false,
                Message: $"Cannot export: relationship '{manyToMany.Name}' is ManyToMany, " +
                    "which the shipped DSL cannot express. Round-tripping would silently " +
                    "degrade it to one-to-many.",
                SessionId: sessionId,
                Revision: state.Revision,
                Affordances: ["get_relationships", "get_domain_overview"]);

        // Not Options.ImplicitIds: apply_dsl replaces Modeling with a session seeded from the previous extensions.
        var printer = new DomainDslPrinter(state.Modeling, store.ImplicitIds);
        var polyText = printer.Print(state.Domain);

        return new DomainToolResponse(
            Success: true,
            Message: "Domain exported as .poly DSL text.",
            SessionId: sessionId,
            Revision: state.Revision,
            Data: new { poly = polyText },
            Affordances: ["get_domain_overview", "get_entity_detail", "apply_dsl"]);
    }

    /// <summary>
    /// Returns the product-true Phase 1a/1b DSL syntax guide for agents.
    /// Call this before the first large `apply_dsl` to avoid inventing lab constructs.
    /// No session required.
    /// </summary>
    public DomainToolResponse GetDslGuide(
        [Description("Omit for the short guide. A heading number or title returns that section. \"all\" returns the full guide.")] string? section = null) {
        var assembly = typeof(DslTool).Assembly;
        var stream = assembly.GetManifestResourceStream("Poly.Mcp.Docs.poly-dsl-guide.md");
        if (stream is null)
            return new DomainToolResponse(
                Success: false,
                Message: "Could not load DSL guide: Embedded resource 'poly-dsl-guide.md' not found.",
                Affordances: ["apply_dsl"]);

        string guideText;
        try {
            using var reader = new StreamReader(stream);
            guideText = reader.ReadToEnd();
        }
        catch (Exception ex) {
            // Reading the embedded guide is I/O: report the host's failure, don't unwind.
            return new DomainToolResponse(Success: false, Message: $"Could not load DSL guide: {ex.Message}", Affordances: ["apply_dsl"]);
        }

        var selected = SelectGuide(guideText, section);
        if (selected is null) {
            return new DomainToolResponse(
                Success: false,
                Message: "Unknown guide section '" + section + "'. " + GuideIndex(SplitGuide(guideText)),
                Affordances: ["get_dsl_guide"]);
        }
        guideText = selected;

        return new DomainToolResponse(
            Success: true,
            Message: "DSL syntax guide retrieved.",
            Data: new { guide = guideText },
            Affordances: ["apply_dsl", "add", "create_instance", "evaluate_policy", "invoke_action"]
        );
    }

    private readonly record struct GuideSection(string Number, string Title, string Text);

    private static string? SelectGuide(string guide, string? section) {
        if (string.IsNullOrWhiteSpace(section))
            return ShortGuide(guide);
        if (section.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
            return guide;

        // A number names a heading number only. A title tries an exact match before a
        // substring, so a short word does not land on a longer heading that contains it.
        var want = section.Trim();
        var sections = SplitGuide(guide);
        if (IsAllDigits(want))
            return sections.FirstOrDefault(s => s.Number == want).Text;
        var exact = sections.FirstOrDefault(s => s.Title.Equals(want, StringComparison.OrdinalIgnoreCase));
        if (exact.Text is not null)
            return exact.Text;
        return sections.FirstOrDefault(s => s.Title.Contains(want, StringComparison.OrdinalIgnoreCase)).Text
            ?? SelectSubsections(sections, want);
    }

    /// <summary>Every <c>###</c> subsection whose title contains <paramref name="want"/>, in guide order; null when none does.</summary>
    private static string? SelectSubsections(List<GuideSection> sections, string want) {
        var matches = sections
            .SelectMany(section => section.Text.Split("\n### ").Skip(1))
            .Where(part => part.Split('\n')[0].Contains(want, StringComparison.OrdinalIgnoreCase))
            .Select(part => "### " + part.TrimEnd())
            .ToList();
        return matches.Count == 0 ? null : string.Join("\n\n", matches);
    }

    private static string ShortGuide(string guide) {
        var sections = SplitGuide(guide);
        var principles = sections.FirstOrDefault(s => s.Number == "0");
        var denied = sections.FirstOrDefault(s => s.Number == "10");
        if (string.IsNullOrEmpty(principles.Text) || string.IsNullOrEmpty(denied.Text))
            throw new InvalidOperationException("DSL guide is missing section 0 or section 10.");

        const string marker = "**Golden workflow:**";
        var goldenAt = guide.IndexOf(marker, StringComparison.Ordinal);
        if (goldenAt < 0)
            throw new InvalidOperationException("DSL guide is missing the golden workflow.");
        var goldenEnd = guide.IndexOf("\n\n", goldenAt, StringComparison.Ordinal);
        var golden = goldenEnd < 0 ? guide[goldenAt..] : guide[goldenAt..goldenEnd];

        var sb = new StringBuilder();
        sb.AppendLine("# Poly DSL — short guide");
        sb.AppendLine();
        sb.AppendLine("Pass `section` as a number below, or `all`, to `get_dsl_guide` for the rest. Shapes for `add` and `remove` are section 12.");
        sb.AppendLine();
        sb.AppendLine(principles.Text);
        sb.AppendLine();
        sb.AppendLine(denied.Text);
        sb.AppendLine();
        sb.AppendLine(golden.TrimEnd());
        sb.AppendLine();
        sb.Append(GuideIndex(sections));
        return sb.ToString();
    }

    private static string GuideIndex(List<GuideSection> sections) {
        var sb = new StringBuilder();
        sb.AppendLine("## Sections");
        foreach (var part in sections)
            sb.Append("- ").Append(part.Number).Append(". ").AppendLine(part.Title);
        return sb.ToString().TrimEnd();
    }

    private static List<GuideSection> SplitGuide(string guide) {
        var marks = new List<int>();
        if (guide.StartsWith("## ", StringComparison.Ordinal))
            marks.Add(0);
        var search = 0;
        while (true) {
            var idx = guide.IndexOf("\n## ", search, StringComparison.Ordinal);
            if (idx < 0)
                break;
            marks.Add(idx + 1);
            search = idx + 4;
        }

        var sections = new List<GuideSection>(marks.Count);
        for (var i = 0; i < marks.Count; i++) {
            var from = marks[i];
            var to = i + 1 < marks.Count ? marks[i + 1] : guide.Length;
            var text = guide[from..to].TrimEnd();
            var newline = text.IndexOf('\n');
            var heading = newline < 0 ? text : text[..newline];
            var number = "";
            var title = heading;
            if (heading.StartsWith("## ", StringComparison.Ordinal)) {
                var rest = heading[3..];
                var dot = rest.IndexOf('.');
                if (dot > 0 && IsAllDigits(rest.AsSpan(0, dot))) {
                    number = rest[..dot];
                    title = rest[(dot + 1)..].Trim();
                }
            }
            sections.Add(new GuideSection(number, title, text));
        }

        return sections;
    }

    private static bool IsAllDigits(ReadOnlySpan<char> text) {
        if (text.Length == 0)
            return false;
        foreach (var c in text) {
            if (!char.IsAsciiDigit(c))
                return false;
        }
        return true;
    }

    // ── Private helpers ─────────────────────────────────────────

    /// <summary>
    /// The parse-and-analyze half shared by <c>validate_dsl</c> and <c>apply_dsl</c>, run by the
    /// shared <see cref="PolyCompiler"/> core. <see cref="Error"/> is set when the document never
    /// reached analysis (parse, unknown or duplicate <c>uses</c>, evolution threw); otherwise
    /// <see cref="Core"/> carries the analysis gate's result and every diagnostic.
    /// </summary>
    private sealed record DslCompileResult(
        Poly.Compilation.CompileResult Core, string DomainName, string? Error,
        Poly.Compilation.CompileResult? Gate = null) {
        public bool Succeeded => Core.Succeeded;

        /// <summary>Up to three error messages, in report order.</summary>
        public string FailureSummary => string.Join("; ",
            Core.Diagnostics.Where(d => d.IsError).Select(d => d.Message).Take(3));
    }

    private static DslCompileResult CompileDsl(ISessionStore store, string polyText) {
        var modelCatalog = store.ModelCatalog;
        var gateCatalog = store.GateCatalog ?? modelCatalog;
        // Run the production fail-closed produce gate first so a shape build/check refuses is
        // refused here too. The workspace keeps the model catalog, so simulation and single-artifact
        // export never emit host files; the model analysis is a fresh domain/session that
        // has not bound a lowered module to the cache yet.
        var gateCompiler = HostCompilation.CreateCompiler(
            gateCatalog, store.ImplicitIds, defaultDomainName: "Imported", purpose: "gate");
        var gated = gateCompiler.Compile(polyText, "<workspace>");
        if (!gated.Succeeded)
            return new DslCompileResult(gated, gated.DomainName ?? "",
                gated.Analysis is null ? RejectedBeforeAnalysis(gated) : null, Gate: gated);
        var modelCompiler = HostCompilation.CreateCompiler(
            modelCatalog, store.ImplicitIds, defaultDomainName: "Imported", purpose: "model");
        var core = modelCompiler.Analyze(polyText, "<workspace>");
        if (core.Analysis is null)
            return new DslCompileResult(core, core.DomainName ?? "", RejectedBeforeAnalysis(core), Gate: gated);
        return new DslCompileResult(core, core.DomainName ?? "Imported", null, Gate: gated);
    }

    private static string RejectedBeforeAnalysis(Poly.Compilation.CompileResult core) {
        var errors = core.Diagnostics.Where(d => d.IsError).ToList();
        if (errors.Count == 0)
            return "Analysis rejected the domain.";
        return string.Join("; ", errors.Select(d => {
            var where = d.Placed ? $" (line {d.Line}, col {d.Column})" : "";
            return d.Code is DiagnosticCodes.Parse or DiagnosticCodes.DuplicateExtension
                ? $"Parse error: {d.Message}{where}"
                : d.Message;
        }));
    }

    /// <summary>A compile diagnostic as the finding every authoring tool reports, with its position when it has one.</summary>
    internal static DslFinding FindingOf(Poly.Compilation.CompileDiagnostic d) => new(
        CapitalSeverity(d.Severity), d.Code, d.Path, d.Message,
        d.Placed ? d.Line : null, d.Placed ? d.Column : null);

    private static string CapitalSeverity(string severity) => severity switch {
        Severities.Error => "Error",
        Severities.Warning => "Warning",
        Severities.Information => "Information",
        _ => "Hint",
    };

    /// <summary>
    /// A rejected document. The summary is the flattened text; findings keep the core's code,
    /// path, and span. Do not collapse those into the summary.
    /// </summary>
    private static DomainToolResponse Rejected(string sessionId, DslCompileResult compile, long revision) {
        var data = BuildValidationData(compile);
        var summary = compile.Error
            ?? (compile.FailureSummary.Length > 0 ? compile.FailureSummary : "Analysis rejected the domain.");
        return new DomainToolResponse(
            Success: false,
            Message: summary,
            SessionId: sessionId,
            Revision: revision,
            Data: data,
            Diagnostics: data.Findings.Select(FormatFinding).ToList(),
            Affordances: ["get_dsl_guide", "validate_dsl"]);
    }

    /// <summary>
    /// Projects the core's diagnostics into the response payload, in severity order, with the
    /// source line and column when the finding was placed. Every severity is included.
    /// </summary>
    private static DslValidationData BuildValidationData(DslCompileResult compile) {
        var core = compile.Core;
        var errors = core.Diagnostics.Where(d => d.IsError).ToList();
        var warnings = core.Diagnostics.Where(d => d.IsWarning).ToList();
        var information = core.Diagnostics.Where(d => d.Severity == Severities.Information).ToList();
        var hints = core.Diagnostics.Where(d => d.Severity == Severities.Hint).ToList();
        var findings = errors.Concat(warnings).Concat(information).Concat(hints).Select(FindingOf).ToList();

        // Fail closed: a rejected document must never read as "invalid with 0 errors".
        var rejectedWithoutError = !core.Succeeded && errors.Count == 0;
        if (rejectedWithoutError)
            findings.Insert(0, new DslFinding(
                "Error", null, "", "The proposal was rejected, but no analysis or mutation error was reported."));

        var entityCount = core.Succeeded ? core.Domain!.Types.OfType<Entity>().Count() : 0;
        var relationshipCount = core.Succeeded
            ? core.Analysis!.GetAllRelationships(core.Domain!).Count
            : 0;

        return new DslValidationData(
            DomainName: compile.DomainName,
            Valid: core.Succeeded,
            EntityCount: entityCount,
            RelationshipCount: relationshipCount,
            ErrorCount: errors.Count + (rejectedWithoutError ? 1 : 0),
            WarningCount: warnings.Count,
            HintCount: hints.Count,
            Findings: findings);
    }

    private static string FormatFinding(DslFinding finding) {
        var anchor = string.IsNullOrEmpty(finding.ElementPath) ? "" : $" {finding.ElementPath}:";
        return finding.Code is null
            ? $"[{finding.Severity}] {finding.Message}"
            : $"[{finding.Severity}] {finding.Code}{anchor} {finding.Message}";
    }

    private static DomainToolResponse DslFailure(string sessionId, string message) {
        var finding = new DslFinding("Error", null, "", message);
        return new DomainToolResponse(
            Success: false,
            Message: message,
            SessionId: sessionId,
            Data: new DslValidationData("", false, 0, 0, 1, 0, 0, [finding]),
            Diagnostics: [message],
            Affordances: ["get_dsl_guide", "validate_dsl"]);
    }

    private static object BuildSnapshot(Domain domain, AnalysisResult? analysis, long revision) {
        var entities = domain.Types.OfType<Entity>().Select(e => new {
            name = e.Name,
            propertyCount = e.Properties.Count,
            stageCount = e.Stages.Count,
            actionCount = e.Actions.Count + e.Stages.Sum(s => s.Actions.Count),
            policyCount = e.Policies.Count
        }).ToList();

        var allRelationships = analysis?.GetAllRelationships(domain)
            ?? domain.Types.OfType<Entity>().SelectMany(e => e.Navigations);

        return new {
            domainName = domain.Name,
            revision,
            entityCount = entities.Count,
            relationshipCount = allRelationships.Count(),
            primitiveCount = domain.Types.OfType<PrimitiveType>().Count(),
            hasErrors = analysis?.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) ?? false,
            entities,
            relationships = allRelationships.Select(r => new {
                name = r.Name,
                source = r.Source.TypeName,
                target = r.Target.TypeName,
                cardinality = r.Cardinality.ToString()
            }).ToList()
        };
    }

    private static DomainToolResponse Failure_NotFound(string sessionId) =>
        new(Success: false, Message: $"Session '{sessionId}' not found.",
            Affordances: ["create_domain_session", "list_sessions"]);
}