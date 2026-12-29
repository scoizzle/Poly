using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Storage deployment facts inferred from a domain's loaded library ids. A concrete vendor id
/// is the database a domain's writes commit to; provider-neutral <c>persistence</c> and absent
/// storage have no concrete vendor. This is deliberately not a platform dependency: the
/// identifiers are the extension ids a document lists beside <c>persistence</c>.
/// </summary>
internal static class StorageBoundaryFacts {
    private static readonly HashSet<string> ConcreteVendorIds = new(StringComparer.Ordinal) {
        "sqlite",
        "sqlserver",
        "mysql",
    };

    /// <summary>The domain's concrete storage vendor id, or null for neutral/unknown storage.</summary>
    public static string? VendorOf(Domain domain) =>
        domain.Extensions.FirstOrDefault(id => ConcreteVendorIds.Contains(id));

    /// <summary>A human label for a vendor fact in a boundary diagnostic.</summary>
    public static string Label(string? vendor) =>
        string.IsNullOrWhiteSpace(vendor) ? "provider-neutral persistence" : vendor;
}
