using Poly.AbstractSyntax.Analysis;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Aggregate-aware commit-group plan published on <see cref="Ontology.Domain"/> by
/// <see cref="CommitGroupPlanPass"/>. Groups subscription commit groups by producer
/// aggregate root and observable, and records the write facts that stay inside or cross
/// the acting/producer aggregate boundary. Facts only: no diagnostics.
/// </summary>
public sealed record CommitGroupPlanMetadata(
    IReadOnlyList<CommitGroupPlanEntry> CommitGroups,
    IReadOnlyList<ActionWriteFact> ActionWrites
) : IAnalysisMetadata {
    /// <summary>The commit group with the exact key, or null.</summary>
    public CommitGroupPlanEntry? FindCommitGroup(string commitGroup) =>
        CommitGroups.FirstOrDefault(group =>
            string.Equals(group.CommitGroup, commitGroup, StringComparison.Ordinal));

    /// <summary>The write fact for one action definition in its stage context, or null.</summary>
    public ActionWriteFact? FindActionWrite(string entityName, string actionName, string? stageName) =>
        ActionWrites.FirstOrDefault(write =>
            string.Equals(write.EntityName, entityName, StringComparison.Ordinal)
            && string.Equals(write.ActionName, actionName, StringComparison.Ordinal)
            && string.Equals(write.StageName, stageName, StringComparison.Ordinal));
}

/// <summary>One commit group rooted at a producer aggregate root and observable.</summary>
public sealed record CommitGroupPlanEntry(
    string CommitGroup,
    string ProducerDomainName,
    string ProducerEntityName,
    string ProducerAggregateRoot,
    SubscriptionObservableKind ObservableKind,
    string ObservableName,
    bool IsBoundary,
    string? BoundaryReason,
    bool RequiresCycleBackstop,
    bool CycleTerminationProven,
    bool CrossesAggregateBoundary,
    IReadOnlyList<CommitGroupMemberObservable> MemberObservables,
    IReadOnlyList<string> SubscriptionIds,
    IReadOnlyList<CommitGroupWriteFact> CrossAggregateWrites);

/// <summary>
/// One producer observable covered by a commit group. Several child entities under the
/// same aggregate root may contribute entries to the same root-and-observable group;
/// each keeps its producer entity identity here.
/// </summary>
public sealed record CommitGroupMemberObservable(
    string ProducerEntityName,
    string ProducerAggregateRoot,
    SubscriptionObservableKind ObservableKind,
    string ObservableName,
    IReadOnlyList<string> SubscriptionIds);

/// <summary>
/// One inline subscription write fact whose target lies outside the producer aggregate
/// boundary (same domain different root, or a different domain/aggregate).
/// </summary>
public sealed record CommitGroupWriteFact(
    string SubscriptionId,
    string ConsumerDomainName,
    string ConsumerEntityName,
    string? ConsumerStageName,
    string ConsumerAggregateRoot,
    string TargetDomainName,
    string TargetEntityName,
    string TargetAggregateRoot,
    string EffectKind);

/// <summary>Write facts for one action definition, with its aggregate-boundary verdict.</summary>
public sealed record ActionWriteFact(
    string EntityName,
    string ActionName,
    string? StageName,
    string AggregateRoot,
    bool CrossesAggregateBoundary,
    IReadOnlyList<AggregateWriteTarget> Writes);

/// <summary>One write effect target of an action or inline subscription effect.</summary>
public sealed record AggregateWriteTarget(
    string DomainName,
    string EntityName,
    string AggregateRoot,
    string EffectKind,
    bool CrossesAggregateBoundary);
