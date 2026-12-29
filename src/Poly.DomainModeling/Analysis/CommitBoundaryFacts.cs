using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Storage deployment facts inferred from a domain's loaded libraries. A concrete vendor comes
/// from the loaded capability (<see cref="IStoreVendorLibrary"/>), never from a hard-coded id
/// set: the vendor is the database a domain's writes commit to, while provider-neutral
/// <c>persistence</c> and absent storage have no concrete vendor.
/// </summary>
internal static class CommitBoundaryFacts {
    /// <summary>The domain's concrete storage vendor id, or null for neutral/unknown storage.</summary>
    public static string? VendorOf(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var session = RuntimeAnalysisCache.BoundSession(domain) ?? RuntimeAnalysisCache.Session(domain);
        var catalog = session.Options.Catalog;
        foreach (var id in session.Extensions.Concat(domain.Extensions).Distinct(StringComparer.Ordinal)) {
            var library = catalog.TryResolve(id) switch {
                LibraryLookup lookup => lookup.Library,
                LibraryResolveFailure => null,
            };
            if (library is IStoreVendorLibrary vendor)
                return vendor.StoreVendorId;
        }
        return null;
    }

    /// <summary>A human label for a vendor fact in a boundary diagnostic.</summary>
    public static string Label(string? vendor) =>
        string.IsNullOrWhiteSpace(vendor) ? "provider-neutral persistence" : vendor;
}
