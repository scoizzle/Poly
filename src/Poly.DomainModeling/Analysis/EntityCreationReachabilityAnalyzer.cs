using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Reports a non-root entity whose only construction factory is the internal child factory
/// (the entity attaches into an owning parent collection) when no action reachable from a
/// publicly constructible entity creates it. Such an entity has no creation door at all:
/// its public <c>Create</c> is internal and a declared action must create it through its
/// owning aggregate. The warning is advisory (a warning, not an error); it names the
/// aggregate parent so the missing action is actionable.
/// </summary>
internal sealed class EntityCreationReachabilityAnalyzer : INodeAnalyzer {
    public const string Id = "DomainEntityCreationReachability";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(DomainCatalogMetadata), typeof(EntityStructureMetadata), typeof(OwnershipAggregateMetadata)];
    public IReadOnlyList<Type> Produces => [];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is not Domain domain)
            return;
        if (RuntimeAnalysisCache.BoundSession(domain)?.Options.WorkspaceDomainApi != true)
            return;
        var lookup = context.GetTypeLookup(domain);
        if (lookup is null)
            return;

        var entities = lookup.Entities.ToList();
        var createsIntoParent = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var entity in entities) {
            createsIntoParent[entity.Name] =
                EntityStructureFacts.CreatesIntoParentCollection(entity, domain, context);
        }

        var createsBy = entities.ToDictionary(
            entity => entity.Name,
            entity => CreatedEntities(entity),
            StringComparer.Ordinal);

        var reachable = entities
            .Where(entity => !createsIntoParent[entity.Name])
            .Select(entity => entity.Name)
            .ToHashSet(StringComparer.Ordinal);
        var changed = true;
        while (changed) {
            changed = false;
            foreach (var source in reachable.ToList()) {
                if (!createsBy.TryGetValue(source, out var targets))
                    continue;
                foreach (var target in targets) {
                    if (reachable.Add(target))
                        changed = true;
                }
            }
        }

        var incoming = entities.ToDictionary(
            entity => entity.Name,
            _ => 0,
            StringComparer.Ordinal);
        foreach (var targets in createsBy.Values)
            foreach (var target in targets)
                if (incoming.ContainsKey(target))
                    incoming[target]++;
        var aggregate = context.GetMetadata<OwnershipAggregateMetadata>(domain)?.Aggregate;
        foreach (var entity in entities) {
            if (!createsIntoParent[entity.Name]
                || reachable.Contains(entity.Name)
                || incoming[entity.Name] > 0)
                continue;
            var parent = aggregate?.Entities.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, entity.Name, StringComparison.Ordinal));
            var parentName = parent?.AggregateParentName;
            var relationshipName = parent?.ParentRelationshipName;
            var hint = parentName is not null && relationshipName is not null
                ? $" Add an action on '{parentName}' that creates in '{relationshipName}' (or make the entity a root)."
                : " Add an action on its owning aggregate that creates it (or make the entity a root).";
            context.ReportWarning(
                entity,
                $"Entity '{entity.Name}' has no reachable public creation path: its Create factory is internal "
                + "because it attaches into an owning parent collection, and no action reachable from a root "
                + $"creates it.{hint}",
                DomainModelDiagnosticCodes.UncreatableEntity);
        }
    }

    private static HashSet<string> CreatedEntities(Entity entity) {
        var targets = new HashSet<string>(StringComparer.Ordinal);
        void Walk(IEnumerable<Effect> effects) {
            foreach (var effect in effects) {
                switch (effect) {
                    case CreateEntityInstance create:
                        targets.Add(create.Type.TypeName);
                        break;
                    case CreateEntityInRelationshipEffect createIn: {
                            var relationship = entity.Navigations.FirstOrDefault(candidate =>
                                string.Equals(candidate.Name, createIn.RelationshipName, StringComparison.Ordinal));
                            if (relationship is not null)
                                targets.Add(relationship.Target.TypeName);
                            break;
                        }
                    case CompositeEffect composite:
                        Walk(composite.Effects);
                        break;
                    case ConditionalEffect conditional:
                        Walk(conditional.ThenEffects);
                        if (conditional.ElseEffects is { Count: > 0 } otherwise)
                            Walk(otherwise);
                        break;
                    case ForEachEffect forEach:
                        Walk(forEach.Body);
                        break;
                }
            }
        }

        foreach (var action in entity.Actions)
            Walk(action.Effects);
        foreach (var stage in entity.Stages) {
            foreach (var action in stage.Actions)
                Walk(action.Effects);
            Walk(stage.OnEntryEffects);
            Walk(stage.OnExitEffects);
            foreach (var subscription in stage.Subscriptions)
                Walk(subscription.Effects);
        }
        foreach (var subscription in entity.Subscriptions)
            Walk(subscription.Effects);
        return targets;
    }
}
