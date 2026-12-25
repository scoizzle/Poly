using System.Text.Json.Nodes;

using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.Extensions.Ingestion;
using Poly.Hosting;

namespace Poly.Tests.Hosting;

public class PackageCheckTests {
    private static (int Exit, string Out, string Err) Run(string[] args, string? stdin = null) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(args, stdin is null ? TextReader.Null : new StringReader(stdin), stdin is not null, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string Write(string dir, string name, string text) {
        var path = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static JsonArray DiagnosticsArray(string json) =>
        JsonNode.Parse(json)!.AsObject()["diagnostics"]!.AsArray();

    private static List<CompileDiagnostic> Diagnostics(string json) =>
        [.. DiagnosticsArray(json).Select(node => DiagnosticFormat.FromJson(node!))];

    [Test]
    public async Task CSharp_PackageDiagnostics_TextAndJson() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "a.cs", "class C { void M() { try { } catch { } } }");

        var jsonRun = Run(["check", dir, "--format", "json"]);
        var diagnostics = Diagnostics(jsonRun.Out);

        await Assert.That(jsonRun.Exit).IsEqualTo(0);
        await Assert.That(jsonRun.Err).IsEmpty();
        var diagnostic = diagnostics.Single(static d => d.Code == "FLP0001");
        await Assert.That((diagnostic.File, diagnostic.Severity, diagnostic.Path, diagnostic.Placed))
            .IsEqualTo((path, "warning", "C.M()", true));
        await Assert.That((diagnostic.Line, diagnostic.Column)).IsEqualTo((1, 36));

        var textRun = Run(["check", dir]);
        await Assert.That(textRun.Exit).IsEqualTo(0);
        await Assert.That(textRun.Out).Contains("a.cs:1:36: warning FLP0001: ");
        await Assert.That(Run(["check", dir, "--warn-as-error"]).Exit).IsEqualTo(1);
    }

    [Test]
    public async Task CSharp_Hint_IsHiddenByDefaultAndShownAtHintVerbosity() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "a.cs", "class C { void M() { try { } catch (System.InvalidOperationException) { System.Console.WriteLine(\"x\"); } } }");

        await Assert.That(Run(["check", dir]).Out).DoesNotContain("FLP0001");
        await Assert.That(Run(["check", dir, "--verbosity", "hint"]).Out).Contains("FLP0001");
        await Assert.That(Run(["check", dir, "--format", "json"]).Out).Contains("FLP0001");
    }

    [Test]
    public async Task PlSql_PackageDiagnostics_JsonAndTextVerbosity() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "a.prc", "CREATE PROCEDURE p IS v_num NUMBER := '42'; BEGIN NULL; END;\n/\n");

        var jsonRun = Run(["check", path, "--format", "json"]);
        var diagnostics = Diagnostics(jsonRun.Out);

        await Assert.That(jsonRun.Exit).IsEqualTo(0);
        var diagnostic = diagnostics.Single(static d => d.Code == "CNV0001");
        await Assert.That((diagnostic.File, diagnostic.Severity, diagnostic.Placed))
            .IsEqualTo((path, "information", true));
        await Assert.That(Run(["check", Path.Combine(dir, "a.prc")]).Out).DoesNotContain("CNV0001");
        var info = Run(["check", Path.Combine(dir, "a.prc"), "--verbosity", "info"]).Out;
        await Assert.That(info).Contains("a.prc:1:39: information CNV0001: ");
    }

    [Test]
    public async Task PinnedFixture_ReportsFailureAndCoverageEntries_WithWarnAsError() {
        var fixture = Path.Combine(HostingTestSupport.RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/csharp/Polly/DisposeHelper.cs.txt");
        var dir = HostingTestSupport.TempDir();
        var path = Path.Combine(dir, "DisposeHelper.cs");
        await File.WriteAllTextAsync(path, await File.ReadAllTextAsync(fixture));

        var jsonRun = Run(["check", path, "--format", "json"]);
        var diagnostics = Diagnostics(jsonRun.Out);

        await Assert.That(jsonRun.Exit).IsEqualTo(0);
        var failure = diagnostics.Single(static d => d.Code == "FLP0001");
        await Assert.That((failure.Severity, failure.Line, failure.Path)).IsEqualTo(("warning", 36, "Polly.Utils.DisposeHelper.TryDisposeSafeAsync<T>(T, bool)"));
        await Assert.That(diagnostics.Any(static d => d.Code == "PKG0002" && d.Severity == "warning")).IsTrue();
        await Assert.That(diagnostics.Any(static d => d.Code == "PKG0003" && d.Severity == "information")).IsTrue();
        await Assert.That(Run(["check", path, "--warn-as-error"]).Exit).IsEqualTo(1);
        await Assert.That(Run(["check", path, "--format", "json", "--warn-as-error"]).Exit).IsEqualTo(1);
    }

    [Test]
    public async Task DocumentNotRead_ProjectsToAnErrorDiagnostic() {
        var diagnostic = PackageCheck.FromCoverage(new CoverageLedgerEntry(
            CoverageEntryKind.DocumentNotRead, "document", "not-found", "a.cs"), "and.cs");

        await Assert.That((diagnostic.File, diagnostic.Severity, diagnostic.Code, diagnostic.Path))
            .IsEqualTo(("a.cs", "error", "PKG0001", "document"));
        await Assert.That(diagnostic.Message).Contains("document").And.Contains("not-found");
    }

    [Test]
    public async Task TwoPackages_WithSameRelativeDocument_HaveDistinctResolvablePaths() {
        var firstDir = HostingTestSupport.TempDir();
        var secondDir = HostingTestSupport.TempDir();
        var first = Write(firstDir, "a.cs", "class C { void M() { try { } catch { } } }");
        var second = Write(secondDir, "a.cs", "class D { void N() { try { } catch { } } }");

        var run = Run(["check", firstDir, secondDir, "--format", "json"]);
        var diagnostics = Diagnostics(run.Out).Where(static d => d.Code == "FLP0001").ToList();

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        await Assert.That(diagnostics.Count).IsEqualTo(2);
        await Assert.That(diagnostics.Select(static d => d.File).ToHashSet()).IsEquivalentTo(new[] { first, second });
        await Assert.That(diagnostics.All(static d => Path.IsPathFullyQualified(d.File) && File.Exists(d.File))).IsTrue();
    }

    [Test]
    public async Task CheckFailure_IsAClearPositionedError() {
        var diagnostic = PackageCheck.FromFailure("a.cs", new ArgumentException("refused"));

        await Assert.That((diagnostic.File, diagnostic.Line, diagnostic.Column, diagnostic.Severity, diagnostic.Code, diagnostic.Placed))
            .IsEqualTo(("a.cs", 1, 1, "error", PackageCheck.CheckFailedCode, false));
        await Assert.That(diagnostic.Message).Contains("refused");
    }

    [Test]
    public async Task DotPolyDirectory_KeepsDotPolyBehavior_EvenWithSourceFiles() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "orders.poly", HostingTestSupport.Orders);
        Write(dir, "a.cs", "class C { void M() { try { } catch { } } }");

        var run = Run(["check", dir]);

        await Assert.That(run.Exit).IsEqualTo(0);
        await Assert.That(run.Out).DoesNotContain("FLP0001");
        await Assert.That(run.Out).DoesNotContain("PKG");
    }

    [Test]
    public async Task MixedDotPolyAndSource_IsAnInputError() {
        var dir = HostingTestSupport.TempDir();
        var poly = Write(dir, "orders.poly", HostingTestSupport.Orders);
        var source = Write(dir, "a.cs", "class C { }");

        foreach (var args in (string[][])[["check", poly, source], ["check", source, poly]]) {
            var run = Run(args);
            await Assert.That(run.Exit).IsEqualTo(1);
            await Assert.That(run.Out).IsEmpty();
            await Assert.That(run.Err).StartsWith("poly: ");
        }
    }

    [Test]
    public async Task SourceOptions_SelectLanguageAndSchema_AndMixedDirectoryIsInputError() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "s.sql", "CREATE TABLE t (n NUMBER);\n");
        Write(dir, "a.sql", "CREATE PROCEDURE p IS v NUMBER; w VARCHAR2(5); BEGIN w := v; END;\n/\n");

        var run = Run(["check", Path.Combine(dir, "a.sql"), "--lang", "plsql", "--schema", Path.Combine(dir, "s.sql"), "--format", "json"]);
        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err);
        await Assert.That(run.Out).Contains("CNV0001");
        await Assert.That(Run(["check", Path.Combine(dir, "a.sql")]).Out).DoesNotContain("CNV0001"); // .sql without --lang plsql stays .poly

        var mixed = HostingTestSupport.TempDir();
        Write(mixed, "a.cs", "class C { }");
        Write(mixed, "a.pkb", "CREATE OR REPLACE PACKAGE BODY p IS END p;\n/\n");
        var bad = Run(["check", mixed]);
        await Assert.That(bad.Exit).IsEqualTo(1);
        await Assert.That(bad.Out).IsEmpty();
        await Assert.That(bad.Err).StartsWith("poly: ");
    }
}
