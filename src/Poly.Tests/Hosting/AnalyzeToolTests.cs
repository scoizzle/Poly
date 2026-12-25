using System.CommandLine;
using System.Text.Json.Nodes;

using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.PlSql;
using Poly.Hosting;
using Poly.Hosting.Analyze;
using Poly.Hosting.Conversions;
using Poly.Mcp;
using Poly.Mcp.Surface;
using Poly.Tests.PlSql;
using Poly.Tests.PlSql.Syntax;

namespace Poly.Tests.Hosting;

public class AnalyzeToolTests {
    private static readonly AnalyzeQueries _queries = new(new RoslynCSharpFrontEnd(), new PlSqlPackageFrontEnd());

    private static string Tree(params (string Path, string Text)[] files) {
        var directory = HostingTestSupport.TempDir();
        foreach (var (path, text) in files) {
            var file = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        return directory;
    }

    private static AnalyzeRequest Request(string path, params string[] schemas) =>
        new(path, null, schemas, null, [], [], [], [], [], [], [], false, false, null, null, null, null);

    private static async Task<JsonNode> Answer(CodeRoot root, AnalyzeRequest request) =>
        JsonNode.Parse((await new AnalyzeTool(_queries, root).AnswerAsync(request, default)).Json.GetRawText())!;

    private static Task<JsonNode> Answer(string root, AnalyzeRequest request) => Answer(new CodeRoot(root), request);

    private static async Task<string?> RefusalOf(CodeRoot root, AnalyzeRequest request) {
        try {
            await Answer(root, request);
            return null;
        }
        catch (AnalyzeRefusedException refusal) {
            return refusal.ErrorCode;
        }
    }

    private static Task<string?> RefusalOf(string root, AnalyzeRequest request) => RefusalOf(new CodeRoot(root), request);

    private static string Demo() => Tree(("db/demo_pkg.pkb", PlSqlFixtures.Demo), ("s.sql", PlSqlSchemaFixture.Ddl));

    [Test]
    [Arguments(1)]
    [Arguments(3)]
    [Arguments(1000)]
    public async Task Pages_TogetherAreTheCommandsJson(int limit) {
        var root = Demo();
        var stdout = new StringWriter();
        var exit = AnalyzeCommand.Create(_queries).Parse([Path.Combine(root, "db"), "--schema", Path.Combine(root, "s.sql"), "--json"])
            .Invoke(new() { Output = stdout });
        var expected = JsonNode.Parse(stdout.ToString())!.AsObject();
        await Assert.That(exit).IsEqualTo(3);

        var findings = new JsonArray();
        var diagnostics = new JsonArray();
        var entries = new JsonArray();
        string? cursor = null;
        do {
            var page = (await Answer(root, Request("db", "s.sql") with { Limit = limit, Cursor = cursor })).AsObject();
            await Assert.That((int)page["page"]!["offset"]!).IsEqualTo(findings.Count);
            await Assert.That((int)page["page"]!["entriesOffset"]!).IsEqualTo(entries.Count);
            await Assert.That(page["coverage"]!["entries"]!.AsArray().Count).IsLessThanOrEqualTo(limit);
            foreach (var finding in page["findings"]!.AsArray())
                findings.Add(finding!.DeepClone());
            foreach (var diagnostic in page["diagnostics"]!.AsArray())
                diagnostics.Add(diagnostic!.DeepClone());
            foreach (var entry in page["coverage"]!["entries"]!.AsArray())
                entries.Add(entry!.DeepClone());
            await Assert.That(page["diagnostics"]!.AsArray().Count).IsEqualTo(page["findings"]!.AsArray().Count);
            cursor = (string?)page["page"]!["nextCursor"];
            page.Remove("page");
            page["findings"] = expected["findings"]!.DeepClone();
            page["diagnostics"] = expected["diagnostics"]!.DeepClone();
            var expectedPage = expected.DeepClone().AsObject();
            expectedPage["coverage"]!["entries"] = page["coverage"]!["entries"]!.DeepClone();
            await Assert.That(page.ToJsonString()).IsEqualTo(expectedPage.ToJsonString()).Because("every non-listed part of the answer is identical on every page");
        } while (cursor is not null);

        await Assert.That(findings.Count).IsGreaterThan(0);
        await Assert.That(findings.ToJsonString()).IsEqualTo(expected["findings"]!.ToJsonString());
        await Assert.That(diagnostics.ToJsonString()).IsEqualTo(expected["diagnostics"]!.ToJsonString());
        await Assert.That(entries.ToJsonString()).IsEqualTo(expected["coverage"]!["entries"]!.ToJsonString());
    }

    [Test]
    public async Task Cursor_OfAnotherQueryOrChangedSource_IsRefused() {
        var root = Demo();
        var first = Request("db", "s.sql") with { Limit = 1 };
        var cursor = (string)(await Answer(root, first))["page"]!["nextCursor"]!;

        await Assert.That(await RefusalOf(root, first with { Cursor = cursor })).IsNull();
        await Assert.That(await RefusalOf(root, first with { Cursor = cursor, Severities = ["hint"] })).IsEqualTo("INVALID_ARGUMENT");
        foreach (var made in (string[])["", "1", "99" + cursor[1..], "0" + cursor[1..], "-1" + cursor[1..], cursor + ".1"])
            await Assert.That(await RefusalOf(root, first with { Cursor = made })).IsEqualTo("INVALID_ARGUMENT").Because(made);
        await File.AppendAllTextAsync(Path.Combine(root, "db", "demo_pkg.pkb"), "\n-- changed\n");
        await Assert.That(await RefusalOf(root, first with { Cursor = cursor })).IsEqualTo("INVALID_ARGUMENT");
    }

    [Test]
    public async Task Arguments_NoQueryTakes_AreRefused() {
        var root = Demo();
        AnalyzeRequest valid = Request("db", "s.sql");
        AnalyzeRequest[] invalid = [
            valid with { Limit = 0 }, valid with { Limit = 1001 }, valid with { Language = "cobol" }, valid with { Traits = ["sideways"] },
            valid with { Kinds = ["nope"] }, valid with { FactKinds = ["smell"] }, valid with { Severities = ["fatal"] },
            valid with { Path = "" }, valid with { Path = "a\0b" }, valid with { Path = "none" }, valid with { Path = "s.sql" },
            valid with { Language = "csharp" }, valid with { Schemas = ["none.sql"] }, valid with { Schemas = ["db/demo_pkg.pkb"] },
            valid with { LengthSemantics = "word" }, valid with { LengthSemantics = "" },
        ];
        foreach (var request in invalid)
            await Assert.That(await RefusalOf(root, request)).IsEqualTo("INVALID_ARGUMENT").Because(request.ToString());
    }

    [Test]
    public async Task Filters_ReachTheSameQueryAsTheCommand() {
        var root = Demo();
        AnalyzeRequest request = Request("db", "s.sql") with { FactKinds = ["conversion"], Severities = ["information"], Traits = ["Lossy"] };
        var page = await Answer(root, request);
        await Assert.That(page["findings"]!.AsArray().All(static finding =>
            (string)finding!["factKind"]! == "conversion" && (string)finding["severity"]! == "information")).IsTrue();

        var refused = await Answer(root, request with { FactKinds = ["failure-path"] });
        await Assert.That(refused["findings"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(refused["diagnostics"]!.AsArray().Count).IsEqualTo(0);
    }

    [Test]
    public async Task Path_OutsideTheRoot_IsRefusedWhetherItExistsOrNot() {
        var outer = Tree(("secret.pkb", PlSqlFixtures.Demo), ("s.sql", PlSqlSchemaFixture.Ddl), ("root/a.pkb", PlSqlFixtures.Demo), ("root-2/a.pkb", PlSqlFixtures.Demo));
        var root = Path.Combine(outer, "root");
        if (!OperatingSystem.IsWindows())
            File.CreateSymbolicLink(Path.Combine(outer, "loop.pkb"), "loop.pkb");
        foreach (var path in (string[])["..", "../secret.pkb", "../none.pkb", "../root-2/a.pkb", "x/../../secret.pkb", outer, Path.Combine(outer, "secret.pkb"), "/", "../loop.pkb"])
            await Assert.That(await RefusalOf(root, Request(path))).IsEqualTo("PATH_REFUSED").Because(path);
        await Assert.That(await RefusalOf(root, Request("a.pkb", "../s.sql"))).IsEqualTo("PATH_REFUSED");
    }

    [Test]
    public async Task Project_IsNeverEvaluated_WithoutOptIn() {
        var root = Tree(("App.csproj", "<Project"), ("src/a.cs", "class C { float F(long x) => x; }"));
        await Assert.That(await RefusalOf(root, Request("App.csproj"))).IsEqualTo("PATH_REFUSED");
        await Assert.That((int)(await Answer(root, Request("src")))["summary"]!["found"]!).IsEqualTo(1);
    }

    [Test]
    public async Task Project_WithOptIn_UsesItsEvaluatedOptionsAndRefusesEscapes() {
        const string source = """
            #if POLY_PROJECT
            public class C {
              public List<int> Items = new();
              public object M(string? s) => s;
              public float F(long x) => x;
            }
            #endif
            """;
        var outer = Tree(("secret.cs", "class S { }"), ("root/App.csproj", "<Project />"), ("root/src/a.cs", source));
        var root = Path.Combine(outer, "root");
        var evaluated = 0;
        var frameworks = new List<string?>();
        var codeRoot = new CodeRoot(root, allowProjectEvaluation: true, evaluateProject: (project, framework, _, _) => {
            evaluated++;
            frameworks.Add(framework);
            IReadOnlyList<string> documents = project.EndsWith("Bad.csproj", StringComparison.Ordinal) ? ["../secret.cs"] : ["src/a.cs"];
            return Task.FromResult(new ProjectEvaluation(
                documents, [typeof(object).Assembly.Location],
                new Dictionary<string, string> {
                    [RoslynCSharpFrontEnd.DefineConstantsOption] = "POLY_PROJECT",
                    [RoslynCSharpFrontEnd.NullableOption] = "enable",
                    [RoslynCSharpFrontEnd.GlobalUsingsOption] = "System.Collections.Generic",
                    [RoslynCSharpFrontEnd.OutputKindOption] = "library",
                }));
        });
        File.WriteAllText(Path.Combine(root, "Bad.csproj"), "<Project />");

        var answer = await Answer(codeRoot, Request("App.csproj") with { Framework = "net11.0" });

        await Assert.That(evaluated).IsEqualTo(1);
        await Assert.That(frameworks).IsEquivalentTo(new string?[] { "net11.0" });
        await Assert.That(answer["coverage"]!["entries"]!.AsArray().All(static entry =>
            (string?)entry!["code"] is not "CS0103" and not "CS0246" and not "CS8632")).IsTrue()
            .Because(answer["coverage"]!.ToJsonString());
        await Assert.That((int)answer["summary"]!["found"]!).IsGreaterThan(0);
        await Assert.That(await RefusalOf(codeRoot, Request("Bad.csproj"))).IsEqualTo("PATH_REFUSED");
        await Assert.That(await RefusalOf(codeRoot, Request("../secret.cs"))).IsEqualTo("PATH_REFUSED");
    }

    [Test]
    public async Task Summary_ReturnsCountsAndCoverageSummaryWithoutEntries() {
        var root = Demo();
        var tool = new AnalyzeTool(_queries, new CodeRoot(root));
        var answer = await tool.AnswerAsync(Request("db", "s.sql") with { Limit = 1, Summary = true }, default);

        var page = JsonNode.Parse(answer.Json.GetRawText())!;
        await Assert.That(page["findings"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(page["diagnostics"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(page["coverage"]!["entries"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That((int)page["coverage"]!["summary"]!["entries"]!).IsGreaterThan(0);
        await Assert.That((int)page["summary"]!["found"]!).IsGreaterThan(0);
        await Assert.That(page["page"]!["nextCursor"]).IsNull();
        await Assert.That(answer.Text).Contains("Coverage: partial");
        await Assert.That(answer.Text).DoesNotContain("Entries:");
    }

    [Test]
    public async Task Page_TextOmitsTheLedger_AndEntriesRespectLimit() {
        var root = Demo();
        var tool = new AnalyzeTool(_queries, new CodeRoot(root));
        var answer = await tool.AnswerAsync(Request("db", "s.sql") with { Limit = 1 }, default);

        var page = JsonNode.Parse(answer.Json.GetRawText())!;
        await Assert.That(page["findings"]!.AsArray().Count).IsLessThanOrEqualTo(1);
        await Assert.That(page["coverage"]!["entries"]!.AsArray().Count).IsLessThanOrEqualTo(1);
        await Assert.That(answer.Text).Contains("Coverage: partial");
        await Assert.That(answer.Text).DoesNotContain("Entries:");
    }

    [Test]
    public async Task References_InsideTheRoot_ArePassedToTheFrontEnd_AndOutsideRefused() {
        var root = Tree(("lib/Poly.Compilation.dll", "placeholder"), ("src/a.cs", """
            public class C {
                public object Kind() => typeof(Poly.Compilation.HostCompilation);
            }
            """));
        File.Copy(typeof(Poly.Compilation.HostCompilation).Assembly.Location, Path.Combine(root, "lib", "Poly.Compilation.dll"), overwrite: true);

        var plain = await Answer(root, Request("src"));
        await Assert.That(plain["coverage"]!["entries"]!.AsArray().Any(static entry =>
            (string)entry!["kind"]! == "UnresolvedReferences"
            || (string)entry["code"]! == "CS0234" || (string)entry["code"]! == "CS0246")).IsTrue();

        var withReference = await Answer(root, Request("src") with { References = ["lib/Poly.Compilation.dll"] });
        await Assert.That(withReference["coverage"]!["entries"]!.AsArray().Any(static entry =>
            (string)entry!["code"]! is "CS0234" or "CS0246")).IsFalse().Because(withReference["coverage"]!.ToJsonString());
        await Assert.That(await RefusalOf(root, Request("src") with { References = ["../secret.dll"] })).IsEqualTo("PATH_REFUSED");
        await Assert.That(await RefusalOf(root, Request("src") with { References = [""] })).IsEqualTo("INVALID_ARGUMENT");
    }

    [Test]
    public async Task ReferenceDirectory_LinkOutsideTheRoot_IsRefused() {
        if (OperatingSystem.IsWindows())
            return;
        var outer = Tree(("secret.dll", "x"), ("root/lib/ok.dll", "x"), ("root/lib/linked.dll", "x"), ("root/src/a.cs", "class C { }"));
        var root = Path.Combine(outer, "root");
        File.Copy(typeof(Poly.Compilation.HostCompilation).Assembly.Location, Path.Combine(outer, "secret.dll"), overwrite: true);
        File.Delete(Path.Combine(root, "lib", "linked.dll"));
        File.CreateSymbolicLink(Path.Combine(root, "lib", "linked.dll"), Path.Combine(outer, "secret.dll"));

        await Assert.That(await RefusalOf(root, Request("src") with { References = ["lib"] })).IsEqualTo("PATH_REFUSED");
    }

    [Test]
    public async Task Cursor_OfAnotherReferenceSet_IsRefused() {
        var root = Tree(("lib/Poly.Compilation.dll", "placeholder"), ("src/a.cs", "public class C { public object Kind() => typeof(Poly.Compilation.HostCompilation); }"));
        File.Copy(typeof(Poly.Compilation.HostCompilation).Assembly.Location, Path.Combine(root, "lib", "Poly.Compilation.dll"), overwrite: true);
        var first = Request("src") with { Limit = 1 };
        var answer = await Answer(root, first);
        var cursor = (string?)answer["page"]!["nextCursor"];
        if (cursor is null)
            return;
        await Assert.That(await RefusalOf(root, first with { Cursor = cursor, References = ["lib/Poly.Compilation.dll"] })).IsEqualTo("INVALID_ARGUMENT");
    }

    [Test]
    public async Task Tool_PublishesItsContract() {
        var tool = AnalyzeMcpTool.Create(static (_, _) => throw new InvalidOperationException());

        var published = tool.ProtocolTool;
        await Assert.That((published.Name, published.Annotations!.ReadOnlyHint, published.Annotations.OpenWorldHint, published.OutputSchema is not null))
            .IsEqualTo(("poly_analyze", true, false, true));
        await Assert.That(string.Join(' ', ArgumentSpecCatalog.Map(published.Name, published.InputSchema)
            .Select(static argument => $"{argument.Name}{(argument.Required ? "!" : "")}:{string.Join('|', argument.JsonTypes.Order(StringComparer.Ordinal))}")))
            .IsEqualTo("path!:string language:null|string framework:null|string schema:array|null lengthSemantics:null|string kind:array|null site:array|null category:array|null trait:array|null "
                + "severity:array|null member:array|null fact:array|null implicitOnly:boolean lossy:boolean from:null|string to:null|string limit:integer|null cursor:null|string "
                + "providerPaths:array|null boundary:null|string acrossBoundary:boolean consumer:array|null provider:array|null "
                + "contract:null|string dimension:array|null table:array|null column:array|null references:array|null summary:boolean");
        await Assert.That(published.Description).Contains("untrusted");
        await Assert.That(published.Description).Contains("nothing is written or run");
        await Assert.That(PolySurfaceTools.McpTools().Select(static own => own.ProtocolTool.Name)).DoesNotContain(published.Name);

        var evaluating = AnalyzeMcpTool.Create(static (_, _) => throw new InvalidOperationException(), allowProjectEvaluation: true).ProtocolTool;
        await Assert.That((evaluating.Annotations!.ReadOnlyHint, evaluating.Annotations.IdempotentHint, evaluating.Annotations.OpenWorldHint))
            .IsEqualTo((false, false, true));
        await Assert.That(evaluating.Description).Contains("build targets");
        await Assert.That(evaluating.Description).Contains("outside the code root");
    }
}
