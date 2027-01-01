using System.Text.Json.Nodes;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary><c>poly analyze</c> as a built command on the pinned public C# and PL/SQL fixtures.</summary>
[ParallelLimiter<ChildProcessTestLimit>]
public class PolyAnalyzeProcessTests {
    private static Task<ProcessResult> Analyze(params string[] args) =>
        PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, ["analyze", .. args]));

    private static string Fixture(string relative) =>
        Path.Combine(HostingTestSupport.RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources", relative);

    [Test]
    public async Task PinnedCSharp_DisposeHelper_ReportsSwallowedFailureAndIsPartial() {
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "DisposeHelper.cs"),
            await File.ReadAllTextAsync(Fixture("csharp/Polly/DisposeHelper.cs.txt")));

        var run = await Analyze(directory, "--json");

        await Assert.That(run.ExitCode).IsEqualTo(3).Because(run.Stderr);
        var json = JsonNode.Parse(run.Stdout)!;
        var failure = json["findings"]!.AsArray().Single(static finding => (string)finding!["factKind"]! == "failure-path")!;
        await Assert.That((string)failure["kind"]!).IsEqualTo("SwallowedFailure");
        await Assert.That((string)failure["site"]!).IsEqualTo("csharp.catch.empty");
        await Assert.That((string)failure["severity"]!).IsEqualTo("warning");
        await Assert.That((string)failure["code"]!).IsEqualTo("FLP0001");
        await Assert.That((string)failure["member"]!).IsEqualTo("Polly.Utils.DisposeHelper.TryDisposeSafeAsync<T>(T, bool)");
        await Assert.That((int)failure["line"]!).IsEqualTo(36);
        await Assert.That(json["diagnostics"]!.AsArray().Count).IsEqualTo(json["findings"]!.AsArray().Count);
        await Assert.That((bool)json["coverage"]!["complete"]!).IsFalse();
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Count).IsGreaterThan(0);
    }

    [Test]
    public async Task PinnedPlSql_Logger_ReportsConversionFindingsAndIsPartial() {
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "logger.pkb"),
            await File.ReadAllTextAsync(Fixture("plsql/Logger/logger.pkb.txt")));
        await File.WriteAllTextAsync(Path.Combine(directory, "logger.pks"),
            await File.ReadAllTextAsync(Fixture("plsql/Logger/logger.pks.txt")));

        var run = await Analyze(directory, "--json");

        await Assert.That(run.ExitCode).IsEqualTo(3).Because(run.Stderr);
        var json = JsonNode.Parse(run.Stdout)!;
        var findings = json["findings"]!.AsArray();
        await Assert.That(findings.Count).IsGreaterThan(0);
        var conversions = findings.Where(static finding => (string)finding!["factKind"]! == "conversion").ToArray();
        await Assert.That(conversions.Length).IsEqualTo(2);
        await Assert.That(conversions.All(static finding => (string)finding!["code"]! == "CNV0001")).IsTrue();
        var failurePaths = findings.Where(static finding => (string)finding!["factKind"]! == "failure-path").ToArray();
        await Assert.That(failurePaths.Length).IsEqualTo(3);
        await Assert.That(failurePaths.All(static finding => (string)finding!["kind"]! == "SwallowedFailure")).IsTrue();
        await Assert.That(failurePaths.Select(static finding => (string)finding!["site"]!).OrderBy(static site => site, StringComparer.Ordinal).ToArray())
            .IsEquivalentTo(new[] { "plsql.handler.empty-handler", "plsql.handler.no-reraise", "plsql.handler.no-reraise" });
        await Assert.That(json["diagnostics"]!.AsArray().Count).IsEqualTo(findings.Count);
        await Assert.That((bool)json["coverage"]!["complete"]!).IsFalse();
        await Assert.That((int)json["coverage"]!["totals"]!["documents"]!).IsEqualTo(2);
    }

    [Test]
    public async Task SyntheticBoundary_Process_JoinsProviderAndListsOnlyBoundaryFindings() {
        var root = HostingTestSupport.TempDir();
        var consumer = Path.Combine(root, "consumer");
        var provider = Path.Combine(root, "provider");
        Directory.CreateDirectory(consumer);
        Directory.CreateDirectory(provider);
        await File.WriteAllTextAsync(Path.Combine(consumer, "A.cs"), """
            namespace System.Data.Common { public class DbCommand { public string CommandText { get; set; } = ""; } }
            namespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } } }
            """);
        await File.WriteAllTextAsync(Path.Combine(provider, "pkg.pkb"), """
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC IS BEGIN NULL; EXCEPTION WHEN OTHERS THEN NULL; END;
            END PKG;
            /
            """);

        var run = await Analyze(consumer, "--provider-path", provider, "--json", "--across-boundary");

        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stderr);
        var json = JsonNode.Parse(run.Stdout)!;
        var finding = json["findings"]!.AsArray().Single()!;
        await Assert.That((string)finding["kind"]!).IsEqualTo("BoundaryReachability");
        await Assert.That((string)finding["code"]!).IsEqualTo("FLP0100");
        await Assert.That((string)finding["evidence"]!).IsEqualTo("Inferred");
        await Assert.That((string?)finding["crossing"]!["condition"]).IsNull();
        await Assert.That((string)finding["provider"]!["member"]!).IsEqualTo("PKG.PROC");
        await Assert.That(json["diagnostics"]!.AsArray().Count).IsEqualTo(1);
    }
}
