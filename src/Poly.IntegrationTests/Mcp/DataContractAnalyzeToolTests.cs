using System.Text.Json.Nodes;

using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Mcp;

/// <summary><c>poly_analyze</c> over a built MCP host: data-contract map/schema/provider inputs, filters, paging and refusals.</summary>
public class DataContractAnalyzeToolTests {
    private const string Attributes = """
        namespace Demo {
            [System.AttributeUsage(System.AttributeTargets.Property)]
            public sealed class MaxLengthAttribute : System.Attribute {
                public MaxLengthAttribute(int length) { Length = length; }
                public int Length;
            }
        }
        """;

    private const string Consumer = Attributes + """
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

    private const string Schema = """
        CREATE TABLE odpt.rec (
          id NUMBER NOT NULL,
          count NUMBER NOT NULL,
          name VARCHAR2(20),
          code VARCHAR2(20 CHAR) NOT NULL
        );
        """;

    private const string Map = """
        {"version":1,"contracts":[
          {"csharp":"Demo.Rec.Id","column":"odpt.rec.id"},
          {"csharp":"Demo.Rec.Count","column":"odpt.rec.count"},
          {"csharp":"Demo.Rec.Name","column":"odpt.rec.name"},
          {"csharp":"Demo.Rec.Code","column":"odpt.rec.code"}
        ]}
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

    private const string ProviderMap = """
        {"version":1,"contracts":[{"csharp":"Demo.Rec.Bad","plsql":["PKG.PROC.V"]}]}
        """;

    private static string Write(string root, string relative, string text) {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Fixture() {
        var root = HostingTestSupport.TempDir();
        Write(root, "consumer/Rec.cs", Consumer);
        Write(root, "schema.sql", Schema);
        Write(root, "map.json", Map);
        return root;
    }

    private static string ProviderFixture() {
        var root = HostingTestSupport.TempDir();
        Write(root, "consumer/Rec.cs", "namespace Demo { public class Rec { public string Bad { get; set; } = \"\"; } }");
        Write(root, "schema.sql", "CREATE TABLE odpt.rec (id NUMBER NOT NULL);");
        Write(root, "map.json", ProviderMap);
        Write(root, "provider/pkg.pkb", ProviderSource);
        return root;
    }

    private static async Task<McpClient> StartAsync(string root) {
        var host = await PolyProcess.McpAsync(TimeSpan.FromSeconds(60), options: ["--code-root", root]);
        await host.InitializeAsync();
        return host;
    }

    private static async Task<(bool IsError, string? ErrorCode, JsonNode? Body)> CallAsync(McpClient host, JsonObject arguments) {
        var response = await host.CallAsync("tools/call", new JsonObject { ["name"] = "poly_analyze", ["arguments"] = arguments });
        var result = response["result"]!;
        var isError = result["isError"]?.GetValue<bool>() ?? false;
        var body = result["structuredContent"]!.DeepClone();
        return (isError, (string?)body["errorCode"], body);
    }

    private static Task<ProcessResult> Analyze(params string[] args) =>
        PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, ["analyze", .. args]));

    [Test]
    public async Task Host_ContractSchemaFiltersAndProviderPaths_MatchTheCommandJsonAndDiagnostics() {
        var root = Fixture();
        var command = await Analyze(
            Path.Combine(root, "consumer"), "--schema", Path.Combine(root, "schema.sql"),
            "--contract", Path.Combine(root, "map.json"), "--fact", "data-contract", "--json");
        await Assert.That(command.ExitCode).IsEqualTo(3).Because(command.Stderr);
        await Assert.That(command.Stderr).IsEmpty();
        var expected = JsonNode.Parse(command.Stdout)!.AsObject();
        {
            using var host = await StartAsync(root);

            var arguments = new JsonObject {
                ["path"] = "consumer",
                ["schema"] = new JsonArray("schema.sql"),
                ["filter"] = new JsonObject { ["fact"] = new JsonArray("data-contract") },
                ["contracts"] = new JsonObject { ["contract"] = "map.json" },
            };
            var (isError, errorCode, body) = await CallAsync(host, arguments);
            await Assert.That(isError).IsFalse().Because(errorCode ?? "no error code");
            await Assert.That(errorCode).IsNull();
            var actual = body!.AsObject();
            var findings = actual["findings"]!.AsArray();
            var diagnostics = actual["diagnostics"]!.AsArray();
            await Assert.That(findings.Count).IsEqualTo(3);
            await Assert.That(diagnostics.Count).IsEqualTo(findings.Count);
            var nameFinding = findings.Single(static finding => (string)finding!["member"]! == "Demo.Rec.Name")!;
            await Assert.That((string)nameFinding["factKind"]!).IsEqualTo("data-contract");
            await Assert.That((string)nameFinding["dimension"]!).IsEqualTo("Nullability");
            for (var i = 0; i < findings.Count; i++) {
                await Assert.That((string)diagnostics[i]!["code"]!).IsEqualTo((string)findings[i]!["code"]!);
                await Assert.That((string)diagnostics[i]!["message"]!).IsEqualTo((string)findings[i]!["message"]!);
                await Assert.That((string)diagnostics[i]!["file"]!).IsEqualTo("Rec.cs");
            }
            await Assert.That((int)actual["page"]!["total"]!).IsEqualTo(3);
            actual.Remove("page");
            await Assert.That(actual.ToJsonString()).IsEqualTo(expected.ToJsonString());

        }

        var providerRoot = ProviderFixture();
        var providerCommand = await Analyze(
            Path.Combine(providerRoot, "consumer"), "--schema", Path.Combine(providerRoot, "schema.sql"),
            "--contract", Path.Combine(providerRoot, "map.json"),
            "--provider-path", Path.Combine(providerRoot, "provider"), "--fact", "data-contract", "--json");
        await Assert.That(providerCommand.ExitCode).IsEqualTo(3).Because(providerCommand.Stderr);
        await Assert.That(providerCommand.Stderr).IsEmpty();
        var providerExpected = JsonNode.Parse(providerCommand.Stdout)!.AsObject();
        using var providerHost = await StartAsync(providerRoot);
        var providerArguments = new JsonObject {
            ["path"] = "consumer",
            ["schema"] = new JsonArray("schema.sql"),
            ["filter"] = new JsonObject { ["fact"] = new JsonArray("data-contract") },
            ["contracts"] = new JsonObject {
                ["contract"] = "map.json",
                ["providerPaths"] = new JsonArray("provider"),
            },
        };
        var (providerError, providerCode, providerBody) = await CallAsync(providerHost, providerArguments);
        await Assert.That(providerError).IsFalse().Because(providerCode ?? "no error code");
        var providerActual = providerBody!.AsObject();
        var providerFindings = providerActual["findings"]!.AsArray();
        await Assert.That(providerFindings.Count).IsEqualTo(1);
        await Assert.That((string)providerFindings[0]!["site"]!).IsEqualTo("csharp.plsql");
        await Assert.That((string)providerFindings[0]!["category"]!).IsEqualTo("csharp.plsql.type");
        await Assert.That((string)providerFindings[0]!["remote"]!["identity"]!).IsEqualTo("PKG.PROC.V");
        await Assert.That((string)providerFindings[0]!["counterpart"]!["packageId"]!).IsEqualTo("provider");
        await Assert.That(providerActual["diagnostics"]!.AsArray().Count).IsEqualTo(1);
        providerActual.Remove("page");
        await Assert.That(providerActual.ToJsonString()).IsEqualTo(providerExpected.ToJsonString());
    }

    [Test]
    public async Task Host_ContractPathIsConfinedAndBadArgumentsAreRefused() {
        var root = Fixture();
        var outside = HostingTestSupport.TempDir();
        File.WriteAllText(Path.Combine(outside, "map.json"), Map);
        Write(root, "bad.json", "not json");
        Write(root, "unknown.json", """{"version":1,"contracts":[{"csharp":"Demo.Rec.Missing","column":"odpt.rec.id"}]}""");
        using var host = await StartAsync(root);

        async Task AssertRefused(JsonObject arguments, string expected) {
            var row = arguments.ToJsonString();
            var (isError, errorCode, _) = await CallAsync(host, arguments);
            await Assert.That(isError).IsTrue().Because(row);
            await Assert.That(errorCode).IsEqualTo(expected).Because(row);
        }

        JsonObject WithContract(string contract) => new() {
            ["path"] = "consumer", ["schema"] = new JsonArray("schema.sql"),
            ["contracts"] = new JsonObject { ["contract"] = contract },
        };

        await AssertRefused(WithContract("../" + Path.GetFileName(outside) + "/map.json"), "PATH_REFUSED");
        await AssertRefused(WithContract(Path.Combine(outside, "map.json")), "PATH_REFUSED");
        await AssertRefused(WithContract("missing.json"), "INVALID_ARGUMENT");
        await AssertRefused(WithContract("bad.json"), "INVALID_ARGUMENT");
        await AssertRefused(WithContract("unknown.json"), "INVALID_ARGUMENT");
        await AssertRefused(WithContract(" "), "INVALID_ARGUMENT");
        await AssertRefused(new JsonObject {
            ["path"] = "consumer", ["schema"] = new JsonArray("schema.sql"),
        }, "INVALID_ARGUMENT");
        await AssertRefused(new JsonObject {
            ["path"] = "consumer",
            ["contracts"] = new JsonObject { ["contract"] = "map.json" },
            ["filter"] = new JsonObject { ["dimension"] = new JsonArray("sideways") },
        }, "INVALID_ARGUMENT");
        await AssertRefused(new JsonObject {
            ["path"] = "consumer",
            ["contracts"] = new JsonObject { ["contract"] = "map.json" },
            ["filter"] = new JsonObject { ["column"] = new JsonArray(" ") },
        }, "INVALID_ARGUMENT");
        await AssertRefused(new JsonObject {
            ["path"] = "consumer",
            ["contracts"] = new JsonObject { ["contract"] = "map.json", ["table"] = new JsonArray("T") },
        }, "INVALID_ARGUMENT");
        await AssertRefused(new JsonObject {
            ["path"] = "consumer",
            ["contracts"] = new JsonObject { ["contract"] = "map.json" },
            ["filter"] = new JsonObject { ["fact"] = new JsonArray() },
        }, "INVALID_ARGUMENT");
        await AssertRefused(new JsonObject {
            ["path"] = "consumer", ["contract"] = "map.json",
        }, "UNKNOWN_ARGUMENT");

        Write(root, "consumer/consumer.pks", "CREATE OR REPLACE PACKAGE consumer IS PROCEDURE P; END consumer; /");
        await AssertRefused(new JsonObject {
            ["path"] = "consumer/consumer.pks", ["language"] = "plsql",
            ["contracts"] = new JsonObject { ["contract"] = "map.json" },
        }, "INVALID_ARGUMENT");
    }

    [Test]
    public async Task Host_ContractPagesWithCursor_KeepDiagnosticsAlignedAndCoverEveryFinding() {
        var root = Fixture();
        using var host = await StartAsync(root);
        var command = await Analyze(
            Path.Combine(root, "consumer"), "--schema", Path.Combine(root, "schema.sql"),
            "--contract", Path.Combine(root, "map.json"), "--fact", "data-contract", "--json");
        await Assert.That(command.ExitCode).IsEqualTo(3).Because(command.Stderr);
        var expected = JsonNode.Parse(command.Stdout)!;
        await Assert.That(expected["findings"]!.AsArray().Count).IsEqualTo(3);

        var listedFindings = new JsonArray();
        var listedDiagnostics = new JsonArray();
        string? cursor = null;
        var offset = 0;
        do {
            var arguments = new JsonObject {
                ["path"] = "consumer",
                ["schema"] = new JsonArray("schema.sql"),
                ["filter"] = new JsonObject { ["fact"] = new JsonArray("data-contract") },
                ["contracts"] = new JsonObject { ["contract"] = "map.json" },
                ["limit"] = 1,
                ["cursor"] = cursor,
            };
            var (isError, errorCode, body) = await CallAsync(host, arguments);
            await Assert.That(isError).IsFalse().Because(errorCode ?? "no error code");
            var page = body!;
            var findings = page["findings"]!.AsArray();
            var diagnostics = page["diagnostics"]!.AsArray();
            await Assert.That(findings.Count).IsEqualTo(1);
            await Assert.That(diagnostics.Count).IsEqualTo(1);
            await Assert.That((string)diagnostics[0]!["code"]!).IsEqualTo((string)findings[0]!["code"]!);
            await Assert.That((string)diagnostics[0]!["severity"]!).IsEqualTo((string)findings[0]!["severity"]!);
            await Assert.That((string)diagnostics[0]!["message"]!).IsEqualTo((string)findings[0]!["message"]!);
            await Assert.That((int)page["page"]!["offset"]!).IsEqualTo(offset);
            await Assert.That((int)page["page"]!["count"]!).IsEqualTo(1);
            await Assert.That((int)page["page"]!["total"]!).IsEqualTo(3);
            foreach (var finding in findings)
                listedFindings.Add(finding!.DeepClone());
            foreach (var diagnostic in diagnostics)
                listedDiagnostics.Add(diagnostic!.DeepClone());
            cursor = (string?)page["page"]!["nextCursor"];
            offset++;
        } while (cursor is not null);

        await Assert.That(offset).IsEqualTo(3);
        await Assert.That(listedFindings.ToJsonString()).IsEqualTo(expected["findings"]!.ToJsonString());
        await Assert.That(listedDiagnostics.ToJsonString()).IsEqualTo(expected["diagnostics"]!.ToJsonString());
    }
}
