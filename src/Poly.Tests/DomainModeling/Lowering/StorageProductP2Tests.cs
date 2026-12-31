using System.Text.RegularExpressions;

using Poly.Compilation;
using Poly.Extensions.CSharp;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Extensions.Storage.MySql;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// PR 2 of the Storage &amp; Product wave: schema-id enum order (#1329), quoted length
/// CHECKs (#1330), vendor-owned SQL dialects (#1331), selected-vendor host provider
/// (#1338) and one route table for Program.cs + demo.http (#1339).
/// </summary>
public class StorageProductP2Tests {
    private static CompileResult Compile(string poly) {
        var catalog = ProductCatalog.Catalog;
        var options = new SessionOptions(catalog, ProductCatalog.ImplicitIds);
        return new PolyCompiler(catalog, options).Compile(poly, "test.poly");
    }

    private static CompileResult CompileMySql(string poly) {
        var catalog = new LibraryCatalog()
            .With(new StorageFacetLibrary())
            .With(new MySqlLibrary(new DbContextArtifactContributor()))
            .WithTargetTypeSystem(CSharpTypeSystem.Shared);
        return new PolyCompiler(catalog, SessionOptions.Bare(catalog)).Compile(poly, "mysql.poly");
    }

    private static string DbContext(CompileResult result) =>
        result.Files!.Single(f => f.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;

    private static string Program(CompileResult result) =>
        result.Files!.Single(f => f.FileName == "Program.cs").Source;

    private static string DemoHttp(CompileResult result) =>
        result.Files!.Single(f => f.FileName == "demo.http").Source;

    [Test]
    public async Task KeywordNamedLengthColumn_EmitsQuotedLengthCheck() {
        var result = Compile("""
            domain T
            uses sqlite
            Item: entity {
              Group: Text length(3, 3)
            }
            """);

        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        await Assert.That(DbContext(result)).Contains(
            "length(CAST(\\\"group\\\" AS BLOB)) >= 3 AND length(\\\"group\\\") <= 3");
    }

    [Test]
    public async Task SqlServerCheckSql_UsesTSqlFunctionsAndSchemaScopedNames() {
        var result = Compile("""
            domain Checks
            uses sqlserver
            Item: entity {
              Code: Text length(2, 80)
              Qty: Number range(0, 100)
            }
            """);

        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        var db = DbContext(result);
        await Assert.That(db).Contains(
            "t.HasCheckConstraint(\"CK_Items_code_length\", \"DATALENGTH(\\\"code\\\") >= 2 AND LEN(\\\"code\\\" + N'.') - 1 <= 80\");");
        await Assert.That(db).Contains("t.HasCheckConstraint(\"CK_Items_qty\", \"\\\"qty\\\" >= 0 AND \\\"qty\\\" <= 100\");");
        await Assert.That(db).DoesNotContain("length(");
        await Assert.That(db).DoesNotContain("BLOB");
    }

    [Test]
    public async Task MySqlCheckSql_UsesBacktickIdentifiersAndMySqlLengthFunctions() {
        var result = CompileMySql("""
            domain Checks
            uses mysql
            Item: entity {
              Code: Text length(2, 80)
              Qty: Number range(0, 100)
            }
            """);

        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        var db = DbContext(result);
        await Assert.That(db).Contains(
            "t.HasCheckConstraint(\"CK_Items_code_length\", \"LENGTH(`code`) >= 2 AND CHAR_LENGTH(`code`) <= 80\");");
        await Assert.That(db).Contains("t.HasCheckConstraint(\"CK_Items_qty\", \"`qty` >= 0 AND `qty` <= 100\");");
        await Assert.That(db).DoesNotContain("length(");
    }

    [Test]
    public async Task SqlServerCheckNames_IncludeTheTableSoTwoTablesDoNotCollide() {
        var result = Compile("""
            domain Checks
            uses sqlserver
            A: entity { N: Number range(0, 10) }
            B: entity { N: Number range(0, 10) }
            """);

        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        var checks = Regex.Matches(DbContext(result), "HasCheckConstraint\\(\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value).OrderBy(n => n, StringComparer.Ordinal).ToList();
        await Assert.That(checks).IsEquivalentTo(["CK_As_n", "CK_Bs_n"]);
    }

    [Test]
    public async Task TextStoredNumericColumn_OnNonSqliteDialect_RefusesTheCheck() {
        var result = Compile("""
            domain Checks
            uses sqlserver
            Item: entity {
              Price: Decimal column("price", "nvarchar(50)") range(0, 100)
            }
            """);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Diagnostics.Any(d => d.IsError && d.Code == DiagnosticCodes.Refused)).IsTrue();
    }

    [Test]
    public async Task UsesSqlite_WithGenericDbmsPack_EmitsSqliteProvider() {
        var catalog = ProductCatalog.Catalog;
        var options = new SessionOptions(catalog, ProductCatalog.ImplicitIds);
        var compiled = new PolyCompiler(catalog, options).Compile("""
            domain Web
            uses sqlite
            uses http
            Item: public entity { Name: Text }
            """, "web.poly");
        await Assert.That(compiled.Succeeded).IsTrue()
            .Because(string.Join("; ", compiled.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        var program = Program(compiled);
        await Assert.That(program).Contains("UseSqlite");
        await Assert.That(program).DoesNotContain("UseInMemoryDatabase");
    }

    [Test]
    public async Task DemoHttp_EveryRequestMatchesAMappedProgramRoute() {
        var compiled = Compile("""
            domain Shop
            uses sqlite
            uses http
            Customer: public entity {
              Code: Text unique
              profile: owned Profile optional
            }
            Profile: public entity {
              Name: Text
              Touch: public action { assign Name to "x" }
            }
            Order: public entity {
              Ref: Text unique
              lines: many Line
            }
            Line: public entity {
              Qty: Number
              order: Order via lines
              Bump: public action { assign Qty to 2 }
            }
            """);
        await Assert.That(compiled.Succeeded).IsTrue()
            .Because(string.Join("; ", compiled.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        var program = Program(compiled);
        var demo = DemoHttp(compiled);
        var routes = Regex.Matches(program, "Map(Get|Post)\\(\"([^\"]+)\"")
            .Select(m => (Method: m.Groups[1].Value.ToUpperInvariant(), Template: m.Groups[2].Value))
            .ToList();
        await Assert.That(routes.Count).IsGreaterThan(0);
        var requests = demo.Split('\n')
            .Select(l => Regex.Match(l, "^(GET|POST) http://localhost:5201(/api/[^\\s]+)$"))
            .Where(m => m.Success)
            .Select(m => (Method: m.Groups[1].Value, Path: m.Groups[2].Value.Split('?')[0]))
            .ToList();
        await Assert.That(requests.Count).IsGreaterThan(0);
        foreach (var (method, path) in requests) {
            var matched = routes.Any(r => r.Method == method && TemplateMatches(r.Template, path));
            await Assert.That(matched).IsTrue().Because($"{method} {path}\n" + string.Join("\n", routes.Select(r => $"{r.Method} {r.Template}")));
        }
        // Owned to-one child: the action route has no per-child id segment.
        await Assert.That(demo).Contains("POST http://localhost:5201/api/customers/example-code/profile/touch");
        await Assert.That(demo).DoesNotContain("/profile/1/touch");
        await Assert.That(demo).DoesNotContain("GET http://localhost:5201/api/customers/example-code/profile/");
    }

    private static bool TemplateMatches(string template, string path) {
        var pattern = "^" + string.Join("/", template.Split('/').Select(segment =>
            segment.StartsWith('{') && segment.EndsWith('}')
                ? "[^/]+"
                : Regex.Escape(segment))) + "$";
        return Regex.IsMatch(path, pattern);
    }
}
