using System.Text.Json.Nodes;

using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.PlSql;
using Poly.Hosting;
using Poly.Hosting.Analyze;
using Poly.Hosting.Conversions;
using Poly.Mcp;

namespace Poly.Tests.Hosting;

public class BoundaryCliTests {
    private static readonly AnalyzeQueries _queries = new(new RoslynCSharpFrontEnd(), new PlSqlPackageFrontEnd());

    private const string SinkTypes = """
        namespace System.Data.Common
        {
            public class DbCommand { public string CommandText { get; set; } = ""; }
        }
        """;

    private static string ConsumerPackage(string body) {
        var directory = HostingTestSupport.TempDir();
        File.WriteAllText(Path.Combine(directory, "A.cs"),
            SinkTypes + "\nnamespace Consumer { public class C { " + body + " } }");
        return directory;
    }

    private static string ProviderPackage(string name, string source) {
        var directory = HostingTestSupport.TempDir();
        File.WriteAllText(Path.Combine(directory, name), source);
        return directory;
    }

    private static string SwallowProvider() => ProviderPackage("pkg.pkb", """
        CREATE OR REPLACE PACKAGE BODY PKG IS
          PROCEDURE PROC IS
          BEGIN
            NULL;
          EXCEPTION
            WHEN OTHERS THEN NULL;
          END;
        END PKG;
        /
        """);

    private static string RaiseProvider() => ProviderPackage("pkg.pkb", """
        CREATE OR REPLACE PACKAGE PKG IS PROCEDURE PROC; END PKG;
        /
        CREATE OR REPLACE PACKAGE BODY PKG IS
          PROCEDURE PROC IS BEGIN RAISE_APPLICATION_ERROR(-20001, 'boom'); END;
        END PKG;
        /
        """);

    private static (int Exit, string Out, string Err) Run(string[] args) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(["analyze", .. args], TextReader.Null, false, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Test]
    public async Task Cli_AutomaticInference_JoinsProviderSummary_AndExcludesProviderFindings() {
        var consumer = ConsumerPackage("""public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; }""");
        var provider = SwallowProvider();
        var (exit, stdout, stderr) = Run([consumer, "--provider-path", provider, "--json"]);
        await Assert.That(stderr).IsEmpty();
        var json = JsonNode.Parse(stdout)!;
        await Assert.That(exit).IsEqualTo(json["coverage"]!["complete"]!.GetValue<bool>() ? 0 : 3);
        var findings = json["findings"]!.AsArray();
        await Assert.That(findings.All(static finding => (string)finding!["kind"]! == "BoundaryReachability")).IsTrue();
        var boundary = findings.Single(static finding => (string)finding!["code"]! == "FLP0100")!;
        await Assert.That((string)boundary["severity"]!).IsEqualTo("warning");
        await Assert.That((bool)boundary["crossing"]!["crossesCall"]!).IsTrue();
        await Assert.That((string?)boundary["crossing"]!["condition"]).IsNull();
        await Assert.That((string)boundary["evidence"]!).IsEqualTo("Inferred");
        await Assert.That((string)boundary["provider"]!["member"]!).IsEqualTo("PKG.PROC");
        await Assert.That((string)boundary["site"]!).IsEqualTo("csharp.boundary.provider-swallow");
        await Assert.That(json["diagnostics"]!.AsArray().Count).IsEqualTo(findings.Count);
        var diagnostics = json["diagnostics"]!.AsArray();
        for (var i = 0; i < findings.Count; i++) {
            await Assert.That((string)diagnostics[i]!["code"]!).IsEqualTo((string)findings[i]!["code"]!);
            await Assert.That((string)diagnostics[i]!["message"]!).IsEqualTo((string)findings[i]!["message"]!);
            await Assert.That((string)diagnostics[i]!["file"]!).IsEqualTo((string)findings[i]!["file"]!);
        }
    }

    [Test]
    public async Task Cli_DynamicCommandText_ExitsThreeWithLedgerAndNoBoundaryClaim() {
        var consumer = ConsumerPackage("""public void M(System.Data.Common.DbCommand cmd, string sql) { cmd.CommandText = sql; }""");
        var provider = SwallowProvider();
        var (exit, stdout, _) = Run([consumer, "--provider-path", provider, "--json", "--across-boundary"]);
        var json = JsonNode.Parse(stdout)!;
        await Assert.That(exit).IsEqualTo(3);
        await Assert.That(json["findings"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(json["coverage"]!["complete"]!.GetValue<bool>()).IsFalse();
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(static entry => (string)entry!["code"]! == "dynamic-text")).IsTrue();
    }

    [Test]
    public async Task Cli_AcrossBoundaryFilter_ConsumerProviderFilters_AndTextOutput() {
        var consumer = ConsumerPackage("""
            public void M(System.Data.Common.DbCommand cmd) {
                try { cmd.CommandText = "BEGIN PKG.PROC(); END;"; } catch { }
            }
            """);
        var provider = RaiseProvider();
        var all = JsonNode.Parse(Run([consumer, "--provider-path", provider, "--json"]).Out)!;
        await Assert.That(all["findings"]!.AsArray().Any(static finding => (string)finding!["kind"]! == "SwallowedFailure")).IsTrue();
        var onlyBoundary = JsonNode.Parse(Run([consumer, "--provider-path", provider, "--json", "--across-boundary"]).Out)!;
        var boundaryFindings = onlyBoundary["findings"]!.AsArray();
        await Assert.That(boundaryFindings.All(static finding => (string)finding!["kind"]! == "BoundaryReachability")).IsTrue();
        await Assert.That(boundaryFindings.Count).IsGreaterThan(0);

        var byConsumer = JsonNode.Parse(Run([consumer, "--provider-path", provider, "--json", "--across-boundary", "--consumer", "Consumer.C.M"]).Out)!;
        await Assert.That(byConsumer["findings"]!.AsArray().Count).IsEqualTo(boundaryFindings.Count);
        var noConsumer = JsonNode.Parse(Run([consumer, "--provider-path", provider, "--json", "--across-boundary", "--consumer", "Other.C"]).Out)!;
        await Assert.That(noConsumer["findings"]!.AsArray().Count).IsEqualTo(0);

        var byProvider = JsonNode.Parse(Run([consumer, "--provider-path", provider, "--json", "--across-boundary", "--provider", "PKG.PROC"]).Out)!;
        await Assert.That(byProvider["findings"]!.AsArray().Count).IsEqualTo(boundaryFindings.Count);
        var noProvider = JsonNode.Parse(Run([consumer, "--provider-path", provider, "--json", "--across-boundary", "--provider", "PKG.OTHER"]).Out)!;
        await Assert.That(noProvider["findings"]!.AsArray().Count).IsEqualTo(0);

        var (exit, text, stderr) = Run([consumer, "--provider-path", provider, "--across-boundary"]);
        await Assert.That(stderr).IsEmpty();
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(text).Contains("failure-path/BoundaryReachability");
        await Assert.That(text).Contains("Findings:");
    }

    [Test]
    public async Task Cli_BoundaryMap_AddsDeclaredEdge_RefusesMalformedAndMissingProvider_AndLedgersConflict() {
        var consumer = ConsumerPackage("""public void M(System.Data.Common.DbCommand cmd, string sql) { cmd.CommandText = sql; }""");
        var provider = ProviderPackage("pkg.pkb", """
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC IS BEGIN NULL; END;
              PROCEDURE OTHER IS BEGIN NULL; EXCEPTION WHEN OTHERS THEN NULL; END;
            END PKG;
            /
            """);
        var mapDirectory = HostingTestSupport.TempDir();
        var map = Path.Combine(mapDirectory, "map.json");
        File.WriteAllText(map, """{"version":1,"edges":[{"consumer":"Consumer.C.M","provider":"PKG.OTHER"}]}""");
        var (exit, stdout, stderr) = Run([consumer, "--provider-path", provider, "--boundary", map, "--json", "--across-boundary"]);
        await Assert.That(stderr).IsEmpty();
        await Assert.That(exit).IsEqualTo(0);
        var json = JsonNode.Parse(stdout)!;
        var finding = json["findings"]!.AsArray().Single()!;
        await Assert.That((string)finding["evidence"]!).IsEqualTo("DeclaredMap");
        await Assert.That((string)finding["site"]!).IsEqualTo("csharp.boundary.provider-swallow");
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(static entry => (string)entry!["code"]! == "dynamic-text")).IsFalse();

        File.WriteAllText(map, """{"version":1,"edges":[{"consumer":"Consumer.C.M"}]}""");
        var malformed = Run([consumer, "--provider-path", provider, "--boundary", map]);
        await Assert.That(malformed.Exit).IsEqualTo(1);
        await Assert.That(malformed.Err).Contains("boundary map");

        File.WriteAllText(map, """{"version":1,"edges":[{"provider":"PKG.MISSING"}]}""");
        var missing = Run([consumer, "--provider-path", provider, "--boundary", map]);
        await Assert.That(missing.Exit).IsEqualTo(1);

        var literal = ConsumerPackage("""public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; }""");
        File.WriteAllText(map, """{"version":1,"edges":[{"consumer":"Consumer.C.M","provider":"PKG.OTHER"}]}""");
        var conflict = JsonNode.Parse(Run([literal, "--provider-path", provider, "--boundary", map, "--json", "--across-boundary"]).Out)!;
        await Assert.That(conflict["findings"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(conflict["coverage"]!["entries"]!.AsArray().Any(static entry => (string)entry!["code"]! == "conflict")).IsTrue();
    }

    [Test]
    public async Task Cli_Sarif_BoundaryFindingCarriesProviderRelatedLocationAndFingerprint() {
        var consumer = ConsumerPackage("""public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; }""");
        var provider = SwallowProvider();
        var (exit, stdout, stderr) = Run([consumer, "--provider-path", provider, "--format", "sarif", "--across-boundary"]);
        await Assert.That(stderr).IsEmpty();
        await Assert.That(exit).IsEqualTo(0);
        var sarif = JsonNode.Parse(stdout)!;
        var result = sarif["runs"]![0]!["results"]!.AsArray().Single()!;
        await Assert.That((string)result["ruleId"]!).IsEqualTo("FLP0100");
        await Assert.That((string)result["level"]!).IsEqualTo("warning");
        await Assert.That((string)result["partialFingerprints"]!["findingId/v1"]!).IsNotEmpty();
        await Assert.That((string)result["partialFingerprints"]!["providerCallable/v1"]!).IsNotEmpty();
        await Assert.That((string)result["locations"]![0]!["logicalLocations"]![0]!["fullyQualifiedName"]!).Contains("Consumer.C.M");
        var related = result["relatedLocations"]!.AsArray();
        await Assert.That(related.Count).IsEqualTo(1);
        await Assert.That((string)related[0]!["logicalLocations"]![0]!["fullyQualifiedName"]!).IsEqualTo("PKG.PROC");
        await Assert.That((string)related[0]!["physicalLocation"]!["artifactLocation"]!["uri"]!).Contains("pkg.pkb");
        await Assert.That((string)result["properties"]!["evidence"]!).IsEqualTo("Inferred");
    }

    [Test]
    public async Task Mcp_ProviderPathsAndBoundary_AreConfinedToCodeRoot_AndReturnSameJson() {
        var root = HostingTestSupport.TempDir();
        var consumer = Path.Combine(root, "consumer");
        Directory.CreateDirectory(consumer);
        File.WriteAllText(Path.Combine(consumer, "A.cs"),
            SinkTypes + "\nnamespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = \"BEGIN PKG.PROC(); END;\"; } } }");
        var provider = Path.Combine(root, "provider");
        Directory.CreateDirectory(provider);
        File.WriteAllText(Path.Combine(provider, "pkg.pkb"), """
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC IS BEGIN NULL; EXCEPTION WHEN OTHERS THEN NULL; END;
            END PKG;
            /
            """);
        var clamp = Path.Combine(root, "map.json");
        File.WriteAllText(clamp, """{"version":1,"edges":[{"consumer":"Consumer.C.M","provider":"PKG.PROC"}]}""");

        var request = new AnalyzeRequest("consumer", null, [], null, [], [], [], [], [], [], [], false, false, null, null, null, null,
            ["provider"], "map.json", true, [], []);
        var tool = new AnalyzeTool(_queries, new CodeRoot(root));
        var page = await tool.AnswerAsync(request, default);
        var json = JsonNode.Parse(page.Json.GetRawText())!;
        var finding = json["findings"]!.AsArray().Single()!;
        await Assert.That((string)finding["kind"]!).IsEqualTo("BoundaryReachability");
        await Assert.That((string)finding["evidence"]!).IsEqualTo("DeclaredMap");

        var outside = Path.Combine(HostingTestSupport.TempDir(), "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "pkg.pkb"), "CREATE OR REPLACE PROCEDURE P IS BEGIN NULL; END; /");
        foreach (var bad in new[] {
            request with { ProviderPaths = ["../" + Path.GetFileName(outside)] },
            request with { Boundary = "../" + Path.GetFileName(outside) + "/x.json" },
        }) {
            try {
                await tool.AnswerAsync(bad, default);
                throw new InvalidOperationException("expected refusal");
            }
            catch (AnalyzeRefusedException refusal) {
                await Assert.That(refusal.ErrorCode).IsEqualTo("PATH_REFUSED");
            }
        }
        var malformedMap = Path.Combine(root, "bad.json");
        File.WriteAllText(malformedMap, "not json");
        try {
            await tool.AnswerAsync(request with { Boundary = "bad.json" }, default);
            throw new InvalidOperationException("expected refusal");
        }
        catch (AnalyzeRefusedException refusal) {
            await Assert.That(refusal.ErrorCode).IsEqualTo("INVALID_ARGUMENT");
        }
    }

    [Test]
    public async Task Cli_CallFreeLiteralSql_IsNotLedgeredAndExitsZero() {
        var consumer = ConsumerPackage("""public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "UPDATE T SET A = 1 WHERE ID = 2"; }""");
        var provider = SwallowProvider();
        var (exit, stdout, stderr) = Run([consumer, "--provider-path", provider, "--json"]);
        await Assert.That(stderr).IsEmpty();
        await Assert.That(exit).IsEqualTo(0);
        var json = JsonNode.Parse(stdout)!;
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(static entry => (string)entry!["construct"]! == "boundary-command")).IsFalse();
    }

    [Test]
    public async Task Cli_DeclaredMapOnDynamicCommandText_SuppressesDynamicLedgerAndExitsZero() {
        var consumer = ConsumerPackage("""public void M(System.Data.Common.DbCommand cmd, string sql) { cmd.CommandText = sql; }""");
        var provider = SwallowProvider();
        var mapDirectory = HostingTestSupport.TempDir();
        var map = Path.Combine(mapDirectory, "map.json");
        File.WriteAllText(map, """{"version":1,"edges":[{"consumer":"Consumer.C.M","provider":"PKG.PROC"}]}""");
        var (exit, stdout, stderr) = Run([consumer, "--provider-path", provider, "--boundary", map, "--json"]);
        await Assert.That(stderr).IsEmpty();
        await Assert.That(exit).IsEqualTo(0);
        var json = JsonNode.Parse(stdout)!;
        await Assert.That(json["findings"]!.AsArray().Any(static finding => (string)finding!["evidence"]! == "DeclaredMap")).IsTrue();
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(static entry => (string)entry!["code"]! == "dynamic-text")).IsFalse();
    }

    [Test]
    public async Task Cli_BoundaryMapOversizedOrUnreadable_IsRefusedWithoutHostPath() {
        var consumer = ConsumerPackage("""public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = "BEGIN PKG.PROC(); END;"; }""");
        var provider = SwallowProvider();
        var mapDirectory = HostingTestSupport.TempDir();
        var oversized = Path.Combine(mapDirectory, "big.json");
        File.WriteAllText(oversized, new string(' ', 1024 * 1024 + 1));
        var big = Run([consumer, "--provider-path", provider, "--boundary", oversized, "--json"]);
        await Assert.That(big.Exit).IsEqualTo(1);
        await Assert.That(big.Err).Contains("boundary map");
        await Assert.That(big.Err).DoesNotContain(oversized);

        var missing = Run([consumer, "--provider-path", provider, "--boundary", Path.Combine(mapDirectory, "missing.json"), "--json"]);
        await Assert.That(missing.Exit).IsEqualTo(1);
        await Assert.That(missing.Err).Contains("boundary map");
        await Assert.That(missing.Err).DoesNotContain(mapDirectory);
    }

    [Test]
    public async Task Mcp_BoundaryMapUnreadableOrOversized_RefusesWithoutHostPath() {
        var root = HostingTestSupport.TempDir();
        var consumer = Path.Combine(root, "consumer");
        Directory.CreateDirectory(consumer);
        File.WriteAllText(Path.Combine(consumer, "A.cs"),
            SinkTypes + "\nnamespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = \"BEGIN PKG.PROC(); END;\"; } } }");
        var provider = Path.Combine(root, "provider");
        Directory.CreateDirectory(provider);
        File.WriteAllText(Path.Combine(provider, "pkg.pkb"), """
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC IS BEGIN NULL; EXCEPTION WHEN OTHERS THEN NULL; END;
            END PKG;
            /
            """);
        File.WriteAllText(Path.Combine(root, "big.json"), new string(' ', 1024 * 1024 + 1));
        var request = new AnalyzeRequest("consumer", null, [], null, [], [], [], [], [], [], [], false, false, null, null, null, null,
            ["provider"], "consumer", false, [], []);
        var tool = new AnalyzeTool(_queries, new CodeRoot(root));
        foreach (var boundary in new[] { "big.json", "consumer", "missing.json" }) {
            try {
                await tool.AnswerAsync(request with { Boundary = boundary }, default);
                throw new InvalidOperationException("expected refusal");
            }
            catch (AnalyzeRefusedException refusal) {
                await Assert.That(refusal.ErrorCode).IsEqualTo("INVALID_ARGUMENT").Because(boundary);
                await Assert.That(refusal.Message).DoesNotContain(root).Because(boundary);
                await Assert.That(refusal.Message).Contains("boundary map").Because(boundary);
            }
        }
    }

    [Test]
    public async Task Mcp_Pages_WithBoundaryOptions_KeepCoverageAndDiagnosticsConsistent() {
        var root = HostingTestSupport.TempDir();
        var consumer = Path.Combine(root, "consumer");
        Directory.CreateDirectory(consumer);
        File.WriteAllText(Path.Combine(consumer, "A.cs"),
            SinkTypes + "\nnamespace Consumer { public class C { public void M(System.Data.Common.DbCommand cmd) { cmd.CommandText = \"BEGIN PKG.PROC(); END;\"; } } }");
        var provider = Path.Combine(root, "provider");
        Directory.CreateDirectory(provider);
        File.WriteAllText(Path.Combine(provider, "pkg.pkb"), """
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC IS BEGIN NULL; EXCEPTION WHEN OTHERS THEN COMMIT; END;
            END PKG;
            /
            """);
        var request = new AnalyzeRequest("consumer", null, [], null, [], [], [], [], [], [], [], false, false, null, null, 1, null,
            ["provider"], null, false, [], []);
        var tool = new AnalyzeTool(_queries, new CodeRoot(root));
        var page = await tool.AnswerAsync(request, default);
        var json = JsonNode.Parse(page.Json.GetRawText())!;
        await Assert.That(json["diagnostics"]!.AsArray().Count).IsEqualTo(json["findings"]!.AsArray().Count);
        await Assert.That((int)json["page"]!["count"]!).IsEqualTo(1);
    }
}
