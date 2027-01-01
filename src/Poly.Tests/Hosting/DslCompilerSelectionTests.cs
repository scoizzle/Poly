
using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;

using CompileMode = Poly.Compilation.CompileMode;
using Compiler = Poly.Compilation.HostCompilation;
using DbmsPack = Poly.Compilation.DbmsPack;

namespace Poly.Tests.Hosting;

/// <summary>
/// C-04: <c>DslCompiler</c> and poly pick libraries through the one
/// <see cref="LibrarySelection"/> path. The facade owns no selection rule of its own.
/// </summary>
public sealed class DslCompilerSelectionTests {
    // A unique Text must carry a length on a provider that cannot index an unbounded text column, so the
    // fixture declares one; `Note` stays unbounded and keeps the vendor's type on the column (#627).
    private const string Entity = "A: public entity {\n  X: Text unique length(1, 20)\n  Note: Text\n}\n";

    private static string Doc(params string[] uses) =>
        "domain D\n" + string.Concat(uses.Select(id => $"uses {id}\n")) + Entity;

    private static string VendorId(DbmsPack pack) => pack switch {
        DbmsPack.Sqlite => "sqlite",
        DbmsPack.SqlServer => "sqlserver",
        _ => "persistence",
    };

    private static LibraryCatalog WithVendor(LibraryCatalog catalog, DbmsPack pack) =>
        catalog.WithSelectionRule(new StorageLibrarySelectionRule(VendorId(pack)));

    private static SessionOptions DbOptions(LibraryCatalog catalog, DbmsPack pack) {
        var bound = WithVendor(catalog, pack);
        return new(bound, ProductCatalog.ImplicitIds);
    }

    private static SessionOptions DbOptions(LibraryCatalog catalog) =>
        new(catalog, ProductCatalog.ImplicitIds);

    private static string DbContextOf(Compiler.CompileResult result) =>
        result.Files!.Single(f => f.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;

    /// <summary>
    /// C-04 row test: a Db-mode document that lists a vendor loads exactly that vendor. A host
    /// DbmsPack naming a different vendor is refused rather than serving that DbContext through
    /// the other provider (#1338).
    /// </summary>
    [Test]
    public async Task DbMode_DocumentListingADifferentVendor_IsRefused() {
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).Compile(Doc("sqlserver"), CompileMode.Db, DbmsPack.Sqlite);

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Errors).IsNotEmpty();
    }

    /// <summary>A document listing no vendor takes the DbmsPack vendor; its DbContext and host agree.</summary>
    [Test]
    public async Task DbMode_DocumentListingNoVendor_TakesTheHostVendor() {
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).Compile(
            "domain D\n" + Entity, CompileMode.Db, DbmsPack.Sqlite);

        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Errors ?? []));
        await Assert.That(DbContextOf(result)).Contains("HasColumnType(\"TEXT\")");
    }

    /// <summary>
    /// A document that lists generic <c>persistence</c> beside a vendor (<c>uses persistence</c>, <c>uses sqlite</c>)
    /// loads the vendor only, the rule a host's vendor already follows: both register the storage pass, and loading
    /// both crashed every compile with an unpositioned "analyzer already registered".
    /// </summary>
    [Test]
    [Arguments("persistence sqlite")]
    [Arguments("sqlite persistence")]
    [Arguments("temporal http persistence sqlite")]
    public async Task Document_ListingPersistenceBesideAVendor_LoadsTheVendorOnly(string list) {
        var uses = list.Split(' ');
        var catalog = ProductCatalog.Create("sqlite");

        var ids = LibrarySelection.Resolve(DslSyntaxTree.Parse(Doc(uses)).Uses, new SessionOptions(catalog, ProductCatalog.ImplicitIds));
        var compiled = new PolyCompiler(catalog, SessionOptions.Bare(catalog)).Compile(Doc(uses), "both.poly");

        await Assert.That(ids).IsEquivalentTo(uses.Where(id => id != "persistence"));
        await Assert.That(compiled.Succeeded).IsTrue();
    }

    /// <summary>
    /// C-04 row test (D2): the facade selects what poly's session path selects. The oracle is an
    /// independent compile of the document with the ids written out and no facade rule.
    /// </summary>
    [Test]
    [Arguments(DbmsPack.Sqlite, new string[0])]
    [Arguments(DbmsPack.Sqlite, new[] { "temporal", "persistence" })]
    [Arguments(DbmsPack.Sqlite, new[] { "http" })]
    [Arguments(DbmsPack.Generic, new string[0])]
    [Arguments(DbmsPack.Generic, new[] { "temporal", "persistence" })]
    [Arguments(DbmsPack.Generic, new[] { "http" })]
    public async Task DbMode_SelectsSameLibrariesAsPoly(DbmsPack pack, string[] uses) {
        var vendor = VendorId(pack);
        var catalog = ProductCatalog.Create(pack == DbmsPack.Generic ? "generic" : vendor);
        var viaFacade = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).Compile(Doc(uses), CompileMode.Db, pack);

        var expectedIds = LibrarySelection.Resolve(
            DslSyntaxTree.Parse(Doc(uses)).Uses, DbOptions(catalog, pack));
        var oracle = new PolyCompiler(catalog, SessionOptions.Bare(catalog))
            .Compile(Doc(expectedIds.ToArray()), "oracle.poly");

        await Assert.That(viaFacade.Success).IsTrue().Because(string.Join("; ", viaFacade.Errors ?? []));
        await Assert.That(oracle.Succeeded).IsTrue().Because(string.Join("; ", oracle.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        await Assert.That(Sorted(viaFacade.Files!)).IsEquivalentTo(Sorted(oracle.Files));
    }

    /// <summary>
    /// C-04 F6: the one row whose order moved. Generic Db with a host-loaded http library and no
    /// <c>uses</c> loads <c>[storage, persistence, http]</c> (master: <c>[storage, http,
    /// persistence]</c>), so the emitted file order is pinned here.
    /// </summary>
    [Test]
    public async Task DbMode_GenericWithHostHttp_NoUses_FileOrderIsPinned() {
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).AddHostId("http")
            .Compile("domain D\n" + Entity, CompileMode.Db, DbmsPack.Generic);

        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Errors ?? []));
        await Assert.That(string.Join("|", result.Files!.Select(f => f.FileName))).IsEqualTo("A.cs|Poly.Types.cs|Poly.Runtime.cs|DDbContext.cs|DHandlers.cs|Program.cs|demo.http|appsettings.json|DDtos.cs|DProjections.cs|Poly.Runtime.Http.cs|Poly.Runtime.Problem.cs");
    }

    /// <summary>A4: the ids stamped on the domain are the ids the session loaded.</summary>
    [Test]
    [Arguments(DbmsPack.Sqlite, new string[0], new[] { "storage", "sqlite" })]
    [Arguments(DbmsPack.Sqlite, new[] { "persistence" }, new[] { "sqlite" })]
    [Arguments(DbmsPack.Sqlite, new[] { "http" }, new[] { "http", "sqlite" })]
    [Arguments(DbmsPack.Generic, new string[0], new[] { "storage", "persistence" })]
    public async Task DomainExtensions_CarryTheResolvedIds(DbmsPack pack, string[] uses, string[] expected) {
        var catalog = WithVendor(ProductCatalog.Create(VendorId(pack)), pack);
        var compiled = new PolyCompiler(catalog, DbOptions(catalog)).Compile(Doc(uses));

        await Assert.That(compiled.Succeeded).IsTrue();
        await Assert.That(compiled.Session!.Extensions.SequenceEqual(expected)).IsTrue()
            .Because(string.Join(",", compiled.Session.Extensions));
        await Assert.That(compiled.Domain!.Extensions.SequenceEqual(compiled.Session.Extensions)).IsTrue()
            .Because(string.Join(",", compiled.Domain.Extensions));
    }

    /// <summary>A4: host ids land on the domain as well as the session.</summary>
    [Test]
    public async Task DomainExtensions_CarryHostIds_WhenDocumentOmitsUses() {
        var catalog = ProductCatalog.Create("generic");
        var options = new SessionOptions(catalog, ProductCatalog.ImplicitIds) {
            HostIds = ["http"],
        };
        var compiled = new PolyCompiler(catalog, options).Compile(Doc());

        await Assert.That(compiled.Succeeded).IsTrue();
        await Assert.That(compiled.Session!.Extensions).Contains("http");
        await Assert.That(compiled.Domain!.Extensions.SequenceEqual(compiled.Session.Extensions)).IsTrue();
    }

    /// <summary>A3: an unknown id is a positioned DSL0002 diagnostic, never an exception.</summary>
    [Test]
    public async Task UnknownUses_WithAStorageVendor_IsADiagnosticNotAnException() {
        var catalog = ProductCatalog.Create("sqlite");
        var result = new PolyCompiler(catalog, DbOptions(catalog)).Compile(Doc("nope"), "x.poly");

        var diagnostic = result.Diagnostics.Single(d => d.Code == DiagnosticCodes.UnknownExtension);
        await Assert.That(diagnostic.Message).Contains("nope");
        await Assert.That(diagnostic.Placed).IsTrue();
    }

    /// <summary>#640: the refusal names the ids this catalog resolves, so the author can pick one.</summary>
    [Test]
    public async Task UnknownUses_NamesTheIdsTheCatalogResolves() {
        var catalog = ProductCatalog.Create("sqlite");
        var result = new PolyCompiler(catalog, DbOptions(catalog)).Compile(Doc("nope"), "x.poly");

        var diagnostic = result.Diagnostics.Single(d => d.Code == DiagnosticCodes.UnknownExtension);
        await Assert.That(diagnostic.Message).Contains("storage");
        await Assert.That(diagnostic.Message).Contains("sqlite");
        await Assert.That(diagnostic.Message).Contains("temporal");
    }

    /// <summary>A6: the catalog argument and the options' catalog are one catalog.</summary>
    [Test]
    public async Task PolyCompiler_CatalogDisagreeingWithOptions_FailsClosed() {
        var options = new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

        Assert.Throws<ArgumentException>(() => new PolyCompiler(ProductCatalog.Create("sqlite"), options));
        var compiler = new PolyCompiler(ProductCatalog.Catalog, options);
        var compiled = compiler.Compile("domain D\nA: entity { N: Number }");
        await Assert.That(compiled.Succeeded).IsTrue()
            .Because(string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
    }

    /// <summary>
    /// B1 probe 1: an arbitrary catalog factory returning the shared <see cref="ProductCatalog.Catalog"/>
    /// must still get the DbmsPack host vendor applied by the facade (master: Cd-04 options carried it).
    /// </summary>
    [Test]
    public async Task DbMode_SharedCatalogFactory_StillAppliesHostVendor() {
        var shared = new Compiler(_ => ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile(Doc(), CompileMode.Db, DbmsPack.Sqlite);
        var created = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Compile(Doc(), CompileMode.Db, DbmsPack.Sqlite);

        await Assert.That(shared.Success).IsTrue().Because(string.Join("; ", shared.Errors ?? []));
        await Assert.That(created.Success).IsTrue().Because(string.Join("; ", created.Errors ?? []));
        await Assert.That(Sorted(shared.Files!)).IsEquivalentTo(Sorted(created.Files!));
        // The host vendor applied: SQLite maps Text to TEXT; generic persistence would write varchar.
        await Assert.That(DbContextOf(shared)).Contains("HasColumnType(\"TEXT\")");
    }

    /// <summary>
    /// B1 probe 2: a catalog created with a host-file provider name that is not a library id must not
    /// turn that name into a selection id; implicits still resolve and compile.
    /// </summary>
    [Test]
    public async Task ProductCatalog_Create_UnknownHostVendor_DoesNotEnterSelection() {
        var catalog = ProductCatalog.Create("memory");
        var compiled = new PolyCompiler(catalog, new SessionOptions(catalog, ProductCatalog.ImplicitIds)).Compile(Doc());

        await Assert.That(compiled.Succeeded).IsTrue().Because(string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        await Assert.That(compiled.Domain!.Extensions.SequenceEqual(["storage", "persistence"])).IsTrue()
            .Because(string.Join(",", compiled.Domain.Extensions));
    }

    /// <summary>
    /// B1 probe 3: a catalog created with a host-file provider name selects only the options' ids;
    /// no host vendor is applied unless the facade binds one, and <c>SessionOptions.Bare</c> stays bare.
    /// </summary>
    [Test]
    public async Task ProductCatalog_Create_WithNoVendorInOptions_SelectsImplicitSet_AndBareIsBare() {
        var catalog = ProductCatalog.Create("sqlite");

        var ids = LibrarySelection.Resolve([], new SessionOptions(catalog, ProductCatalog.ImplicitIds));
        await Assert.That(ids.SequenceEqual(["storage", "persistence"])).IsTrue()
            .Because(string.Join(",", ids));

        var bare = LibrarySelection.Resolve([], SessionOptions.Bare(catalog));
        await Assert.That(bare).IsEmpty();
    }

    private static List<string> Sorted(IEnumerable<(string FileName, string Source)> files) =>
        files.OrderBy(f => f.FileName, StringComparer.Ordinal).Select(f => $"{f.FileName}\n{f.Source}").ToList();
}