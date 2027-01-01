using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Queries;
using Poly.Extensions.Http;
using Poly.Extensions.Posix;
using Poly.Extensions.Storage;
using Poly.DomainModeling.Libraries.Temporal;
using Poly.Extensions.TestGeneration;
using Poly.Extensions.Storage.Sqlite;
using Poly.Extensions.Storage.SqlServer;

namespace Poly.Extensions.Product;

/// <summary>
/// Core plus sqlite, sqlserver, http, and the posix platform header. <see cref="Catalog"/> has
/// the host-file contributors wired: persistence, sqlite and sqlserver emit the DbContext, http
/// emits Program.cs and demo.http. This is the product pack's fixed catalog composition: hosts
/// (poly, the demo, the MCP host through its supplied options, the HostCompilation factory) receive
/// this catalog or a factory for it instead of composing one in their own host libraries. The
/// posix package is surface-only until the Lower splice door carries a syscall body, and only a
/// caller that names a host target can load it. <c>mysql</c> is named with its refusal
/// (<c>MySqlRefusal</c>), never silently unknown: the pack ships but has no host provider.
/// </summary>
public static class ProductCatalog {
    public static LibraryCatalog Catalog { get; } = Build(wired: true);

    /// <summary>The composition root's <c>authoring</c> seed: the storage facet pack's id.</summary>
    internal static IReadOnlyList<string> AuthoringSeed { get; } = Catalog.Seed("authoring");

    /// <summary>
    /// Why <c>uses mysql</c> is refused: <c>Poly.Extensions.Storage.MySql</c> ships a model library, but the
    /// Minimal API host has no MySQL provider arm, so this catalog cannot load it for a host.
    /// Registering the pack is #552's product decision; until then the refusal says so.
    /// </summary>
    private const string MySqlRefusal =
        "the pack ships as Poly.Extensions.Storage.MySql, but it has no host provider arm, so this catalog cannot load it. Use 'sqlite' or 'sqlserver'.";

    /// <summary>
    /// The one implicit library set a document that lists no <c>uses</c> loads:
    /// <c>storage</c> (the <c>column</c>/<c>table</c> facet pack) and <c>persistence</c>
    /// (the <c>unique</c> storage-port compiler and the DbContext contributor). Bare
    /// sessions load none, and a document's non-empty <c>uses</c> list replaces the set.
    /// </summary>
    public static IReadOnlyList<string> ImplicitIds { get; } = ["storage", "persistence"];

    /// <summary>The generic storage library's id, the one a vendor library replaces.</summary>
    public const string GenericStorageId = PersistenceEmitLibrary.LibraryId;

    /// <summary>
    /// The same libraries with no host-file contributors: the model, its C# types and the five
    /// document export artifacts only. The MCP harness simulates, checks and exports single artifacts
    /// from this, so none of those emits a DbContext or a Program.cs. Its explicit project export is the
    /// one exception: that compiles the document with <see cref="Catalog"/>, where the document's own
    /// <c>uses http</c> is the request for a host.
    /// </summary>
    public static LibraryCatalog Model { get; } = Build(wired: false);

    /// <summary>
    /// A fresh wired catalog. <c>hostVendor</c> is accepted for the host-compilation factory
    /// (<see cref="Compilation.HostCompilation"/>) but never becomes the Minimal API provider:
    /// the provider is the storage vendor the session selected, resolved by the contributor
    /// from the domain's own loaded libraries (#1338).
    /// </summary>
    public static LibraryCatalog Create(string? hostVendor = null) => Build(wired: true);

    private static LibraryCatalog Build(bool wired) {
        var facets = new StorageFacetLibrary();
        var catalog = new LibraryCatalog()
            .With(new TemporalLibrary())
            .With(facets)
            .With(new PersistenceEmitLibrary(wired ? new DbContextArtifactContributor() : null))
            .With(new TestsLibrary())
            .WithArtifactContributor(new DocumentExportArtifactContributor())
            .WithArtifactContributor(new ViewArtifactContributor());
        if (wired)
            catalog = catalog.WithArtifactContributor(new ActorAuthorizationArtifactContributor());
        return catalog
            .With(new SqliteLibrary(wired ? new DbContextArtifactContributor() : null))
            .With(new SqlServerLibrary(wired ? new DbContextArtifactContributor() : null))
            .With(new HttpLibrary(wired ? new MinimalApiHostArtifactContributor() : null))
            .With(new PosixLibrary())
            .WithUnavailable("mysql", MySqlRefusal)
            .WithSeed("authoring", [facets.Id])
            .WithTargetTypeSystem(Poly.Extensions.CSharp.CSharpTypeSystem.Shared);
    }
}