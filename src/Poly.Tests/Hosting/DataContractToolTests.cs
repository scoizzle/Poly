using System.Text.Json.Nodes;

using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.PlSql;
using Poly.Hosting;
using Poly.Hosting.Analyze;
using Poly.Hosting.Conversions;
using Poly.Mcp;

namespace Poly.Tests.Hosting;

public class DataContractToolTests {
    private static readonly AnalyzeQueries _queries = new(new RoslynCSharpFrontEnd(), new PlSqlPackageFrontEnd());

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

    private static AnalyzeRequest Request() => new(
        "consumer", null, ["schema.sql"], null, [], [], [], [], [], [], [], false, false, null, null, null, null,
        ProviderPaths: null, Boundary: null, AcrossBoundary: false, Consumers: null, Providers: null,
        Contract: "map.json", Dimensions: ["Nullability"], Tables: ["ODPT.REC"], Columns: ["NAME"]);

    private static async Task<string?> RefusalOf(string root, AnalyzeRequest request) {
        try {
            await new AnalyzeTool(_queries, new CodeRoot(root)).AnswerAsync(request, default);
            return null;
        }
        catch (AnalyzeRefusedException refusal) {
            return refusal.ErrorCode;
        }
    }

    [Test]
    public async Task Tool_ContractFiltersSchemaAndStructuredContentMatchTheCommand() {
        var root = Fixture();
        var page = await new AnalyzeTool(_queries, new CodeRoot(root)).AnswerAsync(Request(), default);
        var json = JsonNode.Parse(page.Json.GetRawText())!;
        var finding = json["findings"]!.AsArray().Single()!;
        await Assert.That((string)finding["member"]!).IsEqualTo("Demo.Rec.Name");
        await Assert.That((string)finding["factKind"]!).IsEqualTo("data-contract");
        await Assert.That((string)finding["dimension"]!).IsEqualTo("Nullability");
        await Assert.That((string)finding["table"]!).IsEqualTo("ODPT.REC");
        await Assert.That((string)finding["column"]!).IsEqualTo("NAME");
        await Assert.That(json["diagnostics"]!.AsArray().Count).IsEqualTo(json["findings"]!.AsArray().Count);
        await Assert.That((int)json["page"]!["total"]!).IsEqualTo(1);
        await Assert.That(page.Text).Contains("Findings: 1 matched, 4 found");
        var plain = JsonNode.Parse((await new AnalyzeTool(_queries, new CodeRoot(root)).AnswerAsync(
            Request() with { Contract = null, Schemas = [], Tables = [], Columns = [], Dimensions = [] }, default)).Json.GetRawText())!;
        var totals = json["coverage"]!["totals"]!;
        await Assert.That((int)totals["members"]!)
            .IsEqualTo((int)plain["coverage"]!["totals"]!["members"]! + 2)
            .Because("Id and Count were not counted by the front end; Name and Code already were");
        await Assert.That((int)totals["membersCovered"]!).IsEqualTo((int)totals["members"]! - 1)
            .Because("all four properties are searched; only the unknown local length is uncovered");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = AnalyzeCommand.Create(_queries).Parse([
            Path.Combine(root, "consumer"), "--schema", Path.Combine(root, "schema.sql"),
            "--contract", Path.Combine(root, "map.json"), "--dimension", "nullability",
            "--table", "ODPT.REC", "--column", "NAME", "--json",
        ]).Invoke(new() { Output = stdout, Error = stderr });
        await Assert.That(stderr.ToString()).IsEmpty();
        await Assert.That(exit).IsEqualTo(3);
        var expected = JsonNode.Parse(stdout.ToString())!.AsObject();
        var actual = json.AsObject();
        actual.Remove("page");
        await Assert.That(actual.ToJsonString()).IsEqualTo(expected.ToJsonString());
    }

    [Test]
    public async Task Tool_ContractPathIsConfinedAndBadInputsAreRefused() {
        var root = Fixture();
        var outside = HostingTestSupport.TempDir();
        File.WriteAllText(Path.Combine(outside, "map.json"), Map);
        Write(root, "malformed.json", "not json");
        Write(root, "unknown.json", """{"version":1,"contracts":[{"csharp":"Demo.Rec.Missing","column":"odpt.rec.id"}]}""");

        await Assert.That(await RefusalOf(root, Request() with { Contract = "../" + Path.GetFileName(outside) + "/map.json" }))
            .IsEqualTo("PATH_REFUSED");
        await Assert.That(await RefusalOf(root, Request() with { Contract = Path.Combine(outside, "map.json") }))
            .IsEqualTo("PATH_REFUSED");
        await Assert.That(await RefusalOf(root, Request() with { Contract = "missing.json" }))
            .IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(await RefusalOf(root, Request() with { Contract = "malformed.json" }))
            .IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(await RefusalOf(root, Request() with { Contract = "unknown.json" }))
            .IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(await RefusalOf(root, Request() with { Contract = " " }))
            .IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(await RefusalOf(root, Request() with { Contract = null }))
            .IsEqualTo("INVALID_ARGUMENT").Because("a C# package still refuses schema without a contract");
        await Assert.That(await RefusalOf(root, Request() with { Dimensions = ["sideways"] }))
            .IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(await RefusalOf(root, Request() with { Tables = [" "] }))
            .IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(await RefusalOf(root, Request() with { Columns = [""] }))
            .IsEqualTo("INVALID_ARGUMENT");

        await Assert.That(await RefusalOf(root, Request() with { Contract = null, Schemas = [] }))
            .IsNull();

        Write(root, "consumer/consumer.pks", "CREATE OR REPLACE PACKAGE consumer IS PROCEDURE P; END consumer; /");
        await Assert.That(await RefusalOf(root, Request() with {
            Path = "consumer/consumer.pks", Language = "plsql", Schemas = [], Contract = "map.json",
        })).IsEqualTo("INVALID_ARGUMENT");
    }

    [Test]
    public async Task Tool_ContractPagesWithCursorAndKeepsDiagnosticsAligned() {
        var root = Fixture();
        var tool = new AnalyzeTool(_queries, new CodeRoot(root));
        var request = Request() with { Contract = "map.json", Dimensions = [], Tables = [], Columns = [], Limit = 1 };
        var first = JsonNode.Parse((await tool.AnswerAsync(request, default)).Json.GetRawText())!;
        var cursor = (string?)first["page"]!["nextCursor"];
        await Assert.That(cursor).IsNotNull();
        await Assert.That(first["findings"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That(first["diagnostics"]!.AsArray().Count).IsEqualTo(1);
        var second = JsonNode.Parse((await tool.AnswerAsync(request with { Cursor = cursor }, default)).Json.GetRawText())!;
        await Assert.That(second["findings"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That(second["diagnostics"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That((int)second["page"]!["offset"]!).IsEqualTo(1);
    }
}
