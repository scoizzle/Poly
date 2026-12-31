using System.Text.Json.Nodes;

using Poly.Extensions.PlSql;
using Poly.Hosting;
using Poly.Hosting.Analyze;
using Poly.Hosting.Conversions;
using Poly.Mcp;
using Poly.Mcp.Surface;

namespace Poly.Tests.Hosting;

/// <summary>The NULL-trap codes through the <c>poly analyze</c> command and the <c>poly_analyze</c> tool answer.</summary>
public sealed class PlSqlNullTrapSurfaceTests {
    private const string Schema = """
        CREATE TABLE accounts (
          acct_id NUMBER(10) NOT NULL,
          status VARCHAR2(10),
          code VARCHAR2(10) NOT NULL
        );
        CREATE TABLE transfers (
          transfer_id NUMBER(10) NOT NULL,
          acct_id NUMBER(10)
        );
        """;

    private const string Package = """
        CREATE PROCEDURE p IS
          v accounts.status%TYPE;
          n NUMBER;
        BEGIN
          UPDATE accounts SET status = 'Y' WHERE status <> 'X';
          DELETE FROM accounts WHERE acct_id NOT IN (SELECT acct_id FROM transfers);
          IF v <> 'X' THEN NULL; END IF;
        END;
        /
        """;

    private static string Tree() {
        var root = HostingTestSupport.TempDir();
        File.WriteAllText(Path.Combine(root, "schema.sql"), Schema);
        File.WriteAllText(Path.Combine(root, "pkg.pkb"), Package);
        return root;
    }

    [Test]
    public async Task AnalyzeCommand_ReportsNullTrapFindingsAndDiagnostics() {
        var root = Tree();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(["analyze", Path.Combine(root, "pkg.pkb"), "--lang", "plsql",
            "--schema", Path.Combine(root, "schema.sql"), "--json"], TextReader.Null, false, stdout, stderr);
        await Assert.That(stderr.ToString()).IsEmpty();
        await Assert.That(exit).IsEqualTo(0);
        var json = JsonNode.Parse(stdout.ToString())!;
        var findings = json["findings"]!.AsArray();
        await Assert.That(string.Join(',', findings.Select(static finding => (string)finding!["code"]!).Order()))
            .IsEqualTo("FLP0006,FLP0008,FLP0010");
        await Assert.That(json["diagnostics"]!.AsArray().Any(static diagnostic =>
            (string)diagnostic!["code"]! == "FLP0010" && (string)diagnostic["severity"]! == "hint")).IsTrue();
        await Assert.That(findings.Any(static finding =>
            (string)finding!["code"]! == "FLP0008" && (string)finding["severity"]! == "information"
            && (string)finding["site"]! == "plsql.sql.nullable-column-comparison")).IsTrue();
    }

    [Test]
    public async Task AnalyzeTool_ReportsAndFiltersNullTrapFindings() {
        var root = Tree();
        var queries = new AnalyzeQueries(new PlSqlPackageFrontEnd());
        var tool = new AnalyzeTool(queries, new CodeRoot(root));
        var answer = await tool.AnswerAsync(new AnalyzeRequest("pkg.pkb", "plsql", ["schema.sql"], null), default);
        var json = JsonNode.Parse(answer.Json.GetRawText())!;
        await Assert.That(json["findings"]!.AsArray().Any(static finding =>
            (string)finding!["code"]! == "FLP0006" && (string)finding["kind"]! == "NullNotInSubquery")).IsTrue();

        var filtered = await tool.AnswerAsync(new AnalyzeRequest("pkg.pkb", "plsql", ["schema.sql"], null,
            Filter: new AnalyzeFilterRequest(Kind: ["NullableVariableComparison"])), default);
        var filteredJson = JsonNode.Parse(filtered.Json.GetRawText())!;
        var only = filteredJson["findings"]!.AsArray().Single();
        await Assert.That((string)only!["code"]!).IsEqualTo("FLP0010");
        await Assert.That((string)only["site"]!).IsEqualTo("plsql.if.nullable-variable-comparison");
    }
}
