using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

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

        var createInitializedByEntity = ComputeCreateInitializedProperties(domain);
        foreach (var entity in entities) {
            var assigned = EntityStructureAnalyzer.ComputeAssignOnlyPropertyNames(entity);
            var createInitialized = createInitializedByEntity.GetValueOrDefault(entity.Name) ?? [];
            foreach (var property in DirectRelationshipFacts.GetProperties(domain, entity).Where(property =>
                !assigned.Contains(property.Name)
                && !createInitialized.Contains(property.Name)
                && !property.Constraints.Any(static c => c is PrefixedConstraint)
                && !EntityStructureAnalyzer.IsRequired(property))) {
                properties.Add(new DomainDeadIssue(
                    NeverAssignedProperty, entity.Name, null, property.Name,
                    DomainElementPath.Resolve(domain, property),
                    $"Property '{entity.Name}.{property.Name}' is never assigned by any action, entry/exit block, "
                    + "or subscription effect, has no default, and is not supplied by any create initializer; "
                    + "as an optional property it is never initialized."));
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

    /// <summary>
    /// Property names initialized when an instance is created: a <c>default(...)</c> constraint, or an
    /// initializer binding in a <c>create</c> / <c>create in</c> effect anywhere in the domain. Required
    /// properties are supplied by the generated <c>Create</c> factory itself (see callers), so only an
    /// optional property with none of these has no way to be initialized in authored logic.
    /// </summary>
    private static Dictionary<string, HashSet<string>> ComputeCreateInitializedProperties(Domain domain) {
        var initialized = domain.Types.OfType<Entity>().ToDictionary(
            e => e.Name,
            e => DirectRelationshipFacts.GetProperties(domain, e)
                .Where(property => property.Constraints.Any(static c => c is DefaultValueConstraint or PrefixedConstraint))
                .Select(property => property.Name)
                .ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);

        void AddInitializers(string? targetTypeName, IReadOnlyList<PropertyBinding> initializers) {
            if (targetTypeName is null || !initialized.TryGetValue(targetTypeName, out var names))
                return;
            foreach (var initializer in initializers)
                names.Add(initializer.PropertyName);
        }

        void Walk(Entity owner, Effect effect) {
            switch (effect) {
                case CreateEntityInstance create:
                    AddInitializers(create.Type.TypeName, create.Initializers);
                    break;
                case CreateEntityInRelationshipEffect createIn:
                    var target = owner.Navigations.FirstOrDefault(n =>
                        string.Equals(n.Name, createIn.RelationshipName, StringComparison.Ordinal))?.Target.TypeName;
                    AddInitializers(target, createIn.Initializers);
                    break;
                case CompositeEffect composite:
                    foreach (var child in composite.Effects)
                        Walk(owner, child);
                    break;
                case ForEachEffect forEach:
                    foreach (var child in forEach.Body)
                        Walk(owner, child);
                    break;
                case ConditionalEffect conditional:
                    foreach (var child in conditional.ThenEffects)
                        Walk(owner, child);
                    if (conditional.ElseEffects is not null)
                        foreach (var child in conditional.ElseEffects)
                            Walk(owner, child);
                    break;
            }
        }

        foreach (var owner in domain.Types.OfType<Entity>()) {
            foreach (var action in owner.Actions)
                foreach (var effect in action.Effects)
                    Walk(owner, effect);
            foreach (var stage in owner.Stages) {
                foreach (var action in stage.Actions)
                    foreach (var effect in action.Effects)
                        Walk(owner, effect);
                foreach (var effect in stage.OnEntryEffects)
                    Walk(owner, effect);
                foreach (var effect in stage.OnExitEffects)
                    Walk(owner, effect);
                foreach (var subscription in stage.Subscriptions)
                    foreach (var effect in subscription.Effects)
                        Walk(owner, effect);
            }
            foreach (var subscription in owner.Subscriptions)
                foreach (var effect in subscription.Effects)
                    Walk(owner, effect);
        }
        return initialized;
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
