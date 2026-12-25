using System.Text.Json.Nodes;

using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Hosting;
using Poly.Hosting.Analyze;
using Poly.Hosting.Lsp;
using Poly.Interpretation.Contracts;

using AnalysisFinding = Poly.Extensions.Ingestion.AnalysisFinding;

using static Poly.Tests.Ingestion.DataContractFixtures;

namespace Poly.Tests.Hosting;

public class DataContractCliTests {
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

    private const string ProviderFixtureMap = """
        {"version":1,"contracts":[{"csharp":"Demo.Rec.Bad","plsql":["PKG.PROC.V"]}]}
        """;

    private const string ProviderSource = """
        CREATE OR REPLACE PACKAGE BODY PKG IS
          PROCEDURE PROC IS
            v odpt.rec.id%TYPE;
          BEGIN
            NULL;
          END;
        END PKG;
        /
        """;

    private static string Write(string root, string relative, string text) {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Fixture(string source, string schema, string map, string? provider = null) {
        var root = HostingTestSupport.TempDir();
        Write(root, "consumer/Rec.cs", source);
        Write(root, "schema.sql", schema);
        Write(root, "map.json", map);
        if (provider is not null)
            Write(root, "provider/pkg.pkb", provider);
        return root;
    }

    private static (int Exit, string Out, string Err) Run(params string[] args) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(["analyze", .. args], TextReader.Null, false, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string[] ContractArgs(string root, bool includeSchema = true, bool includeContract = true) {
        var args = new List<string> { Path.Combine(root, "consumer") };
        if (includeSchema)
            args.AddRange(["--schema", Path.Combine(root, "schema.sql")]);
        if (includeContract)
            args.AddRange(["--contract", Path.Combine(root, "map.json")]);
        return [.. args];
    }

    private static JsonNode FindingOf(JsonNode json, string member, string? kind = null) =>
        json["findings"]!.AsArray().Single(finding =>
            (string)finding!["member"]! == member && (kind is null || (string)finding["kind"]! == kind))!;

    [Test]
    public async Task Cli_ContractCleanFixture_ExercisesSchemaForCSharpAndExitsZero() {
        var root = Fixture(CleanConsumer, CleanSchema, CleanMap);

        var (exit, stdout, stderr) = Run([.. ContractArgs(root), "--json"]);

        await Assert.That(stderr).IsEmpty();
        await Assert.That(exit).IsEqualTo(0).Because(stdout);
        var json = JsonNode.Parse(stdout)!;
        await Assert.That(json["findings"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(json["diagnostics"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(json["coverage"]!["complete"]!.GetValue<bool>()).IsTrue();
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Count).IsEqualTo(0);
        var plain = JsonNode.Parse(Run([Path.Combine(root, "consumer"), "--json"]).Out)!;
        await Assert.That((int)json["coverage"]!["totals"]!["members"]!)
            .IsEqualTo((int)plain["coverage"]!["totals"]!["members"]! + 2)
            .Because("Id and Count were not counted by the front end; Name already was");
        await Assert.That(json["coverage"]!["totals"]!["membersCovered"]!.GetValue<int>())
            .IsEqualTo(json["coverage"]!["totals"]!["members"]!.GetValue<int>());

        // Without a contract the C# schema refusal is unchanged.
        var refused = Run(ContractArgs(root, includeSchema: true, includeContract: false));
        await Assert.That(refused.Exit).IsEqualTo(1);
        await Assert.That(refused.Out).IsEmpty();
        await Assert.That(refused.Err).Contains("--schema and --length-semantics are for PL/SQL.");
    }

    [Test]
    public async Task Cli_ContractMismatches_JsonTextSarifDiagnosticsAndExitCodes() {
        var root = Fixture(MismatchConsumer, MismatchSchema, MismatchMap);

        var (exit, stdout, stderr) = Run([.. ContractArgs(root), "--json"]);
        await Assert.That(stderr).IsEmpty();
        await Assert.That(exit).IsEqualTo(3);
        var json = JsonNode.Parse(stdout)!;
        await Assert.That(json["summary"]!["byFactKind"]!.ToJsonString()).IsEqualTo("""{"data-contract":3,"conversion":1}""");

        var count = FindingOf(json, "Demo.Rec.Count");
        await Assert.That((string)count["factKind"]!).IsEqualTo("data-contract");
        await Assert.That((string)count["kind"]!).IsEqualTo("NullabilityContradiction");
        await Assert.That((string)count["site"]!).IsEqualTo("csharp.oracle");
        await Assert.That((string)count["category"]!).IsEqualTo("csharp.oracle.nullability");
        await Assert.That((string)count["severity"]!).IsEqualTo("information");
        await Assert.That((string)count["code"]!).IsEqualTo("DCT0003");
        await Assert.That((int)count["occurrence"]!).IsEqualTo(0);
        await Assert.That((string)count["message"]!).Contains("Demo.Rec.Count").And.Contains("ODPT.REC.COUNT");
        await Assert.That((string)count["dimension"]!).IsEqualTo("Nullability");
        await Assert.That((string)count["table"]!).IsEqualTo("ODPT.REC");
        await Assert.That((string)count["column"]!).IsEqualTo("COUNT");
        await Assert.That(count["local"]!.ToJsonString()).IsEqualTo(
            """{"role":"Property","identity":"Demo.Rec.Count","name":"Count","member":"Demo.Rec.Count","type":{"typeSystem":"csharp","name":"Int32","family":"Integer"},"bounds":{"length":null,"unit":"None","precision":null,"scale":null},"nullability":"Nullable","column":null}""");
        await Assert.That(count["remote"]!.ToJsonString()).IsEqualTo(
            """{"role":"Column","identity":"ODPT.REC.COUNT","name":"COUNT","member":"ODPT.REC.COUNT","type":{"typeSystem":"oracle","name":"NUMBER","family":"Decimal"},"bounds":{"length":null,"unit":"None","precision":null,"scale":null},"nullability":"NotNull","column":{"owner":"ODPT","table":"REC","column":"COUNT"}}""");
        await Assert.That(count["counterpart"]).IsNull();
        await Assert.That(count["provider"]).IsNull();
        foreach (var absent in (string[])["handler", "source", "target", "crossing", "propagation", "evidence"])
            await Assert.That(count.AsObject().ContainsKey(absent)).IsFalse().Because(absent);

        var code = FindingOf(json, "Demo.Rec.Code", "LengthWidening");
        await Assert.That((string)code["dimension"]!).IsEqualTo("LengthPrecisionScale");
        await Assert.That((string)code["severity"]!).IsEqualTo("hint");
        await Assert.That((string)code["code"]!).IsEqualTo("DCT0002");
        await Assert.That((string)code["category"]!).IsEqualTo("csharp.oracle.length");
        var name = FindingOf(json, "Demo.Rec.Name", "NullabilityAnnotationOnly");
        await Assert.That((string)name["severity"]!).IsEqualTo("hint");
        await Assert.That((string)name["code"]!).IsEqualTo("DCT0003");
        await Assert.That(json["findings"]!.AsArray().Any(static finding =>
            (string)finding!["factKind"]! == "data-contract" && (string)finding["member"]! == "Demo.Rec.Id")).IsFalse();

        var findings = json["findings"]!.AsArray();
        var diagnostics = json["diagnostics"]!.AsArray();
        await Assert.That(diagnostics.Count).IsEqualTo(findings.Count);
        for (var i = 0; i < findings.Count; i++) {
            await Assert.That((string)diagnostics[i]!["code"]!).IsEqualTo((string)findings[i]!["code"]!);
            await Assert.That((string)diagnostics[i]!["severity"]!).IsEqualTo((string)findings[i]!["severity"]!);
            await Assert.That((string)diagnostics[i]!["message"]!).IsEqualTo((string)findings[i]!["message"]!);
            await Assert.That((int)diagnostics[i]!["line"]!).IsEqualTo((int)findings[i]!["line"]!);
        }
        await Assert.That(json["coverage"]!["complete"]!.GetValue<bool>()).IsFalse();
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Single()!["code"]!.GetValue<string>()).IsEqualTo("length-unknown");

        var (textExit, text, textErr) = Run(ContractArgs(root));
        await Assert.That(textErr).IsEmpty();
        await Assert.That(textExit).IsEqualTo(3);
        await Assert.That(text).Contains("dimension=Nullability table=ODPT.REC column=COUNT local[role=Property identity=Demo.Rec.Count type=csharp.Int32 family=Integer bounds=length:unknown,unit:None,precision:unknown,scale:unknown nullability=Nullable] remote[role=Column identity=ODPT.REC.COUNT type=oracle.NUMBER family=Decimal");
        await Assert.That(text).Contains("Findings: 4 matched, 4 found");
        await Assert.That(text).Contains("By fact kind:\n  3  data-contract\n  1  conversion");

        var (sarifExit, sarifOut, sarifErr) = Run([.. ContractArgs(root), "--format", "sarif"]);
        await Assert.That(sarifErr).IsEmpty();
        await Assert.That(sarifExit).IsEqualTo(3);
        var sarif = JsonNode.Parse(sarifOut)!;
        var run = sarif["runs"]!.AsArray().Single()!;
        var rules = run["tool"]!["driver"]!["rules"]!.AsArray().Select(static rule => (string)rule!["id"]!).ToList();
        await Assert.That(rules).IsEquivalentTo(["CNV0001", "DCT0002", "DCT0003"]);
        var results = run["results"]!.AsArray();
        await Assert.That(results.Count).IsEqualTo(findings.Count);
        var contractResults = results.Where(static result => ((string)result!["ruleId"]!).StartsWith("DCT", StringComparison.Ordinal)).ToList();
        await Assert.That(contractResults.All(static result => (string)result!["level"]! == "note")).IsTrue();
        var countResult = contractResults.Single(static result => result!["message"]!["text"]!.GetValue<string>().Contains("Demo.Rec.Count", StringComparison.Ordinal));
        await Assert.That((string)countResult!["ruleId"]!).IsEqualTo("DCT0003");
        await Assert.That((string)countResult["partialFingerprints"]!["findingId/v1"]!).IsEqualTo((string)count["id"]!);
        await Assert.That(countResult["properties"]!["factKind"]!.GetValue<string>()).IsEqualTo("data-contract");
        await Assert.That(countResult["properties"]!["kind"]!.GetValue<string>()).IsEqualTo("NullabilityContradiction");
        await Assert.That(countResult["properties"]!["dimension"]!.GetValue<string>()).IsEqualTo("Nullability");
        await Assert.That(countResult["properties"]!["table"]!.GetValue<string>()).IsEqualTo("ODPT.REC");
        await Assert.That(countResult["properties"]!["column"]!.GetValue<string>()).IsEqualTo("COUNT");
        await Assert.That(countResult["properties"]!["category"]!.GetValue<string>()).IsEqualTo("csharp.oracle.nullability");
        await Assert.That((string)countResult["locations"]![0]!["logicalLocations"]![0]!["fullyQualifiedName"]!).IsEqualTo("Demo.Rec.Count");
        var notifications = run["invocations"]![0]!["toolExecutionNotifications"]!.AsArray();
        await Assert.That(notifications.Count).IsEqualTo(1);
        await Assert.That((string)notifications[0]!["descriptor"]!["id"]!).IsEqualTo("length-unknown");
    }

    [Test]
    public async Task Cli_ContractFilters_ListDataContractsAndRejectOtherFactKinds() {
        var root = Fixture(MismatchConsumer, MismatchSchema, MismatchMap);
        var contractArgs = ContractArgs(root);

        async Task<JsonNode> Filtered(params string[] filter) {
            var run = Run([.. contractArgs, "--json", .. filter]);
            await Assert.That(run.Err).IsEmpty().Because(string.Join(' ', filter));
            await Assert.That(run.Exit).IsEqualTo(3).Because(string.Join(' ', filter));
            return JsonNode.Parse(run.Out)!;
        }

        var all = JsonNode.Parse(Run([.. contractArgs, "--json"]).Out)!;
        await Assert.That(all["findings"]!.AsArray().Any(static finding => (string)finding!["factKind"]! == "conversion")).IsTrue();

        var contracts = await Filtered("--fact", "data-contract");
        await Assert.That(contracts["findings"]!.AsArray().Count).IsEqualTo(3);
        await Assert.That(contracts["findings"]!.AsArray().All(static finding => (string)finding!["factKind"]! == "data-contract")).IsTrue();

        var nullability = await Filtered("--dimension", "nullability");
        await Assert.That(nullability["findings"]!.AsArray().Count).IsEqualTo(2);
        await Assert.That(nullability["findings"]!.AsArray().All(static finding =>
            (string)finding!["factKind"]! == "data-contract" && (string)finding["dimension"]! == "Nullability")).IsTrue();

        var length = await Filtered("--dimension", "LENGTHPRECISIONSCALE");
        await Assert.That(length["findings"]!.AsArray().Single()!["member"]!.GetValue<string>()).IsEqualTo("Demo.Rec.Code");

        var either = await Filtered("--dimension", "Nullability", "--dimension", "LengthPrecisionScale");
        await Assert.That(either["findings"]!.AsArray().Count).IsEqualTo(3);

        var widening = await Filtered("--kind", "LengthWidening");
        await Assert.That(widening["findings"]!.AsArray().Single()!["member"]!.GetValue<string>()).IsEqualTo("Demo.Rec.Code");

        foreach (var table in (string[])["odpt.rec", "REC", "Odpt.Rec"])
            await Assert.That((await Filtered("--table", table))["findings"]!.AsArray().Count).IsEqualTo(3).Because(table);

        var column = await Filtered("--column", "cOdE");
        await Assert.That(column["findings"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That((string)column["findings"]![0]!["member"]!).IsEqualTo("Demo.Rec.Code");

        var combined = await Filtered("--table", "ODPT.REC", "--column", "NAME", "--dimension", "Nullability");
        await Assert.That(combined["findings"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That((string)combined["findings"]![0]!["member"]!).IsEqualTo("Demo.Rec.Name");

        var percent = await Filtered("--dimension", "PercentType");
        await Assert.That(percent["findings"]!.AsArray().Count).IsEqualTo(0);

        var contradiction = await Filtered("--dimension", "Nullability", "--fact", "conversion");
        await Assert.That(contradiction["findings"]!.AsArray().Count).IsEqualTo(0);

        var unknown = Run([.. contractArgs, "--dimension", "sideways", "--json"]);
        await Assert.That(unknown.Exit).IsEqualTo(1);
        await Assert.That(unknown.Out).IsEmpty();
        await Assert.That(unknown.Err).Contains("InvalidArgument").Or.Contains("Unknown value");
    }

    [Test]
    public async Task Cli_ContractProvider_JsonCounterpartAndSarifRelatedLocation() {
        var root = Fixture("namespace Demo { public class Rec { public string Bad { get; set; } = \"\"; } }",
            "CREATE TABLE odpt.rec (id NUMBER NOT NULL);", ProviderFixtureMap, ProviderSource);
        var args = new List<string>(ContractArgs(root)) {
            "--provider-path", Path.Combine(root, "provider"),
        };

        var (exit, stdout, stderr) = Run([.. args, "--json", "--fact", "data-contract"]);
        await Assert.That(stderr).IsEmpty();
        await Assert.That(exit).IsEqualTo(3);
        var json = JsonNode.Parse(stdout)!;
        var finding = json["findings"]!.AsArray().Single()!;
        await Assert.That((string)finding["kind"]!).IsEqualTo("TypeCrossFamily");
        await Assert.That((string)finding["dimension"]!).IsEqualTo("Type");
        await Assert.That((string)finding["site"]!).IsEqualTo("csharp.plsql");
        await Assert.That((string)finding["category"]!).IsEqualTo("csharp.plsql.type");
        await Assert.That((string)finding["code"]!).IsEqualTo("DCT0001");
        await Assert.That((string)finding["severity"]!).IsEqualTo("information");
        await Assert.That((string)finding["remote"]!["identity"]!).IsEqualTo("PKG.PROC.V");
        await Assert.That((string)finding["remote"]!["role"]!).IsEqualTo("Variable");
        await Assert.That(finding["provider"]).IsNull();
        var counterpart = finding["counterpart"]!;
        await Assert.That((string)counterpart["language"]!).IsEqualTo("plsql");
        await Assert.That((string)counterpart["packageId"]!).IsEqualTo("provider");
        await Assert.That((string)counterpart["role"]!).IsEqualTo("Variable");
        await Assert.That((string)counterpart["identity"]!).IsEqualTo("PKG.PROC.V");
        await Assert.That((string)counterpart["file"]!).IsEqualTo("pkg.pkb");
        await Assert.That((int)counterpart["line"]!).IsEqualTo(3);
        await Assert.That((int)counterpart["column"]!).IsGreaterThan(0);
        await Assert.That((string)counterpart["root"]!).IsEqualTo(Path.Combine(root, "provider"));
        await Assert.That(json["coverage"]!["complete"]!.GetValue<bool>()).IsFalse();
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(static entry => (string)entry!["code"]! == "nullability-unknown")).IsTrue();

        var sarif = JsonNode.Parse(Run([.. args, "--format", "sarif", "--fact", "data-contract"]).Out)!;
        var result = sarif["runs"]![0]!["results"]!.AsArray().Single()!;
        await Assert.That((string)result["ruleId"]!).IsEqualTo("DCT0001");
        await Assert.That((string)result["level"]!).IsEqualTo("note");
        var related = result["relatedLocations"]!.AsArray();
        await Assert.That(related.Count).IsEqualTo(1);
        await Assert.That((string)related[0]!["logicalLocations"]![0]!["fullyQualifiedName"]!).IsEqualTo("PKG.PROC.V");
        await Assert.That((string)related[0]!["physicalLocation"]!["artifactLocation"]!["uri"]!).Contains("pkg.pkb");
        await Assert.That((string)result["properties"]!["dimension"]!).IsEqualTo("Type");

        // Each result's primary location resolves under the consumer package root, never a provider document.
        var sarifRun = sarif["runs"]![0]!;
        var rootUri = new Uri((string)sarifRun["originalUriBaseIds"]!["SRCROOT"]!["uri"]!);
        var consumerRoot = Path.GetFullPath(Path.Combine(root, "consumer"));
        foreach (var each in sarifRun["results"]!.AsArray()) {
            foreach (var location in each!["locations"]!.AsArray()) {
                var artifact = location!["physicalLocation"]!["artifactLocation"]!;
                await Assert.That((string)artifact["uriBaseId"]!).IsEqualTo("SRCROOT");
                var resolved = Path.GetFullPath(new Uri(rootUri, (string)artifact["uri"]!).LocalPath);
                await Assert.That(resolved.StartsWith(consumerRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    .IsTrue().Because((string)artifact["uri"]!);
            }
        }

        var text = Run([.. args, "--fact", "data-contract"]).Out;
        await Assert.That(text).Contains("counterpart=plsql:provider:Variable:PKG.PROC.V@pkg.pkb@3:");
    }

    [Test]
    public async Task Cli_ContractRefusesNonCSharpConsumer_ExitOne() {
        var root = HostingTestSupport.TempDir();
        Write(root, "consumer/consumer.pks", """
            CREATE OR REPLACE PACKAGE consumer IS
              PROCEDURE P;
            END consumer;
            /
            """);
        Write(root, "provider/Rec.cs", "namespace Demo { public class Rec { public int Id { get; set; } } }");
        Write(root, "map.json", """{"version":1,"contracts":[{"csharp":"Demo.Rec.Id","column":"ODPT.REC.ID"}]}""");

        var run = Run(Path.Combine(root, "consumer"), "--contract", Path.Combine(root, "map.json"),
            "--provider-path", Path.Combine(root, "provider"), "--json");

        await Assert.That(run.Exit).IsEqualTo(1);
        await Assert.That(run.Out).IsEmpty();
        await Assert.That(run.Err).Contains("--contract requires a C# package path");
    }

    [Test]
    public async Task Cli_ContractLengthSemantics_AppliesToCSharpSchema() {
        var root = Fixture(Attributes + """
            namespace Demo {
                public class Rec {
                    [MaxLength(20)] public string Name { get; set; } = "";
                }
            }
            """, "CREATE TABLE t (name VARCHAR2(20) NOT NULL);",
            """{"version":1,"contracts":[{"csharp":"Demo.Rec.Name","column":"t.name"}]}""");
        var args = ContractArgs(root);

        var byteRun = Run([.. args, "--json"]);
        await Assert.That(byteRun.Exit).IsEqualTo(0).Because(byteRun.Err);
        var byteJson = JsonNode.Parse(byteRun.Out)!;
        await Assert.That((string)byteJson["findings"]!.AsArray().Single()!["kind"]!).IsEqualTo("LengthUnitMismatch");

        var charRun = Run([.. args, "--length-semantics", "char", "--json"]);
        await Assert.That(charRun.Exit).IsEqualTo(0).Because(charRun.Err);
        var charJson = JsonNode.Parse(charRun.Out)!;
        await Assert.That(charJson["findings"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(charJson["coverage"]!["complete"]!.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Cli_ContractMapErrors_ExitOneWithoutHostPath() {
        var root = Fixture(MismatchConsumer, MismatchSchema, MismatchMap);
        var consumer = Path.Combine(root, "consumer");
        var schema = Path.Combine(root, "schema.sql");
        var bad = Path.Combine(root, "bad.json");

        async Task ExpectExitOne(string text, string expected) {
            Write(root, "bad.json", text);
            var run = Run([consumer, "--schema", schema, "--contract", bad, "--json"]);
            await Assert.That(run.Exit).IsEqualTo(1).Because(expected);
            await Assert.That(run.Out).IsEmpty();
            await Assert.That(run.Err).StartsWith("poly: ");
            await Assert.That(run.Err).Contains(expected);
            await Assert.That(run.Err).DoesNotContain(root);
        }

        await ExpectExitOne("not json", "data-contract map");
        await ExpectExitOne("""{"version":1,"contracts":[{"csharp":"Demo.Rec.Missing","column":"odpt.rec.id"}]}""", "unknown C# property");
        await ExpectExitOne("""{"version":1,"contracts":[{"csharp":"Demo.Rec.Id","column":"odpt.rec.id"},{"csharp":"Demo.Rec.Id","column":"odpt.rec.count"}]}""", "repeats csharp");
        await ExpectExitOne("""{"version":1,"contracts":[{"csharp":"Demo.Rec.Id"}]}""", "must name a column or a plsql target");

        Write(root, "bad.json", new string('x', 1024 * 1024 + 1));
        var oversized = Run([consumer, "--schema", schema, "--contract", bad, "--json"]);
        await Assert.That(oversized.Exit).IsEqualTo(1);
        await Assert.That(oversized.Err).Contains("data-contract map");
        await Assert.That(oversized.Err).DoesNotContain(root);

        var missing = Run([consumer, "--schema", schema, "--contract", Path.Combine(root, "missing.json"), "--json"]);
        await Assert.That(missing.Exit).IsEqualTo(1);
        await Assert.That(missing.Err).Contains("data-contract map");
        await Assert.That(missing.Err).DoesNotContain(root);

        var blank = Run([consumer, "--contract", "", "--json"]);
        await Assert.That(blank.Exit).IsEqualTo(1);
        await Assert.That(blank.Err).Contains("--contract needs a file path.");
    }

    [Test]
    public async Task Cli_ContractUnknownColumnTarget_IsCoverageWithSchemaProvidedSemantics() {
        var root = Fixture(CleanConsumer, CleanSchema,
            """{"version":1,"contracts":[{"csharp":"Demo.Rec.Id","column":"odpt.rec.missing"}]}""");

        var withSchema = Run([.. ContractArgs(root), "--json"]);
        await Assert.That(withSchema.Exit).IsEqualTo(3);
        var withJson = JsonNode.Parse(withSchema.Out)!;
        await Assert.That(withJson["findings"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(withJson["coverage"]!["entries"]!.AsArray().Any(static entry => (string)entry!["code"]! == "unknown-target")).IsTrue();
        await Assert.That(withJson["coverage"]!["entries"]!.AsArray().Any(static entry => (string)entry!["code"]! == "unmapped-property")).IsTrue();

        var withoutSchema = Run([Path.Combine(root, "consumer"), "--contract", Path.Combine(root, "map.json"), "--json"]);
        await Assert.That(withoutSchema.Exit).IsEqualTo(3);
        var withoutJson = JsonNode.Parse(withoutSchema.Out)!;
        await Assert.That(withoutJson["findings"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(withoutJson["coverage"]!["entries"]!.AsArray().Any(static entry => (string)entry!["code"]! == "schema-not-provided")).IsTrue();
    }

    [Test]
    [Arguments("json")]
    [Arguments("text")]
    [Arguments("sarif")]
    public async Task Cli_ContractTwoDirectories_ProduceSameFindingsAndOrder(string format) {
        var outputs = new List<string>();
        foreach (var _ in Enumerable.Range(0, 2)) {
            var root = Fixture(MismatchConsumer, MismatchSchema, MismatchMap);
            var run = Run([.. ContractArgs(root), "--format", format]);
            await Assert.That(run.Exit).IsEqualTo(3).Because(run.Err);
            var rootPath = Path.Combine(root, "consumer");
            var normalized = format switch {
                "json" => JsonNode.Parse(run.Out)!["findings"]!.ToJsonString() + "\n" + JsonNode.Parse(run.Out)!["diagnostics"]!.ToJsonString(),
                "sarif" => JsonNode.Parse(run.Out)!["runs"]![0]!["results"]!.ToJsonString(),
                _ => run.Out,
            };
            outputs.Add(normalized.Replace(rootPath, "ROOT", StringComparison.Ordinal));
        }
        await Assert.That(outputs[1]).IsEqualTo(outputs[0]);
    }

    [Test]
    public async Task ContractFinding_ProjectsToCheckAndLspDiagnostics() {
        var span = new SourceSpan("A.cs", 4, 9, 4, 20);
        var local = Property("Ns.T.P", CSharp("String", ContractScalarFamily.Text), nullability: ContractNullability.Nullable);
        var remote = Column("ODPT", "T", "P", Oracle("VARCHAR2", ContractScalarFamily.Text), nullability: ContractNullability.NotNull);
        foreach (var (severity, expectedText, lspNumber) in ( (DataContractSeverity, string, int)[] )[
            (DataContractSeverity.Information, "information", 3),
            (DataContractSeverity.Hint, "hint", 4),
        ]) {
            var fact = new DataContractFact("csharp", span, "Ns.T.P", ContractFieldDimension.Nullability,
                ContractFieldDifferenceKind.NullabilityContradiction, "csharp.oracle", "csharp.oracle.nullability",
                severity, "DCT0003", "contract message", local, remote);
            var finding = AnalysisFinding.ForDataContract(fact);
            var diagnostic = PackageCheck.FromFinding(finding);
            await Assert.That((diagnostic.File, diagnostic.Line, diagnostic.Column, diagnostic.EndLine, diagnostic.EndColumn))
                .IsEqualTo(("A.cs", 4, 9, 4, 20));
            await Assert.That((diagnostic.Severity, diagnostic.Code, diagnostic.Message, diagnostic.Path, diagnostic.Placed))
                .IsEqualTo((expectedText, "DCT0003", "contract message", "Ns.T.P", true));

            var projected = AnalysisDiagnostic.From(finding);
            await Assert.That((projected.File, projected.Line, projected.Column, projected.EndLine, projected.EndColumn))
                .IsEqualTo(("A.cs", 4, 9, 4, 20));
            await Assert.That((projected.Severity, projected.Code, projected.Message, projected.Member))
                .IsEqualTo((expectedText, "DCT0003", "contract message", "Ns.T.P"));

            var lsp = LspDiagnostics.ToLsp(diagnostic);
            await Assert.That(lsp["severity"]!.GetValue<int>()).IsEqualTo(lspNumber);
            await Assert.That(lsp["code"]!.GetValue<string>()).IsEqualTo("DCT0003");
            await Assert.That(lsp["range"]!["start"]!["line"]!.GetValue<int>()).IsEqualTo(3);
            await Assert.That(lsp["range"]!["start"]!["character"]!.GetValue<int>()).IsEqualTo(8);
            await Assert.That(LspDiagnostics.FromLsp("A.cs", lsp)).IsEqualTo(diagnostic);
        }
    }
}
