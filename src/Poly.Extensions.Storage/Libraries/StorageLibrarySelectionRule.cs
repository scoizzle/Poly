using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology.Constraints;

namespace Poly.Extensions.Storage;

/// <summary>
/// Storage's library-selection rule: generic <c>persistence</c> is dropped beside a vendor
/// storage library, a host-chosen vendor replaces it in place (or is appended when no storage
/// compiler is selected), and authoring ensures the <c>column</c>/<c>table</c> facet pack is
/// registered. The catalog registers this rule because a storage library is present; the
/// composition root binds the host vendor when it composes the catalog.
/// </summary>
public sealed class StorageLibrarySelectionRule : ILibrarySelectionRule {
    /// <summary>The vendor-less rule shared by the storage libraries' selection-rule providers.</summary>
    public static StorageLibrarySelectionRule Instance { get; } = new();

    private readonly string? _hostVendor;

    public StorageLibrarySelectionRule(string? hostVendor = null) {
        _hostVendor = hostVendor;
    }

    public IReadOnlyList<string> SelectDocumentIds(IReadOnlyList<string> ids, LibraryCatalog catalog) =>
        WithoutPersistenceBesideAVendor(ids, catalog);

    public IReadOnlyList<string> SelectAllIds(
        IReadOnlyList<string> ids, bool fromDocument, SessionOptions options, LibraryCatalog catalog) {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(catalog);
        if (_hostVendor is not { } vendor)
            return ids;
        var updated = new List<string>(ids);
        ApplyStorageVendor(updated, vendor, fromDocument, catalog);
        return updated;
    }

    public void Complete(SessionBuilder builder, SessionOptions options) {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Authoring)
            StorageFacetLibrary.EnsureRegistered(builder);
    }

    /// <summary>
    /// A vendor storage library (<c>sqlite</c>, <c>sqlserver</c>, …) is persistence for its database, so a
    /// <c>persistence</c> listed beside one goes: both register the storage pass, and loading both is refused.
    /// The same rule <see cref="ApplyStorageVendor"/> applies for a host's vendor.
    /// </summary>
    private static IReadOnlyList<string> WithoutPersistenceBesideAVendor(IReadOnlyList<string> ids, LibraryCatalog catalog) {
        if (!ids.Contains(PersistenceEmitLibrary.LibraryId, StringComparer.Ordinal))
            return ids;
        var providers = catalog.ProvidersOf(new UniqueConstraint());
        var vendor = ids.Any(id =>
            !string.Equals(id, PersistenceEmitLibrary.LibraryId, StringComparison.Ordinal)
            && providers.Contains(id, StringComparer.Ordinal));
        return vendor
            ? [.. ids.Where(id => !string.Equals(id, PersistenceEmitLibrary.LibraryId, StringComparison.Ordinal))]
            : ids;
    }

    /// <summary>
    /// A storage compiler other than generic <c>persistence</c> in the list wins: it is the
    /// vendor, so no second one is added, and a <c>persistence</c> beside it goes (an author's own
    /// only when the host's vendor is a different library). With none, a listed
    /// <c>persistence</c> becomes the vendor where it stands, and with no storage compiler at all
    /// the vendor is appended.
    /// </summary>
    private static void ApplyStorageVendor(
        List<string> ids, string vendor, bool fromDocument, LibraryCatalog catalog) {
        catalog.Resolve(vendor);
        var providers = catalog.ProvidersOf(new UniqueConstraint());
        if (!providers.Contains(vendor, StringComparer.Ordinal))
            throw new InvalidOperationException(
                $"Storage vendor '{vendor}' is not a storage library: it installs no compiler for a unique constraint.");
        var persistence = ids.IndexOf(PersistenceEmitLibrary.LibraryId);
        var other = ids.Exists(id =>
            !string.Equals(id, PersistenceEmitLibrary.LibraryId, StringComparison.Ordinal)
            && providers.Contains(id, StringComparer.Ordinal));
        // A host's DbmsPack (when it names a real vendor) and a vendor the document names are one
        // fact; conflicting guesses are refused instead of silently serving the document's DbContext
        // through the host pack's provider. Generic persistence is not a vendor and never conflicts.
        if (fromDocument
            && !string.Equals(vendor, PersistenceEmitLibrary.LibraryId, StringComparison.Ordinal)) {
            var conflicting = ids.FirstOrDefault(id =>
                !string.Equals(id, PersistenceEmitLibrary.LibraryId, StringComparison.Ordinal)
                && !string.Equals(id, vendor, StringComparison.Ordinal)
                && providers.Contains(id, StringComparer.Ordinal));
            if (conflicting is not null)
                throw new InvalidOperationException(
                    $"Host storage vendor '{vendor}' conflicts with the document's storage vendor '{conflicting}'.");
        }
        if (other) {
            var vendorIsPersistence = string.Equals(vendor, PersistenceEmitLibrary.LibraryId, StringComparison.Ordinal);
            if (persistence >= 0 && (!fromDocument || !vendorIsPersistence))
                ids.RemoveAt(persistence);
        }
        else if (persistence >= 0)
            ids[persistence] = vendor;
        else
            ids.Add(vendor);
    }
}
