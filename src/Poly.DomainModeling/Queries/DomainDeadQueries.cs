using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Queries;

/// <summary>One dead or unreachable domain fact: a stage no hop enters, a subscription that cannot fire, or a property no effect writes.</summary>
public sealed record DomainDeadIssue(
    string Kind,
    string Entity,
    string? Stage,
    string? Property,
    string ElementPath,
    string Message);

/// <summary>Dead-domain findings, both as one ordered list and grouped by kind.</summary>
public sealed record DomainDeadReport(
    IReadOnlyList<DomainDeadIssue> Issues,
    IReadOnlyList<DomainDeadIssue> UnreachableStages,
    IReadOnlyList<DomainDeadIssue> UnreachableSubscriptions,
    IReadOnlyList<DomainDeadIssue> NeverAssignedProperties);

/// <summary>
/// Read-only dead-code queries over a <see cref="Domain"/>. It reuses the analyzer's own transitions and
/// assigned-property walks (<see cref="EntityStructureAnalyzer"/>) so the review command and the
/// domain diagnostics cannot disagree on what is unreachable or never written.
/// </summary>
public static class DomainDeadQueries {
    public const string UnreachableStage = "unreachable-stage";
    public const string UnreachableSubscription = "unreachable-subscription";
    public const string NeverAssignedProperty = "never-assigned-property";

    public static DomainDeadReport Analyze(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);

        var stages = new List<DomainDeadIssue>();
        var subscriptions = new List<DomainDeadIssue>();
        var properties = new List<DomainDeadIssue>();
        var deadStageNames = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        var entities = domain.Types.OfType<Entity>().ToList();
        // First pass: every entity's never-entered stages, so subscription targets are already known.
        foreach (var entity in entities) {
            var initial = entity.InitialStage;
            var deadStages = entity.Stages
                .Where(stage => !ReferenceEquals(stage, initial)
                    && !EntityStructureAnalyzer.TransitionsTo(entity, stage.Name))
                .ToList();
            deadStageNames[entity.Name] = [.. deadStages.Select(stage => stage.Name)];
            foreach (var stage in deadStages) {
                stages.Add(new DomainDeadIssue(
                    UnreachableStage, entity.Name, stage.Name, null,
                    DomainElementPath.Resolve(domain, stage),
                    $"Stage '{stage.Name}' on entity '{entity.Name}' is not the initial stage ('{initial?.Name}') "
                    + "and nothing in the entity transitions into it."));
            }
        }

        foreach (var entity in entities) {
            var assigned = EntityStructureAnalyzer.ComputeAssignOnlyPropertyNames(entity);
            foreach (var property in entity.Properties.Where(property => !assigned.Contains(property.Name))) {
                properties.Add(new DomainDeadIssue(
                    NeverAssignedProperty, entity.Name, null, property.Name,
                    DomainElementPath.Resolve(domain, property),
                    $"Property '{entity.Name}.{property.Name}' is never assigned by any action, entry/exit block, "
                    + "or subscription effect; only a create initializer or default can set it."));
            }

            ReportSubscriptions(domain, entity, null, entity.Subscriptions, deadStageNames, subscriptions);
            foreach (var stage in entity.Stages)
                ReportSubscriptions(domain, entity, stage, stage.Subscriptions, deadStageNames, subscriptions);
        }

        var issues = stages.Concat(subscriptions).Concat(properties)
            .OrderBy(static issue => issue.ElementPath, StringComparer.Ordinal)
            .ThenBy(static issue => issue.Kind, StringComparer.Ordinal)
            .ThenBy(static issue => issue.Property, StringComparer.Ordinal)
            .ToList();
        return new(
            issues,
            [.. issues.Where(static issue => issue.Kind == UnreachableStage)],
            [.. issues.Where(static issue => issue.Kind == UnreachableSubscription)],
            [.. issues.Where(static issue => issue.Kind == NeverAssignedProperty)]);
    }

    private static void ReportSubscriptions(
        Domain domain,
        Entity owner,
        Stage? ownerStage,
        IReadOnlyList<StageSubscription> subscriptions,
        IReadOnlyDictionary<string, HashSet<string>> deadStageNames,
        List<DomainDeadIssue> issues) {
        foreach (var subscription in subscriptions) {
            if (ownerStage is not null
                && deadStageNames.TryGetValue(owner.Name, out var ownerDead)
                && ownerDead.Contains(ownerStage.Name)) {
                issues.Add(new DomainDeadIssue(
                    UnreachableSubscription, owner.Name, ownerStage.Name, null,
                    DomainElementPath.Resolve(domain, subscription),
                    $"Subscription on '{owner.Name}' watches '{subscription.RelationshipName}' "
                    + $"{string.Join(", ", subscription.StageNames)}, but its owning stage '{ownerStage.Name}' is unreachable."));
                continue;
            }

            var relationship = owner.Navigations.FirstOrDefault(navigation =>
                string.Equals(navigation.Name, subscription.RelationshipName, StringComparison.Ordinal));
            if (relationship is null
                || domain.Types.OfType<Entity>().FirstOrDefault(entity =>
                    string.Equals(entity.Name, relationship.Target.TypeName, StringComparison.Ordinal)) is not { } target)
                continue;

            var targetDead = deadStageNames.TryGetValue(target.Name, out var dead) ? dead : [];
            var existing = subscription.StageNames
                .Distinct(StringComparer.Ordinal)
                .Where(stageName => target.Stages.Any(stage => string.Equals(stage.Name, stageName, StringComparison.Ordinal)))
                .ToList();
            var deadWatched = existing.Where(targetDead.Contains).ToList();
            if (deadWatched.Count == 0)
                continue;

            var scope = ownerStage is null ? $"entity '{owner.Name}'" : $"stage '{ownerStage.Name}' on '{owner.Name}'";
            issues.Add(new DomainDeadIssue(
                UnreachableSubscription, owner.Name, ownerStage?.Name, null,
                DomainElementPath.Resolve(domain, subscription),
                $"Subscription on {scope} watches '{subscription.RelationshipName}' "
                + $"{string.Join(", ", deadWatched)} on '{target.Name}', but nothing enters "
                + $"{(deadWatched.Count == 1 ? "that stage" : "those stages")} and "
                + $"{(deadWatched.Count == 1 ? "it is not" : "none is")} the initial stage ('{target.InitialStage?.Name}')."));
        }
    }
}
