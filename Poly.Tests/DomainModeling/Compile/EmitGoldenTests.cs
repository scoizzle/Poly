using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Libraries.Http;
using Poly.DomainModeling.Ontology;
using Poly.Packs.Sqlite;

using CompileMode = Poly.DslCompiler.CompileMode;
using Compiler = Poly.DslCompiler.DslCompiler;
using DbmsPack = Poly.DslCompiler.DbmsPack;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// Text snapshots of <see cref="DomainSession.Emit"/> (and the session catalog
/// after Emit) for every sample domain, plus DslCompiler host files for CRM.
/// </summary>
public sealed class EmitGoldenTests {
    private static readonly ExtensionCatalog Catalog = ExtensionCatalog.Core
        .With(new SqliteLibrary())
        .With(new HttpLibrary());

    // Test-local seed: the ids a Db/All + Sqlite document loads (HttpLibrary is catalog-only here).
    private static readonly string[] Seed = [.. ExtensionCatalog.ProductAuthoring, "sqlite"];

    public static IEnumerable<string> SampleDomains() => GoldenDomains.Compilable.Select(d => d.Path);

    [Test]
    [MethodDataSource(nameof(SampleDomains))]
    public async Task Emit_MatchesGolden(string relativePath) {
        var poly = await File.ReadAllTextAsync(Path.Combine(FindRepoRoot(), relativePath));
        var (files, catalogText) = CompileSample(poly);
        var produced = files.ToDictionary(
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
            Path.Combine(FindRepoRoot(), "docs/probes/dogfood/crm.poly"));
        var result = new Compiler()
            .Load(new HttpLibrary())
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
    /// The document's <c>uses</c> order decides which vendor type map wins when the facade
    /// resolves <c>persistence</c> to <c>sqlite</c> (<c>StorageVendor</c>, Db/All modes): the
    /// vendor library must come last, so <c>uses temporal</c> precedes <c>uses persistence</c>
    /// and the sqlite map keeps <c>closeBy</c> a <c>TEXT</c> column
    /// (docs/decisions/2026-10-15-multi-vendor-storage-layout.md:206,596).
    /// </summary>
    [Test]
    public async Task Crm_DslCompiler_LoadOrderTemporalThenSqlite_KeepsDateAsText() {
        var poly = await File.ReadAllTextAsync(
            Path.Combine(FindRepoRoot(), "docs/probes/dogfood/crm.poly"));
        var result = new Compiler()
            .Load(new HttpLibrary())
            .Compile(poly, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(
                $"DslCompiler failed: {string.Join("; ", result.Errors ?? [])}");

        var dbContext = result.Files!.Single(f => f.FileName == "CrmDbContext.cs").Source;
        await Assert.That(dbContext).Contains("HasColumnName(\"closeBy\").HasColumnType(\"TEXT\")");
        await Assert.That(dbContext).Contains("HasColumnName(\"dueOn\").HasColumnType(\"TEXT\")");
    }

    /// <summary>
    /// The same load-order hazard on the second dogfood document: with `uses persistence`
    /// before `uses temporal` the facade's storage vendor resolves the first vendor and the
    /// sqlite map turns every `Date` column into `date`. The vendor must come last, so the
    /// document's `uses` block ends with `uses persistence`.
    /// </summary>
    [Test]
    public async Task Hotel_DslCompiler_LoadOrderTemporalThenSqlite_KeepsDateAsText() {
        var poly = await File.ReadAllTextAsync(
            Path.Combine(FindRepoRoot(), "docs/probes/dogfood/hotel.poly"));
        var result = new Compiler()
            .Load(new HttpLibrary())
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

    // Regenerate: polyc build demo/Poly.RestApi/library.poly --out demo
    // (the compiler writes demo/Library/; the files are renamed to Poly.RestApi/).
    [Test]
    public async Task LibraryDemo_DslCompilerOutput_MatchesCheckedInDemo() {
        var demoDir = Path.Combine(FindRepoRoot(), "demo", "Poly.RestApi");
        var poly = await File.ReadAllTextAsync(Path.Combine(demoDir, "library.poly"));
        var result = new Compiler()
            .Load(new HttpLibrary())
            .Compile(poly, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(
                $"DslCompiler failed: {string.Join("; ", result.Errors ?? [])}");

        var produced = result.Files!.ToDictionary(f => f.FileName, f => f.Source, StringComparer.Ordinal);
        var checkedIn = Directory.GetFiles(demoDir)
            .Select(p => Path.GetFileName(p)!)
            .Where(name => name.EndsWith(".cs", StringComparison.Ordinal) || name == "demo.http")
            .Order(StringComparer.Ordinal)
            .ToArray();
        await Assert.That(checkedIn).IsEquivalentTo(produced.Keys.Order(StringComparer.Ordinal).ToArray());
        foreach (var (fileName, source) in produced) {
            var disk = Normalize(await File.ReadAllTextAsync(Path.Combine(demoDir, fileName)));
            await Assert.That(Normalize(source)).IsEqualTo(disk).Because(fileName);
        }
    }

    [Test]
    [MethodDataSource(nameof(SampleDomains))]
    public async Task Emit_IsReproducible(string relativePath) {
        var poly = await File.ReadAllTextAsync(Path.Combine(FindRepoRoot(), relativePath));

        var first = CompileSample(poly);
        var second = CompileSample(poly);
        await AssertSameOutput(first, second);

        var (session, domain, analysis) = AnalyzeSample(poly);
        var once = session.Emit(domain, analysis.RequireClean());
        var catalogOnce = CatalogText(session);
        var twice = session.Emit(domain, analysis.RequireClean());
        var catalogTwice = CatalogText(session);
        await AssertSameOutput((once, catalogOnce), (twice, catalogTwice));
    }

    private static (IReadOnlyList<(string FileName, string Source)> Files, string CatalogText)
        CompileSample(string poly) {
        var (session, domain, analysis) = AnalyzeSample(poly);
        var files = session.Emit(domain, analysis.RequireClean());
        return (files, CatalogText(session));
    }

    internal static (DomainSession Session, Domain Domain, AnalysisResult Analysis)
        AnalyzeSampleFile(string relativePath) {
        var poly = File.ReadAllText(Path.Combine(FindRepoRoot(), relativePath));
        return AnalyzeSample(poly);
    }

    private static (DomainSession Session, Domain Domain, AnalysisResult Analysis)
        AnalyzeSample(string poly) {
        var session = DomainSession.ForSource(poly, Seed, Catalog);
        var changes = DomainCompilation.WithSeed(new PolyDslParser(poly, session).Parse(), Seed);
        var outcome = new DomainEvolution(new Domain("_", [])).ApplyAndAnalyze(changes, session: session);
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

    private static async Task AssertSameOutput(
        (IReadOnlyList<(string FileName, string Source)> Files, string CatalogText) left,
        (IReadOnlyList<(string FileName, string Source)> Files, string CatalogText) right) {
        await Assert.That(string.Join("\n", left.Files.Select(f => f.FileName)))
            .IsEqualTo(string.Join("\n", right.Files.Select(f => f.FileName)));
        for (var i = 0; i < left.Files.Count; i++)
            await Assert.That(Normalize(left.Files[i].Source)).IsEqualTo(Normalize(right.Files[i].Source));
        await Assert.That(Normalize(left.CatalogText)).IsEqualTo(Normalize(right.CatalogText));
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n");

    private static string GoldenRoot() =>
        Path.Combine(FindRepoRoot(), "Poly.Tests", "DomainModeling", "Compile", "EmitGolden");

    private static string FindRepoRoot() {
        var dir = AppContext.BaseDirectory;
        while (dir is not null) {
            if (File.Exists(Path.Combine(dir, "Poly.sln"))
                || File.Exists(Path.Combine(dir, "docs/CORE.md")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException("Could not find repo root from " + AppContext.BaseDirectory);
    }
}