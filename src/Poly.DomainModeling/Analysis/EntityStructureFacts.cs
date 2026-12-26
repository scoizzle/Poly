using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax.Analysis;

namespace Poly.DomainModeling.Analysis;

/// <summary>The structure facts storage projections ask for, published over the analysis pass.</summary>
public static class EntityStructureFacts {
    /// <summary>Property names that a create must supply or check as required.</summary>
    public static IReadOnlySet<string> ComputeRequiredPropertyNames(Entity entity) =>
        EntityStructureAnalyzer.ComputeRequiredPropertyNames(entity);

    /// <summary>True when the entity has only an implicit single-stage lifecycle.</summary>
    public static bool IsImplicitStage(Entity entity, Domain? domain = null) =>
        EntityStructureAnalyzer.IsImplicitStage(entity, domain);

    /// <summary>The create-slot kind of a property.</summary>
    public static CreateSlotKind SlotKindFor(Property property) =>
        EntityStructureAnalyzer.SlotKindFor(property);

    /// <summary>
    /// True when the entity's <c>Create</c> factory attaches the new row into an owning parent's collection, so the
    /// generated factory is internal and callers must use the parent's declared create-in action (#1596).
    /// </summary>
    public static bool CreatesIntoParentCollection(Entity entity, Domain domain, INodeMetadataProvider metadata) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(metadata);
        var lookup = metadata.GetTypeLookup(domain);
        var slots = metadata.GetStructure(entity)?.CreateSlots ?? [];
        foreach (var slot in slots.Where(slot => slot.Shape == CreateSlotShape.Reference)) {
            var navRel = entity.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, slot.Name, StringComparison.Ordinal));
            if (navRel is null)
                continue;
            Entity? peerEntity = null;
            if (lookup is not null
                && lookup.Types.TryGetValue(slot.Type.TypeName, out var resolvedPeer)
                && resolvedPeer is Entity pe)
                peerEntity = pe;
            peerEntity ??= domain.Types.OfType<Entity>()
                .FirstOrDefault(e => string.Equals(e.Name, slot.Type.TypeName, StringComparison.Ordinal));
            if (peerEntity is null)
                continue;
            var inverse = CreateInWiring.Inverse(entity, navRel, peerEntity);
            if (inverse is not null && CreateInWiring.IsCollection(inverse))
                return true;
        }
        return false;
    }
}
