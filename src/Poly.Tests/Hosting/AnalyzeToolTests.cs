using System.CommandLine;
using System.Text.Json;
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
        new(path, null, schemas, null);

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
        await Assert.That(await RefusalOf(root, first with { Cursor = cursor, Filter = new AnalyzeFilterRequest(Trait: ["Lossy"]) })).IsEqualTo("INVALID_ARGUMENT");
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
            valid with { Limit = 0 }, valid with { Limit = 1001 }, valid with { Language = "cobol" }, valid with { Filter = new AnalyzeFilterRequest(Trait: ["sideways"]) },
            valid with { Filter = new AnalyzeFilterRequest(Kind: ["nope"]) }, valid with { Filter = new AnalyzeFilterRequest(Fact: ["smell"]) },
            valid with { Filter = new AnalyzeFilterRequest(Site: [""]) },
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
        AnalyzeRequest request = Request("db", "s.sql") with { Filter = new AnalyzeFilterRequest(Fact: ["conversion"], Trait: ["Lossy"]) };
        var page = await Answer(root, request);
        await Assert.That(page["findings"]!.AsArray().All(static finding =>
            (string)finding!["factKind"]! == "conversion" && finding["traits"]!.AsArray().Any(static trait => (string)trait! == "Lossy"))).IsTrue();

        var refused = await Answer(root, request with { Filter = new AnalyzeFilterRequest(Fact: ["failure-path"]) });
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
    public async Task ExhaustedFindingsPage_DoesNotClaimAFindingRangePastTheTotal() {
        var root = Tree(("a.cs", """
            unsafe class C {
                void M(byte b, int* p) { long x = *p; long y = *p; fixed (int* q = new int[b]) { } }
                float F(long v) => v;
            }
            """));
        var probe = await Answer(root, Request("a.cs"));
        var total = (int)probe["page"]!["total"]!;
        var entriesTotal = (int)probe["page"]!["entriesTotal"]!;
        await Assert.That(total).IsGreaterThan(0);
        await Assert.That(entriesTotal).IsGreaterThan(total);

        var first = await Answer(root, Request("a.cs") with { Limit = total });
        var cursor = (string?)first["page"]!["nextCursor"];
        await Assert.That(cursor).IsNotNull();

        var second = await new AnalyzeTool(_queries, new CodeRoot(root))
            .AnswerAsync(Request("a.cs") with { Limit = total, Cursor = cursor }, default);

        await Assert.That(second.Text).DoesNotContain($"findings {total + 1} to {total} of {total}");
        await Assert.That(second.Text).DoesNotContain("findings ");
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
        await Assert.That(cursor).IsNotNull().Because(answer.ToJsonString());
        await Assert.That(await RefusalOf(root, first with { Cursor = cursor, References = ["lib/Poly.Compilation.dll"] })).IsEqualTo("INVALID_ARGUMENT");
    }

    [Test]
    public async Task Nested_Filter_And_Contracts_Objects_Are_Parsed_FailClosed() {
        using var filterDoc = JsonDocument.Parse("""{"fact":["conversion"],"kind":["Numeric"],"trait":["Lossy"],"site":["assignment"],"implicitOnly":true,"from":"NUMBER","to":"VARCHAR2"}""");
        var filter = AnalyzeMcpTool.ParseFilter(filterDoc.RootElement)!;
        await Assert.That(filter.Fact).IsEquivalentTo(new[] { "conversion" });
        await Assert.That(filter.Kind).IsEquivalentTo(new[] { "Numeric" });
        await Assert.That(filter.Trait).IsEquivalentTo(new[] { "Lossy" });
        await Assert.That(filter.Site).IsEquivalentTo(new[] { "assignment" });
        await Assert.That(filter.ImplicitOnly).IsTrue();
        await Assert.That(filter.From).IsEqualTo("NUMBER");
        await Assert.That(filter.To).IsEqualTo("VARCHAR2");
        await Assert.That(AnalyzeMcpTool.ParseFilter(null)).IsNull();
        using (var nullDoc = JsonDocument.Parse("null"))
            await Assert.That(AnalyzeMcpTool.ParseFilter(nullDoc.RootElement)).IsNull();

        using var contractsDoc = JsonDocument.Parse("""{"contract":"map.json","providerPaths":["provider"],"acrossBoundary":true,"boundary":"edges.json"}""");
        var contracts = AnalyzeMcpTool.ParseContracts(contractsDoc.RootElement)!;
        await Assert.That(contracts.Contract).IsEqualTo("map.json");
        await Assert.That(contracts.ProviderPaths).IsEquivalentTo(new[] { "provider" });
        await Assert.That(contracts.AcrossBoundary).IsTrue();
        await Assert.That(contracts.Boundary).IsEqualTo("edges.json");

        foreach (var invalid in (string[])["{}", "[]", """{"sideways":true}""", """{"fact":[]}""", """{"fact":"conversion"}""", """{"fact":[1]}""", """{"fact":[""]}""", """{"from":""}""", """{"implicitOnly":"yes"}"""]) {
            using var doc = JsonDocument.Parse(invalid);
            var raised = false;
            try {
                AnalyzeMcpTool.ParseFilter(doc.RootElement);
            }
            catch (AnalyzeRefusedException refusal) {
                raised = true;
                await Assert.That(refusal.ErrorCode).IsEqualTo("INVALID_ARGUMENT").Because(invalid);
            }
            await Assert.That(raised).IsTrue().Because(invalid);
        }
        foreach (var invalid in (string[])["{}", "[]", """{"table":"T"}""", """{"contract":""}""", """{"providerPaths":[1]}""", """{"acrossBoundary":1}"""]) {
            using var doc = JsonDocument.Parse(invalid);
            var raised = false;
            try {
                AnalyzeMcpTool.ParseContracts(doc.RootElement);
            }
            catch (AnalyzeRefusedException refusal) {
                raised = true;
                await Assert.That(refusal.ErrorCode).IsEqualTo("INVALID_ARGUMENT").Because(invalid);
            }
            await Assert.That(raised).IsTrue().Because(invalid);
        }
    }

    [Test]
    public async Task Conversion_Only_Filter_Implies_FactConversion() {
        var root = Demo();
        var page = await Answer(root, Request("db", "s.sql") with { Filter = new AnalyzeFilterRequest(From: "NUMBER") });
        await Assert.That(page["findings"]!.AsArray().All(static finding => (string)finding!["factKind"]! == "conversion")).IsTrue();
        await Assert.That(page["findings"]!.AsArray().Count).IsGreaterThan(0);
    }

    [Test]
    public async Task Conversion_Shaped_Filters_ExpandUndiagnosedConversions() {
        var root = Tree(("src/Conv.cs", """
            public class Conv {
                public long Widen(int x) => x;
                public float Narrow(double d) => (float)d;
                public int NarrowShort(short s) => s;
            }
            """));
        var all = (await Answer(root, Request("src") with { Filter = new AnalyzeFilterRequest(Fact: ["conversion"]) }))["findings"]!.AsArray();

        async Task AssertFilter(string label, AnalyzeFilterRequest filter, Func<JsonNode, bool> expected) {
            var page = await Answer(root, Request("src") with { Filter = filter });
            var findings = page["findings"]!.AsArray();
            var expect = all.Where(finding => expected(finding!)).ToList();
            await Assert.That(expect.Count).IsGreaterThan(0).Because(label);
            await Assert.That(findings.Count).IsEqualTo(expect.Count).Because(label).Because(page.ToJsonString());
            await Assert.That(findings.All(finding => (string)finding!["factKind"]! == "conversion")).IsTrue().Because(label);
            await Assert.That((int)page["summary"]!["matched"]!).IsEqualTo(expect.Count).Because(label);
            await Assert.That((int)page["summary"]!["found"]!).IsEqualTo(all.Count).Because(label);
            var ids = findings.Select(finding => (string)finding!["id"]!).ToHashSet(StringComparer.Ordinal);
            await Assert.That(ids.SetEquals(expect.Select(finding => (string)finding!["id"]!))).IsTrue().Because(label);
        }

        await AssertFilter("trait Lossy", new AnalyzeFilterRequest(Trait: ["Lossy"]),
            finding => finding["traits"]!.AsArray().Any(trait => (string)trait! == "Lossy"));
        await AssertFilter("kind Numeric", new AnalyzeFilterRequest(Kind: ["Numeric"]),
            finding => (string)finding["kind"]! == "Numeric");
        await AssertFilter("site return", new AnalyzeFilterRequest(Site: ["return"]),
            finding => (string)finding["site"]! == "return");
        await AssertFilter("site cast", new AnalyzeFilterRequest(Site: ["cast"]),
            finding => (string)finding["site"]! == "cast");
    }

    [Test]
    public async Task Tool_PublishesItsContract() {
        var tool = AnalyzeMcpTool.Create(static (_, _) => throw new InvalidOperationException());

        var published = tool.ProtocolTool;
        await Assert.That((published.Name, published.Annotations!.ReadOnlyHint, published.Annotations.IdempotentHint, published.Annotations.OpenWorldHint, published.Annotations.DestructiveHint, published.OutputSchema is not null))
            .IsEqualTo(("poly_analyze", true, true, false, false, true));
        await Assert.That(string.Join(' ', ArgumentSpecCatalog.Map(published.Name, published.InputSchema)
            .Select(static argument => $"{argument.Name}{(argument.Required ? "!" : "")}:{string.Join('|', argument.JsonTypes.Order(StringComparer.Ordinal))}")))
            .IsEqualTo("path!:string language:null|string framework:null|string schema:array|null lengthSemantics:null|string filter:null|object contracts:null|object "
                + "references:array|null limit:integer|null cursor:null|string summary:boolean");
        var filter = published.InputSchema.GetProperty("properties").GetProperty("filter");
        await Assert.That(string.Join(',', filter.GetProperty("properties").EnumerateObject().Select(static property => property.Name).Order(StringComparer.Ordinal)))
            .IsEqualTo("fact,from,implicitOnly,kind,site,to,trait");
        var contracts = published.InputSchema.GetProperty("properties").GetProperty("contracts");
        await Assert.That(string.Join(',', contracts.GetProperty("properties").EnumerateObject().Select(static property => property.Name).Order(StringComparer.Ordinal)))
            .IsEqualTo("acrossBoundary,boundary,contract,providerPaths");
        foreach (var name in (string[])["package", "producer", "summary", "findings", "diagnostics", "coverage", "page", "ok", "errorCode", "data", "next", "state"])
            await Assert.That(published.OutputSchema!.Value.GetProperty("properties").TryGetProperty(name, out _)).IsTrue().Because(name);
        await Assert.That(published.Description).Contains("untrusted");
        await Assert.That(published.Description).Contains("nothing is written or run");
        await Assert.That(PolySurfaceTools.McpTools().Select(static own => own.ProtocolTool.Name)).DoesNotContain(published.Name);

        var evaluating = AnalyzeMcpTool.Create(static (_, _) => throw new InvalidOperationException(), allowProjectEvaluation: true).ProtocolTool;
        await Assert.That((evaluating.Annotations!.ReadOnlyHint, evaluating.Annotations.IdempotentHint, evaluating.Annotations.OpenWorldHint, evaluating.Annotations.DestructiveHint))
            .IsEqualTo((false, false, true, false));
        await Assert.That(evaluating.Description).Contains("build targets");
        await Assert.That(evaluating.Description).Contains("outside the code root");
    }
}