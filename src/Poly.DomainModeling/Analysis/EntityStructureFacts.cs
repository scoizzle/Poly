using Poly.DomainModeling.Ontology;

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
}
