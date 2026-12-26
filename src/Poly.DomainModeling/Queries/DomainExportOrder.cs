using Poly.DomainModeling.Ontology;

using Entity = Poly.DomainModeling.Ontology.Entity;
using EnumType = Poly.DomainModeling.Ontology.EnumType;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Queries;

/// <summary>
/// Declaration order for document projections (Q12). Projections list what the model lists, in
/// the order it lists it; nothing here sorts for determinism.
/// </summary>
internal static class DomainExportOrder {
    /// <summary>
    /// Entities, value types and enums in <see cref="Domain.Types"/> order, followed by the
    /// imported contract's value types, enums and key-based reference types; primitive types
    /// excluded. A same-named local declaration wins (analysis reports the clash).
    /// </summary>
    public static IReadOnlyList<DomainType> Types(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var types = new List<DomainType>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(DomainType type) {
            if (seen.Add(type.Name))
                types.Add(type);
        }
        foreach (var type in domain.Types.Where(t => t is Entity or ValueType or EnumType))
            Add(type);
        foreach (var contract in domain.ImportedContracts) {
            foreach (var valueType in contract.Types)
                Add(valueType);
            foreach (var enumType in contract.Enums)
                Add(enumType);
            foreach (var entityKey in contract.EntityKeys)
                Add(entityKey.ToReferenceValueType());
        }
        return types;
    }

    public static IReadOnlyDictionary<string, DomainType> ByName(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var byName = new Dictionary<string, DomainType>(StringComparer.Ordinal);
        foreach (var type in domain.Types)
            byName.TryAdd(type.Name, type);
        foreach (var type in Types(domain))
            byName.TryAdd(type.Name, type);
        return byName;
    }
}