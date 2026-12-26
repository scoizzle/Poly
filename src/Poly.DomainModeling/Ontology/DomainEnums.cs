namespace Poly.DomainModeling.Ontology;

/// <summary>
/// The one enum view over a domain: the enums the domain declares plus the enums its
/// imported contracts bring in. A local declaration wins over an imported homonym (analysis
/// reports <c>DMCON001</c> for the clash, so no valid domain relies on this order).
/// </summary>
public static class DomainEnums {
    public static IReadOnlyDictionary<string, EnumType> ByName(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var enums = new Dictionary<string, EnumType>(StringComparer.Ordinal);
        foreach (var enumType in domain.Types.OfType<EnumType>())
            enums.TryAdd(enumType.Name, enumType);
        foreach (var contract in domain.ImportedContracts) {
            foreach (var enumType in contract.Enums)
                enums.TryAdd(enumType.Name, enumType);
        }
        return enums;
    }

    public static IReadOnlyList<EnumType> All(Domain domain) =>
        [.. ByName(domain).Values];
}
