using System.Xml.Linq;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.Http;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Storage.Sqlite;

using CompileMode = Poly.Compilation.CompileMode;
using Compiler = Poly.Compilation.HostCompilation;
using DbmsPack = Poly.Compilation.DbmsPack;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// Text snapshots of <see cref="DomainSession.Emit"/> (and the session catalog
/// after Emit) for every sample domain, plus DslCompiler host files for CRM.
/// </summary>
public sealed class EmitGoldenTests {
    private static readonly LibraryCatalog Catalog = TestCatalogs.Core
        .With(new SqliteLibrary())
        .With(new HttpLibrary());

    // Test-local seed: the ids a Db/All + Sqlite document loads (HttpLibrary is catalog-only here).
    private static readonly string[] Seed = [.. ProductCatalog.AuthoringSeed, "sqlite"];

    public static IEnumerable<string> SampleDomains() => GoldenDomains.Compilable.Select(d => d.Path);

    [Test]
    [MethodDataSource(nameof(SampleDomains))]
    public async Task Emit_MatchesGolden(string relativePath) {
        var poly = await File.ReadAllTextAsync(Path.Combine(GoldenDomains.RepoRoot, relativePath));
        var (files, catalogText) = CompileSample(poly);
        var produced = files
            .Where(static f => f.FileName != "Poly.Runtime.cs")
            .ToDictionary(
                f => f.FileName + ".golden",
                f => f.Source,
                StringComparer.Ordinal);
        produced["catalog.golden"] = catalogText;
        await AssertGoldens(
            Path.Combine(GoldenRoot(), Path.GetFileNameWithoutExtension(relativePath)!),
            produced);
    }

    [Test]
    public async Task Crm_DslCompilerHostFiles_MatchGolden() {
        var poly = await File.ReadAllTextAsync(
            Path.Combine(GoldenDomains.RepoRoot, "docs/probes/dogfood/crm.poly"));
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(poly, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(
                $"DslCompiler failed: {string.Join("; ", result.Errors ?? [])}");

        var emitNames = CompileSample(poly).Files
            .Select(f => f.FileName)
            .ToHashSet(StringComparer.Ordinal);
        var hostFiles = result.Files!
            .Where(f => !emitNames.Contains(f.FileName))
            .ToList();
        var produced = hostFiles.ToDictionary(
            f => f.FileName + ".golden",
            f => f.Source,
            StringComparer.Ordinal);
        await AssertGoldens(Path.Combine(GoldenRoot(), "crm-dslcompiler"), produced);
    }

    /// <summary>
    /// The document's <c>uses</c> order decides which vendor type map wins (crm's DbContext is pinned whole by
    /// its host-file golden): with `uses persistence` before `uses temporal` the facade's storage vendor
    /// resolves the first vendor and the sqlite map turns every `Date` column into `date`. The vendor must
    /// come last, so the document's `uses` block ends with `uses persistence`
    /// (docs/decisions/2026-10-15-multi-vendor-storage-layout.md:206,596).
    /// </summary>
    [Test]
    public async Task Hotel_DslCompiler_LoadOrderTemporalThenSqlite_KeepsDateAsText() {
        var poly = await File.ReadAllTextAsync(
            Path.Combine(GoldenDomains.RepoRoot, "docs/probes/dogfood/hotel.poly"));
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(poly, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(
                $"DslCompiler failed: {string.Join("; ", result.Errors ?? [])}");

        var dbContext = result.Files!.Single(f => f.FileName == "HotelDbContext.cs").Source;
        await Assert.That(dbContext).Contains("HasColumnName(\"checkInDate\").HasColumnType(\"TEXT\")");
        await Assert.That(dbContext).Contains("HasColumnName(\"checkOutDate\").HasColumnType(\"TEXT\")");
        await Assert.That(dbContext).Contains("HasColumnName(\"startDate\").HasColumnType(\"TEXT\")");
        await Assert.That(dbContext).Contains("HasColumnName(\"endDate\").HasColumnType(\"TEXT\")");
        await Assert.That(dbContext).DoesNotContain("HasColumnType(\"date\")");
    }

    // Regenerate: poly build src/Poly.RestApi/library.poly --out <a temp directory>, then copy the .cs files and
    // demo.http from its Library/ to src/Poly.RestApi/. Poly.RestApi.csproj is the demo's own project, so leave the
    // emitted Library.csproj and manifest behind.
    [Test]
    public async Task LibraryDemo_DslCompilerOutput_MatchesCheckedInDemo() {
        var demoDir = Path.Combine(GoldenDomains.RepoRoot, "src", "Poly.RestApi");
        var poly = await File.ReadAllTextAsync(Path.Combine(demoDir, "library.poly"));
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(poly, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(
                $"DslCompiler failed: {string.Join("; ", result.Errors ?? [])}");

        var produced = result.Files!.ToDictionary(f => f.FileName, f => f.Source, StringComparer.Ordinal);
        var checkedIn = Directory.GetFiles(demoDir)
            .Select(p => Path.GetFileName(p)!)
            .Where(name => name.EndsWith(".cs", StringComparison.Ordinal) || name is "demo.http" or "appsettings.json")
            .Order(StringComparer.Ordinal)
            .ToArray();
        await Assert.That(checkedIn).IsEquivalentTo(produced.Keys.Order(StringComparer.Ordinal).ToArray());
        foreach (var (fileName, source) in produced) {
            var disk = Normalize(await File.ReadAllTextAsync(Path.Combine(demoDir, fileName)));
            await Assert.That(Normalize(source)).IsEqualTo(disk).Because(fileName);
        }
        // The structured physical-schema id replaces the legacy printed-OnModelCreating hash; the schema itself is unchanged.
        await Assert.That(produced["Program.cs"]).Contains("var schemaId = 557686225;");
    }

    // The generated RestApi app is self-contained: printed C# needs no project reference.
    [Test]
    public async Task RestApi_Csproj_DeclaresNoProjectReference() {
        var csprojPath = Path.Combine(GoldenDomains.RepoRoot, "src", "Poly.RestApi", "Poly.RestApi.csproj");
        var document = XDocument.Load(csprojPath);
        var projectReferences = document.Descendants("ProjectReference").ToArray();
        await Assert.That(projectReferences.Length).IsEqualTo(0)
            .Because($"src/Poly.RestApi/Poly.RestApi.csproj must stay self-contained (no <ProjectReference>); found {projectReferences.Length} in {csprojPath}");
    }

    private static (IReadOnlyList<(string FileName, string Source)> Files, string CatalogText)
        CompileSample(string poly) {
        var (session, domain, analysis) = AnalyzeSample(poly);
        var files = session.Emit(domain, analysis.RequireClean());
        return (files, CatalogText(session));
    }

    internal static (DomainSession Session, Domain Domain, AnalysisResult Analysis)
        AnalyzeSampleFile(string relativePath) {
        var poly = File.ReadAllText(Path.Combine(GoldenDomains.RepoRoot, relativePath));
        return AnalyzeSample(poly);
    }

    private static (DomainSession Session, Domain Domain, AnalysisResult Analysis)
        AnalyzeSample(string poly) {
        var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, Seed, Catalog);
        var changes = DomainCompilation.WithSeed(new PolyDslParser(poly, session).Parse(), Seed);
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
        if (!outcome.Succeeded) {
            var errors = string.Join("; ", outcome.Analysis.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.Message));
            throw new InvalidOperationException($"AnalyzeSample failed: {errors}");
        }
        return (session, outcome.Root, outcome.Analysis);
    }

    private static string CatalogText(DomainSession session) => session.ArtifactCatalog.ToText();

    // Set POLY_UPDATE_GOLDEN=1 to write snapshots instead of comparing.
    private static async Task AssertGoldens(string dir, Dictionary<string, string> produced) {
        if (Environment.GetEnvironmentVariable("POLY_UPDATE_GOLDEN") == "1") {
            Directory.CreateDirectory(dir);
            foreach (var (name, text) in produced)
                await File.WriteAllTextAsync(Path.Combine(dir, name), Normalize(text));
            foreach (var path in Directory.GetFiles(dir, "*.golden")) {
                if (!produced.ContainsKey(Path.GetFileName(path)))
                    File.Delete(path);
            }
            return;
        }

        var onDisk = Directory.GetFiles(dir, "*.golden").Select(p => Path.GetFileName(p)!).ToArray();
        await Assert.That(onDisk.Order(StringComparer.Ordinal).ToArray())
            .IsEquivalentTo(produced.Keys.Order(StringComparer.Ordinal).ToArray());
        foreach (var (name, text) in produced) {
            var expected = Normalize(await File.ReadAllTextAsync(Path.Combine(dir, name)));
            await Assert.That(Normalize(text)).IsEqualTo(expected);
        }
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n");

    private static string GoldenRoot() =>
        Path.Combine(GoldenDomains.RepoRoot, "src", "Poly.Tests", "DomainModeling", "Compile", "EmitGolden");
}