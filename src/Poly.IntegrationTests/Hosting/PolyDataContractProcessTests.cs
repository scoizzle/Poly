using System.Text.Json.Nodes;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary><c>poly analyze</c> data-contract surfaces: contract maps, cross-boundary join, filters, formats and exit codes.</summary>
[ParallelLimiter<ChildProcessTestLimit>]
public class PolyDataContractProcessTests {
    private const string Attributes = """
        namespace Demo {
            [System.AttributeUsage(System.AttributeTargets.Property)]
            public sealed class MaxLengthAttribute : System.Attribute {
                public MaxLengthAttribute(int length) { Length = length; }
                public int Length;
            }
        }
        """;

    private const string CleanConsumer = Attributes + """
        namespace Demo {
            public class Rec {
                [MaxLength(20)] public string Name { get; set; } = "";
                public long Id { get; set; }
                public int? Count { get; set; }
            }
        }
        """;

    private const string CleanSchema = """
        CREATE TABLE odpt.rec (
          id NUMBER NOT NULL,
          count NUMBER,
          name VARCHAR2(20 CHAR) NOT NULL
        );
        """;

    private const string CleanMap = """
        {"version":1,"contracts":[
          {"csharp":"Demo.Rec.Id","column":"odpt.rec.id"},
          {"csharp":"Demo.Rec.Count","column":"odpt.rec.count"},
          {"csharp":"Demo.Rec.Name","column":"odpt.rec.name"}
        ]}
        """;

    private const string MismatchConsumer = Attributes + """
        namespace Demo {
            public class Rec {
                public string Name { get; set; } = "";
                public int? Count { get; set; }
                public long Id { get; set; }
                [MaxLength(10)] public string Code { get; set; } = "";
                public float F(long x) => x;
            }
        }
        """;

    private const string MismatchSchema = """
        CREATE TABLE odpt.rec (
          id NUMBER NOT NULL,
          count NUMBER NOT NULL,
          name VARCHAR2(20),
          code VARCHAR2(20 CHAR) NOT NULL
        );
        """;

    private const string MismatchMap = """
        {"version":1,"contracts":[
          {"csharp":"Demo.Rec.Id","column":"odpt.rec.id"},
          {"csharp":"Demo.Rec.Count","column":"odpt.rec.count"},
          {"csharp":"Demo.Rec.Name","column":"odpt.rec.name"},
          {"csharp":"Demo.Rec.Code","column":"odpt.rec.code"}
        ]}
        """;

    private const string OdapterMap = """
        {"version":1,"contracts":[
          {"csharp":"Schema.Odpt.Xmpl.Package.XmplPkgExample.ITTableBigPartial.Id","column":"ODPT.ODPT_TABLE_BIG.ID"},
          {"csharp":"Schema.Odpt.Xmpl.Package.XmplPkgExample.ITTableBigPartial.ColNumber","column":"ODPT.ODPT_TABLE_BIG.COL_NUMBER"},
          {"csharp":"Schema.Odpt.Xmpl.Package.XmplPkgExample.ITTableBigPartial.ColVarchar2Max","column":"ODPT.ODPT_TABLE_BIG.COL_VARCHAR2_MAX"}
        ]}
        """;

    private static Task<ProcessResult> Analyze(params string[] args) =>
        PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, ["analyze", .. args]));

    private static string Fixture(string relative) =>
        Path.Combine(HostingTestSupport.RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources", relative);

    private static string Write(string root, string relative, string text) {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static string FixtureRoot(string source, string schema, string map) {
        var root = HostingTestSupport.TempDir();
        Write(root, "consumer/Rec.cs", source);
        Write(root, "schema.sql", schema);
        Write(root, "map.json", map);
        return root;
    }

    private static string[] ContractArgs(string root, bool includeSchema = true, bool includeContract = true) {
        var args = new List<string> { Path.Combine(root, "consumer") };
        if (includeSchema)
            args.AddRange(["--schema", Path.Combine(root, "schema.sql")]);
        if (includeContract)
            args.AddRange(["--contract", Path.Combine(root, "map.json")]);
        return [.. args];
    }

    private static string OdapterRoot() {
        var root = HostingTestSupport.TempDir();
        var consumer = Directory.CreateDirectory(Path.Combine(root, "consumer")).FullName;
        var provider = Directory.CreateDirectory(Path.Combine(root, "plsql")).FullName;
        File.Copy(Fixture("csharp/Odapter/OdptXmplPackage.cs.txt"), Path.Combine(consumer, "OdptXmplPackage.cs"));
        File.Copy(Fixture("plsql/Odapter/odpt_pkg_table_big.pks.txt"), Path.Combine(provider, "odpt_pkg_table_big.pks"));
        File.Copy(Fixture("schema/Odapter/odpt_table_big.sql.txt"), Path.Combine(root, "schema.sql"));
        Write(root, "map.json", OdapterMap);
        return root;
    }

    private static string[] OdapterArgs(string root) =>
        [Path.Combine(root, "consumer"), "--schema", Path.Combine(root, "schema.sql"),
         "--contract", Path.Combine(root, "map.json"), "--provider-path", Path.Combine(root, "plsql")];

    [Test]
    public async Task SyntheticCleanContract_ExitsZeroComplete_AndSchemaWithoutContractStillRefused() {
        var root = FixtureRoot(CleanConsumer, CleanSchema, CleanMap);

        var clean = await Analyze([.. ContractArgs(root), "--json"]);

        await Assert.That(clean.ExitCode).IsEqualTo(0).Because(clean.Stdout + clean.Stderr);
        await Assert.That(clean.Stderr).IsEmpty();
        var json = JsonNode.Parse(clean.Stdout)!;
        await Assert.That(json["findings"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(json["diagnostics"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(json["coverage"]!["complete"]!.GetValue<bool>()).IsTrue();
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Count).IsEqualTo(0);

        var refused = await Analyze(ContractArgs(root, includeSchema: true, includeContract: false));

        await Assert.That(refused.ExitCode).IsEqualTo(1);
        await Assert.That(refused.Stdout).IsEmpty();
        await Assert.That(refused.Stderr).StartsWith("poly: ");
        await Assert.That(refused.Stderr).Contains("--schema and --length-semantics are for PL/SQL.");
    }

    [Test]
    public async Task SyntheticMismatch_JsonFiltersTextSarifDiagnosticsAndExitThree() {
        var root = FixtureRoot(MismatchConsumer, MismatchSchema, MismatchMap);
        var contractArgs = ContractArgs(root);

        var run = await Analyze([.. contractArgs, "--json"]);

        await Assert.That(run.ExitCode).IsEqualTo(3).Because(run.Stderr);
        await Assert.That(run.Stderr).IsEmpty();
        var json = JsonNode.Parse(run.Stdout)!;
        await Assert.That(json["summary"]!["byFactKind"]!.ToJsonString()).IsEqualTo("""{"data-contract":3,"conversion":1}""");
        var findings = json["findings"]!.AsArray();
        var count = findings.Single(finding =>
            (string)finding!["member"]! == "Demo.Rec.Count" && (string)finding["factKind"]! == "data-contract")!;
        await Assert.That((string)count["kind"]!).IsEqualTo("NullabilityContradiction");
        await Assert.That((string)count["dimension"]!).IsEqualTo("Nullability");
        await Assert.That((string)count["site"]!).IsEqualTo("csharp.oracle");
        await Assert.That((string)count["category"]!).IsEqualTo("csharp.oracle.nullability");
        await Assert.That((string)count["severity"]!).IsEqualTo("information");
        await Assert.That((string)count["code"]!).IsEqualTo("DCT0003");
        await Assert.That((string)count["table"]!).IsEqualTo("ODPT.REC");
        await Assert.That((string)count["column"]!).IsEqualTo("COUNT");
        await Assert.That(count["local"]!["type"]!.ToJsonString())
            .IsEqualTo("""{"typeSystem":"csharp","name":"Int32","family":"Integer"}""");
        await Assert.That(count["remote"]!["type"]!.ToJsonString())
            .IsEqualTo("""{"typeSystem":"oracle","name":"NUMBER","family":"Decimal"}""");

        var code = findings.Single(finding =>
            (string)finding!["member"]! == "Demo.Rec.Code" && (string)finding["factKind"]! == "data-contract")!;
        await Assert.That((string)code["dimension"]!).IsEqualTo("LengthPrecisionScale");
        await Assert.That((string)code["kind"]!).IsEqualTo("LengthWidening");
        await Assert.That((string)code["severity"]!).IsEqualTo("hint");
        await Assert.That((string)code["code"]!).IsEqualTo("DCT0002");

        var name = findings.Single(finding =>
            (string)finding!["member"]! == "Demo.Rec.Name" && (string)finding["factKind"]! == "data-contract")!;
        await Assert.That((string)name["kind"]!).IsEqualTo("NullabilityAnnotationOnly");
        await Assert.That((string)name["severity"]!).IsEqualTo("hint");
        await Assert.That((string)name["code"]!).IsEqualTo("DCT0003");

        var diagnostics = json["diagnostics"]!.AsArray();
        await Assert.That(diagnostics.Count).IsEqualTo(findings.Count);
        for (var i = 0; i < findings.Count; i++) {
            await Assert.That((string)diagnostics[i]!["code"]!).IsEqualTo((string)findings[i]!["code"]!);
            await Assert.That((string)diagnostics[i]!["severity"]!).IsEqualTo((string)findings[i]!["severity"]!);
            await Assert.That((string)diagnostics[i]!["message"]!).IsEqualTo((string)findings[i]!["message"]!);
            await Assert.That((int)diagnostics[i]!["line"]!).IsEqualTo((int)findings[i]!["line"]!);
        }
        await Assert.That(json["coverage"]!["complete"]!.GetValue<bool>()).IsFalse();
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(entry =>
            (string)entry!["code"]! == "length-unknown")).IsTrue();

        var contractOnly = await Analyze([.. contractArgs, "--fact", "data-contract", "--json"]);
        await Assert.That(contractOnly.ExitCode).IsEqualTo(3).Because(contractOnly.Stderr);
        var contractJson = JsonNode.Parse(contractOnly.Stdout)!;
        await Assert.That(contractJson["findings"]!.AsArray().Count).IsEqualTo(3);
        await Assert.That(contractJson["findings"]!.AsArray().All(finding =>
            (string)finding!["factKind"]! == "data-contract")).IsTrue();

        var nullability = await Analyze([.. contractArgs, "--dimension", "nullability", "--json"]);
        await Assert.That(nullability.ExitCode).IsEqualTo(3).Because(nullability.Stderr);
        await Assert.That(JsonNode.Parse(nullability.Stdout)!["findings"]!.AsArray().Count).IsEqualTo(2);

        var length = await Analyze([.. contractArgs, "--dimension", "LENGTHPRECISIONSCALE", "--json"]);
        await Assert.That(JsonNode.Parse(length.Stdout)!["findings"]!.AsArray().Single()!["member"]!.GetValue<string>())
            .IsEqualTo("Demo.Rec.Code");

        var either = await Analyze([.. contractArgs, "--dimension", "Nullability", "--dimension", "LengthPrecisionScale", "--json"]);
        await Assert.That(JsonNode.Parse(either.Stdout)!["findings"]!.AsArray().Count).IsEqualTo(3);

        var widened = await Analyze([.. contractArgs, "--kind", "LengthWidening", "--json"]);
        await Assert.That(JsonNode.Parse(widened.Stdout)!["findings"]!.AsArray().Single()!["member"]!.GetValue<string>())
            .IsEqualTo("Demo.Rec.Code");

        foreach (var table in (string[])["odpt.rec", "REC", "Odpt.Rec"]) {
            var byTable = await Analyze([.. contractArgs, "--table", table, "--json"]);
            await Assert.That(byTable.ExitCode).IsEqualTo(3).Because(table);
            await Assert.That(JsonNode.Parse(byTable.Stdout)!["findings"]!.AsArray().Count).IsEqualTo(3).Because(table);
        }

        var column = await Analyze([.. contractArgs, "--column", "cOdE", "--json"]);
        await Assert.That(JsonNode.Parse(column.Stdout)!["findings"]!.AsArray().Single()!["member"]!.GetValue<string>())
            .IsEqualTo("Demo.Rec.Code");

        var combined = await Analyze([.. contractArgs, "--table", "ODPT.REC", "--column", "NAME", "--dimension", "Nullability", "--json"]);
        await Assert.That(JsonNode.Parse(combined.Stdout)!["findings"]!.AsArray().Single()!["member"]!.GetValue<string>())
            .IsEqualTo("Demo.Rec.Name");

        var mixed = await Analyze([.. contractArgs, "--dimension", "Nullability", "--fact", "conversion", "--json"]);
        await Assert.That(JsonNode.Parse(mixed.Stdout)!["findings"]!.AsArray().Count).IsEqualTo(0);

        var unknown = await Analyze([.. contractArgs, "--dimension", "sideways", "--json"]);
        await Assert.That(unknown.ExitCode).IsEqualTo(1);
        await Assert.That(unknown.Stdout).IsEmpty();
        await Assert.That(unknown.Stderr).Contains("Unknown value 'sideways'");

        var text = await Analyze(contractArgs);
        await Assert.That(text.ExitCode).IsEqualTo(3).Because(text.Stderr);
        await Assert.That(text.Stderr).IsEmpty();
        await Assert.That(text.Stdout).Contains("dimension=Nullability table=ODPT.REC column=COUNT local[role=Property identity=Demo.Rec.Count");
        await Assert.That(text.Stdout).Contains("Findings: 4 matched, 4 found");
        await Assert.That(text.Stdout).Contains("By fact kind:\n  3  data-contract\n  1  conversion");

        var sarifRun = await Analyze([.. contractArgs, "--format", "sarif"]);
        await Assert.That(sarifRun.ExitCode).IsEqualTo(3).Because(sarifRun.Stderr);
        await Assert.That(sarifRun.Stderr).IsEmpty();
        var sarif = JsonNode.Parse(sarifRun.Stdout)!;
        var runObject = sarif["runs"]!.AsArray().Single()!;
        var rules = runObject["tool"]!["driver"]!["rules"]!.AsArray().Select(static rule => (string)rule!["id"]!).ToList();
        await Assert.That(rules).IsEquivalentTo(["CNV0001", "DCT0002", "DCT0003"]);
        var results = runObject["results"]!.AsArray();
        await Assert.That(results.Count).IsEqualTo(findings.Count);
        var contractResults = results.Where(static result =>
            ((string)result!["ruleId"]!).StartsWith("DCT", StringComparison.Ordinal)).ToList();
        await Assert.That(contractResults.Count).IsEqualTo(3);
        await Assert.That(contractResults.All(static result => (string)result!["level"]! == "note")).IsTrue();
        var countResult = contractResults.Single(result =>
            result!["message"]!["text"]!.GetValue<string>().Contains("Demo.Rec.Count", StringComparison.Ordinal));
        await Assert.That((string)countResult!["ruleId"]!).IsEqualTo("DCT0003");
        await Assert.That((string)countResult["partialFingerprints"]!["findingId/v1"]!)
            .IsEqualTo((string)count["id"]!);
        await Assert.That((string)countResult["properties"]!["factKind"]!).IsEqualTo("data-contract");
        await Assert.That((string)countResult["properties"]!["dimension"]!).IsEqualTo("Nullability");
        await Assert.That((string)countResult["properties"]!["table"]!).IsEqualTo("ODPT.REC");
        await Assert.That((string)countResult["properties"]!["column"]!).IsEqualTo("COUNT");
        await Assert.That((string)countResult["properties"]!["category"]!).IsEqualTo("csharp.oracle.nullability");
        var notifications = runObject["invocations"]![0]!["toolExecutionNotifications"]!.AsArray();
        await Assert.That(notifications.Count).IsEqualTo(1);
        await Assert.That((string)notifications[0]!["descriptor"]!["id"]!).IsEqualTo("length-unknown");
    }

    [Test]
    public async Task ContractMapRefusals_ExitOneWithoutOutput() {
        var root = FixtureRoot(MismatchConsumer, MismatchSchema, MismatchMap);
        var consumer = Path.Combine(root, "consumer");
        var schema = Path.Combine(root, "schema.sql");
        var bad = Write(root, "bad.json", "not json");

        var malformed = await Analyze(consumer, "--schema", schema, "--contract", bad, "--json");
        await Assert.That(malformed.ExitCode).IsEqualTo(1);
        await Assert.That(malformed.Stdout).IsEmpty();
        await Assert.That(malformed.Stderr).StartsWith("poly: ");
        await Assert.That(malformed.Stderr).Contains("data-contract map");
        await Assert.That(malformed.Stderr).DoesNotContain(root);

        Write(root, "bad.json", """{"version":1,"contracts":[{"csharp":"Demo.Rec.Missing","column":"odpt.rec.id"}]}""");
        var unknown = await Analyze(consumer, "--schema", schema, "--contract", bad, "--json");
        await Assert.That(unknown.ExitCode).IsEqualTo(1);
        await Assert.That(unknown.Stdout).IsEmpty();
        await Assert.That(unknown.Stderr).Contains("unknown C# property");
        await Assert.That(unknown.Stderr).DoesNotContain(root);

        var blank = await Analyze(consumer, "--contract", "", "--json");
        await Assert.That(blank.ExitCode).IsEqualTo(1);
        await Assert.That(blank.Stdout).IsEmpty();
        await Assert.That(blank.Stderr).Contains("--contract needs a file path.");
    }

    [Test]
    public async Task ExistingConversionAndFailureFindings_AreUnchangedWithoutContractMap() {
        var root = HostingTestSupport.TempDir();
        Write(root, "C.cs", """
            namespace Demo {
                public class C {
                    public float F(long x) => x;
                    public void M() {
                        try { throw new System.Exception(); }
                        catch (System.Exception) { }
                    }
                }
            }
            """);

        var run = await Analyze(root, "--json");

        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stderr);
        await Assert.That(run.Stderr).IsEmpty();
        var json = JsonNode.Parse(run.Stdout)!;
        var findings = json["findings"]!.AsArray();
        await Assert.That(findings.Count).IsEqualTo(2);
        await Assert.That(findings.Any(static finding =>
            (string)finding!["factKind"]! == "data-contract")).IsFalse();
        await Assert.That(findings.Single(static finding => (string)finding!["factKind"]! == "conversion")!["code"]!.GetValue<string>())
            .IsEqualTo("CNV0001");
        await Assert.That(findings.Single(static finding => (string)finding!["factKind"]! == "failure-path")!["code"]!.GetValue<string>())
            .IsEqualTo("FLP0001");
        await Assert.That(json["coverage"]!["complete"]!.GetValue<bool>()).IsTrue();
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(static entry =>
            ((string)entry!["construct"]!).StartsWith("contract-", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task TwoDifferentRoots_ProduceIdenticalIdsOrderAndFindings() {
        var root = FixtureRoot(MismatchConsumer, MismatchSchema, MismatchMap);
        var other = FixtureRoot(MismatchConsumer, MismatchSchema, MismatchMap);
        var contractArgs = ContractArgs(root);
        var otherArgs = ContractArgs(other);

        async Task AssertSame(string[] extra) {
            var first = await Analyze([.. contractArgs, .. extra]);
            var second = await Analyze([.. otherArgs, .. extra]);
            await Assert.That(first.ExitCode).IsEqualTo(3).Because(first.Stderr);
            await Assert.That(second.ExitCode).IsEqualTo(3).Because(second.Stderr);
            await Assert.That(second.Stdout.Replace(other, "ROOT", StringComparison.Ordinal))
                .IsEqualTo(first.Stdout.Replace(root, "ROOT", StringComparison.Ordinal));
        }

        await AssertSame(["--json"]);
        await AssertSame(["--format", "sarif"]);
        await AssertSame([]);

        var firstJson = JsonNode.Parse((await Analyze([.. contractArgs, "--json"])).Stdout)!;
        var secondJson = JsonNode.Parse((await Analyze([.. otherArgs, "--json"])).Stdout)!;
        var firstIds = firstJson["findings"]!.AsArray().Select(static finding => (string)finding!["id"]!).ToList();
        var secondIds = secondJson["findings"]!.AsArray().Select(static finding => (string)finding!["id"]!).ToList();
        await Assert.That(firstIds.Count).IsEqualTo(4);
        await Assert.That(secondIds.SequenceEqual(firstIds)).IsTrue();
    }

    [Test]
    public async Task ExplicitPlSqlDeclarationAgainstMappedColumn_EmitsDct0004AnchoredAtConsumerProperty() {
        var root = HostingTestSupport.TempDir();
        Write(root, "consumer/Rec.cs", """
            namespace Demo {
                public class Rec {
                    public string Name { get; set; } = "";
                }
            }
            """);
        Write(root, "schema.sql", """
            CREATE TABLE odpt.rec (
              name VARCHAR2(20) NOT NULL,
              count NUMBER NOT NULL
            );
            """);
        Write(root, "map.json", """
            {"version":1,"contracts":[
              {"csharp":"Demo.Rec.Name","column":"odpt.rec.name","plsql":["PKG.PROC.V"]}
            ]}
            """);
        Write(root, "provider/pkg.pkb", """
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC IS
                v odpt.rec.count%TYPE;
              BEGIN
                NULL;
              END;
            END PKG;
            /
            """);
        var args = new List<string> {
            Path.Combine(root, "consumer"), "--schema", Path.Combine(root, "schema.sql"),
            "--contract", Path.Combine(root, "map.json"),
            "--provider-path", Path.Combine(root, "provider"),
        };

        var run = await Analyze([.. args, "--dimension", "PercentType", "--json"]);

        await Assert.That(run.ExitCode).IsEqualTo(3).Because(run.Stderr);
        await Assert.That(run.Stderr).IsEmpty();
        var json = JsonNode.Parse(run.Stdout)!;
        var finding = json["findings"]!.AsArray().Single()!;
        await Assert.That((string)finding["factKind"]!).IsEqualTo("data-contract");
        await Assert.That((string)finding["dimension"]!).IsEqualTo("PercentType");
        await Assert.That((string)finding["kind"]!).IsEqualTo("PercentTypeMismatch");
        await Assert.That((string)finding["code"]!).IsEqualTo("DCT0004");
        await Assert.That((string)finding["site"]!).IsEqualTo("plsql.oracle");
        await Assert.That((string)finding["category"]!).IsEqualTo("plsql.oracle.percent-type");
        await Assert.That((string)finding["severity"]!).IsEqualTo("information");
        await Assert.That((string)finding["file"]!).IsEqualTo("Rec.cs");
        await Assert.That((string)finding["member"]!).IsEqualTo("Demo.Rec.Name");
        await Assert.That((string)finding["local"]!["identity"]!).IsEqualTo("PKG.PROC.V");
        await Assert.That((string)finding["remote"]!["identity"]!).IsEqualTo("ODPT.REC.NAME");
        await Assert.That((string)finding["provider"]!["identity"]!).IsEqualTo("PKG.PROC.V");
        await Assert.That((string)finding["provider"]!["language"]!).IsEqualTo("plsql");
        await Assert.That((string)finding["provider"]!["packageId"]!).IsEqualTo("provider");
        await Assert.That((string)finding["counterpart"]!["identity"]!).IsEqualTo("PKG.PROC.V");

        var sarifRun = await Analyze([.. args, "--dimension", "PercentType", "--format", "sarif"]);
        await Assert.That(sarifRun.ExitCode).IsEqualTo(3).Because(sarifRun.Stderr);
        await Assert.That(sarifRun.Stderr).IsEmpty();
        var sarif = JsonNode.Parse(sarifRun.Stdout)!;
        var runObject = sarif["runs"]![0]!;
        var rootUri = new Uri((string)runObject["originalUriBaseIds"]!["SRCROOT"]!["uri"]!);
        var consumerRoot = Path.GetFullPath(Path.Combine(root, "consumer"));
        var results = runObject["results"]!.AsArray();
        await Assert.That(results.Count).IsEqualTo(1);
        foreach (var result in results) {
            foreach (var location in result!["locations"]!.AsArray()) {
                var artifact = location!["physicalLocation"]!["artifactLocation"]!;
                await Assert.That((string)artifact["uriBaseId"]!).IsEqualTo("SRCROOT");
                await Assert.That((string)artifact["uri"]!).IsEqualTo("Rec.cs");
                var resolved = Path.GetFullPath(new Uri(rootUri, (string)artifact["uri"]!).LocalPath);
                await Assert.That(resolved.StartsWith(consumerRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    .IsTrue();
                await Assert.That((string)artifact["uri"]!).DoesNotContain("pkg.pkb");
            }
        }
    }

    [Test]
    public async Task PinnedOdapterFixture_ReportsExpectedContractFindingCoverageAndIsStableAcrossRoots() {
        var root = OdapterRoot();
        var run = await Analyze([.. OdapterArgs(root), "--fact", "data-contract", "--json"]);

        await Assert.That(run.ExitCode).IsEqualTo(3).Because(run.Stderr);
        await Assert.That(run.Stderr).IsEmpty();
        var json = JsonNode.Parse(run.Stdout)!;
        var findings = json["findings"]!.AsArray();
        await Assert.That(findings.Count).IsEqualTo(1);
        var finding = findings.Single()!;
        await Assert.That((string)finding["factKind"]!).IsEqualTo("data-contract");
        await Assert.That((string)finding["member"]!)
            .IsEqualTo("Schema.Odpt.Xmpl.Package.XmplPkgExample.ITTableBigPartial.Id");
        await Assert.That((string)finding["kind"]!).IsEqualTo("NullabilityContradiction");
        await Assert.That((string)finding["dimension"]!).IsEqualTo("Nullability");
        await Assert.That((string)finding["severity"]!).IsEqualTo("information");
        await Assert.That((string)finding["code"]!).IsEqualTo("DCT0003");
        await Assert.That((string)finding["site"]!).IsEqualTo("csharp.oracle");
        await Assert.That((string)finding["category"]!).IsEqualTo("csharp.oracle.nullability");
        await Assert.That((string)finding["table"]!).IsEqualTo("ODPT.ODPT_TABLE_BIG");
        await Assert.That((string)finding["column"]!).IsEqualTo("ID");
        await Assert.That(finding["local"]!["type"]!.ToJsonString())
            .IsEqualTo("""{"typeSystem":"csharp","name":"Int64","family":"Integer"}""");
        await Assert.That((string)finding["local"]!["nullability"]!).IsEqualTo("Nullable");
        await Assert.That(finding["remote"]!["type"]!.ToJsonString())
            .IsEqualTo("""{"typeSystem":"oracle","name":"NUMBER","family":"Decimal"}""");
        await Assert.That((string)finding["remote"]!["nullability"]!).IsEqualTo("NotNull");
        await Assert.That((string)finding["remote"]!["column"]!["owner"]!).IsEqualTo("ODPT");
        await Assert.That((string)finding["remote"]!["column"]!["table"]!).IsEqualTo("ODPT_TABLE_BIG");
        await Assert.That((string)finding["remote"]!["column"]!["column"]!).IsEqualTo("ID");

        var diagnostics = json["diagnostics"]!.AsArray();
        await Assert.That(diagnostics.Count).IsEqualTo(findings.Count);
        var diagnostic = diagnostics.Single()!;
        await Assert.That((string)diagnostic["code"]!).IsEqualTo("DCT0003");
        await Assert.That((string)diagnostic["severity"]!).IsEqualTo("information");
        await Assert.That((string)diagnostic["message"]!).IsEqualTo((string)finding["message"]!);
        await Assert.That((string)diagnostic["file"]!).IsEqualTo("OdptXmplPackage.cs");
        await Assert.That((int)diagnostic["line"]!).IsEqualTo(30);
        await Assert.That((int)diagnostic["column"]!).IsEqualTo(13);

        await Assert.That(findings.Any(static item =>
            (string)item!["dimension"]! == "PercentType" || ((string)item["kind"]!).Contains("PercentType", StringComparison.Ordinal)))
            .IsFalse();
        await Assert.That(findings.Any(static item =>
            ((string)item!["member"]!).EndsWith(".ColNumber", StringComparison.Ordinal))).IsFalse();
        await Assert.That(findings.Any(static item =>
            (string)item!["dimension"]! == "Type")).IsFalse();

        await Assert.That(json["coverage"]!["complete"]!.GetValue<bool>()).IsFalse();
        var entries = json["coverage"]!["entries"]!.AsArray();
        foreach (var code in (string[])["unmapped-property", "unmapped-percent-type", "length-unknown", "nullability-unknown"])
            await Assert.That(entries.Any(entry => (string)entry!["code"]! == code)).IsTrue().Because(code);
        var unmappedProperties = entries
            .Where(static entry => (string)entry!["code"]! == "unmapped-property")
            .Select(static entry => (string)entry!["member"]!)
            .ToList();
        await Assert.That(unmappedProperties).IsEquivalentTo([
            "Schema.Odpt.Xmpl.Package.XmplPkgExample.Instance",
            "Schema.Odpt.Xmpl.Package.XmplPkgExample.ITTableBigPartial.ColInteger",
            "Schema.Odpt.Xmpl.Package.XmplPkgExample.ITTableBigPartial.ColDate",
            "Schema.Odpt.Xmpl.Package.XmplPkgExample.ITTableBigPartial.ColTimestamp",
        ]);
        var unknownLength = entries.Single(entry => (string)entry!["code"]! == "length-unknown")!;
        await Assert.That((string)unknownLength["member"]!)
            .IsEqualTo("Schema.Odpt.Xmpl.Package.XmplPkgExample.ITTableBigPartial.ColVarchar2Max");
        var unknownNullability = entries.Single(entry => (string)entry!["code"]! == "nullability-unknown")!;
        await Assert.That((string)unknownNullability["member"]!)
            .IsEqualTo("Schema.Odpt.Xmpl.Package.XmplPkgExample.ITTableBigPartial.ColVarchar2Max");

        var other = OdapterRoot();
        var second = await Analyze([.. OdapterArgs(other), "--fact", "data-contract", "--json"]);
        await Assert.That(second.ExitCode).IsEqualTo(3).Because(second.Stderr);
        await Assert.That(second.Stderr).IsEmpty();
        await Assert.That(second.Stdout.Replace(other, "ROOT", StringComparison.Ordinal))
            .IsEqualTo(run.Stdout.Replace(root, "ROOT", StringComparison.Ordinal));
        var secondJson = JsonNode.Parse(second.Stdout)!;
        await Assert.That((string)secondJson["findings"]!.AsArray().Single()!["id"]!)
            .IsEqualTo((string)finding["id"]!);
    }
}
