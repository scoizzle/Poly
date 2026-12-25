using System.Text.Json;
using System.Text.Json.Nodes;

using ModelContextProtocol.Server;

using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.PlSql;
using Poly.Hosting;
using Poly.Hosting.Conversions;
using Poly.Mcp;
using Poly.Mcp.Surface;
using Poly.Tests.PlSql;
using Poly.Tests.PlSql.Syntax;

namespace Poly.Tests.Hosting;

/// <summary>What <c>poly_conversions</c> answers and what it refuses to read. The wire is
/// <c>Poly.IntegrationTests.Mcp.ConversionsToolTests</c>' job.</summary>
public class PolyConversionsToolTests {
    private static readonly ConversionQueries _queries = new(new RoslynCSharpFrontEnd(), new PlSqlPackageFrontEnd());

    private static string Tree(params (string Path, string Text)[] files) {
        var directory = HostingTestSupport.TempDir();
        foreach (var (path, text) in files) {
            var file = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        return directory;
    }

    private static ConversionsRequest Request(string path, params string[] schemas) =>
        new(path, null, schemas, null, false, [], [], [], null, null, null, null);

    private static async Task<JsonNode> Answer(CodeRoot root, ConversionsRequest request) =>
        JsonNode.Parse((await new ConversionsTool(_queries, root).AnswerAsync(request, default)).Json.GetRawText())!;

    private static Task<JsonNode> Answer(string root, ConversionsRequest request) => Answer(new CodeRoot(root), request);

    /// <summary>The refusal's code, or null when there is an answer.</summary>
    private static async Task<string?> RefusalOf(CodeRoot root, ConversionsRequest request) {
        try {
            await Answer(root, request);
            return null;
        }
        catch (ConversionsRefusedException refusal) {
            return refusal.ErrorCode;
        }
    }

    private static Task<string?> RefusalOf(string root, ConversionsRequest request) => RefusalOf(new CodeRoot(root), request);

    private static string Demo() => Tree(("db/demo_pkg.pkb", PlSqlFixtures.Demo), ("s.sql", PlSqlSchemaFixture.Ddl));

    [Test]
    [Arguments(1)]
    [Arguments(4)]
    [Arguments(11)]
    [Arguments(1000)]
    public async Task Pages_TogetherAreTheCommandsJson(int limit) {
        var root = Demo();
        var stdout = new StringWriter();
        ConversionsCommand.Create(_queries).Parse([Path.Combine(root, "db"), "--schema", Path.Combine(root, "s.sql"), "--json"])
            .Invoke(new() { Output = stdout });
        var expected = JsonNode.Parse(stdout.ToString())!.AsObject();

        var listed = new JsonArray();
        var entries = new JsonArray();
        string? cursor = null;
        do {
            var page = (await Answer(root, Request("db", "s.sql") with { Limit = limit, Cursor = cursor })).AsObject();
            await Assert.That((int)page["page"]!["offset"]!).IsEqualTo(listed.Count);
            await Assert.That((int)page["page"]!["entriesOffset"]!).IsEqualTo(entries.Count);
            await Assert.That(page["coverage"]!["entries"]!.AsArray().Count).IsLessThanOrEqualTo(limit);
            foreach (var fact in page["conversions"]!.AsArray())
                listed.Add(fact!.DeepClone());
            foreach (var entry in page["coverage"]!["entries"]!.AsArray())
                entries.Add(entry!.DeepClone());
            cursor = (string?)page["page"]!["nextCursor"];
            page.Remove("page");
            page["conversions"] = expected["conversions"]!.DeepClone();
            var expectedPage = expected.DeepClone().AsObject();
            expectedPage["coverage"]!["entries"] = page["coverage"]!["entries"]!.DeepClone();
            expectedPage["coverage"]!["summary"] = page["coverage"]!["summary"]!.DeepClone();
            await Assert.That(JsonNode.DeepEquals(page, expectedPage)).IsTrue().Because("every non-listed part of the answer is identical on every page");
        } while (cursor is not null);

        await Assert.That(listed.Count).IsEqualTo(11);
        await Assert.That(listed.ToJsonString()).IsEqualTo(expected["conversions"]!.ToJsonString());
        await Assert.That(entries.ToJsonString()).IsEqualTo(expected["coverage"]!["entries"]!.ToJsonString());
    }

    [Test]
    public async Task Cursor_OfAnotherQueryOrChangedSource_IsRefused() {
        var root = Demo();
        var first = Request("db", "s.sql") with { Limit = 4 };
        var cursor = (string)(await Answer(root, first))["page"]!["nextCursor"]!;

        await Assert.That(await RefusalOf(root, first with { Cursor = cursor })).IsNull();
        await Assert.That(await RefusalOf(root, first with { Cursor = cursor, From = "NUMBER" })).IsEqualTo("INVALID_ARGUMENT");
        foreach (var made in (string[])["", "4", "99" + cursor[1..], "0" + cursor[1..], "-4" + cursor[1..], cursor + ".1"])
            await Assert.That(await RefusalOf(root, first with { Cursor = made })).IsEqualTo("INVALID_ARGUMENT").Because(made);
        await File.AppendAllTextAsync(Path.Combine(root, "db", "demo_pkg.pkb"), "\n-- changed\n");
        await Assert.That(await RefusalOf(root, first with { Cursor = cursor })).IsEqualTo("INVALID_ARGUMENT");
    }

    [Test]
    public async Task Arguments_NoQueryTakes_AreRefused() {
        var root = Demo();
        ConversionsRequest valid = Request("db", "s.sql");
        ConversionsRequest[] invalid = [
            valid with { Limit = 0 }, valid with { Limit = 1001 }, valid with { Language = "cobol" }, valid with { Traits = ["sideways"] },
            valid with { Path = "" }, valid with { Path = "a\0b" }, valid with { Path = "none" }, valid with { Path = "s.sql" },
            valid with { Language = "csharp" }, valid with { Schemas = ["none.sql"] }, valid with { Schemas = ["db/demo_pkg.pkb"] },
            valid with { LengthSemantics = "word" }, valid with { LengthSemantics = "" },
        ];
        foreach (var request in invalid)
            await Assert.That(await RefusalOf(root, request)).IsEqualTo("INVALID_ARGUMENT").Because(request.ToString());
    }

    [Test]
    [Arguments(null, 0)]
    [Arguments("byte", 0)]
    [Arguments("char", 1)]
    public async Task LengthSemantics_IsWhatALengthWithoutAUnitCounts(string? semantics, int expected) {
        var root = Tree(("a.prc", "CREATE PROCEDURE p IS v VARCHAR2(9); w VARCHAR2(9 BYTE); BEGIN w := v; END;\n/\n"));

        var answer = await Answer(root, Request("a.prc") with { LengthSemantics = semantics });

        await Assert.That((int)answer["summary"]!["found"]!).IsEqualTo(expected);
    }

    [Test]
    public async Task Path_InsideTheRoot_IsReadHoweverItIsWritten() {
        var root = Demo();
        foreach (var path in (string[])["db", "./db/../db/", Path.Combine(root, "db"), "db/demo_pkg.pkb"])
            await Assert.That((int)(await Answer(root, Request(path, Path.Combine(root, "s.sql"))))["summary"]!["found"]!).IsEqualTo(11).Because(path);
        await Assert.That(await RefusalOf(Path.Combine(root, "db"), Request("."))).IsNull();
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
        await Assert.That(await RefusalOf(root, Request("a.pkb", "../none.sql"))).IsEqualTo("PATH_REFUSED");
    }

    [Test]
    public async Task Link_OutOfTheRoot_IsRefusedWhereverItIs() {
        if (OperatingSystem.IsWindows())
            return; // creating a link there needs a privilege
        var outer = Tree(("out/secret.pkb", PlSqlFixtures.Demo), ("out/deep/x.pkb", ""), ("out/s.sql", PlSqlSchemaFixture.Ddl), ("out/P.props", "<Project />"),
            ("root/a.pkb", PlSqlFixtures.Demo), ("root/files/a.pkb", ""), ("root/cs/a.cs", ""), ("root/links/keep.txt", ""));
        var root = Path.Combine(outer, "root");
        void Link(string at, string target) => File.CreateSymbolicLink(Path.Combine(root, at), target);
        Link("file.pkb", "../out/secret.pkb");
        Link("absolute.pkb", Path.Combine(outer, "out", "secret.pkb"));
        Link("directory", "../out");
        Link("again", "directory");
        Link("deep", "../out/deep");
        Link("s.sql", "../out/s.sql");
        Link("files/listed.pkb", "../../out/secret.pkb");
        Link("cs/Directory.Build.props", "../../out/P.props");
        Link("loop.pkb", "loop.pkb");
        Link("inside.pkb", "links/../a.pkb");

        foreach (var path in (string[])["file.pkb", "absolute.pkb", "directory", "directory/secret.pkb", "again/secret.pkb", "directory/none", "deep/../secret.pkb", "directory/../root-2/a.pkb", "files", "cs", "."])
            await Assert.That(await RefusalOf(root, Request(path) with { Language = path == "." ? "plsql" : null })).IsEqualTo("PATH_REFUSED").Because(path);
        await Assert.That(await RefusalOf(root, Request("a.pkb", "s.sql"))).IsEqualTo("PATH_REFUSED");
        await Assert.That(await RefusalOf(root, Request("loop.pkb"))).IsEqualTo("PATH_REFUSED");
        await Assert.That(await RefusalOf(root, Request("inside.pkb"))).IsNull();
        await Assert.That(await RefusalOf(root, Request("directory/../a.pkb"))).IsEqualTo("PATH_REFUSED").Because("the operating system goes up from the link's target");
    }

    // A package path has one separator, so the reader would take the backslash of such a name for one.
    [Test]
    [Arguments("..\\secret.pkb")]
    [Arguments("a\\..\\..\\secret.pkb")]
    [Arguments("link\\secret.pkb")]
    [Arguments("..\\secret.cs")]
    public async Task Name_ThatHoldsABackslash_LeadsNowhereElse(string name) {
        if (OperatingSystem.IsWindows())
            return; // no name there holds one
        var outer = Tree(("secret.pkb", PlSqlFixtures.Demo), ("secret.cs", "class C { long F = 1; }"), ("root/keep.txt", ""));
        var root = Path.Combine(outer, "root");
        await File.WriteAllTextAsync(Path.Combine(root, name), "");
        Directory.CreateSymbolicLink(Path.Combine(root, "link"), "..");

        await Assert.That(await RefusalOf(root, Request("."))).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(await RefusalOf(root, Request(name))).IsEqualTo("INVALID_ARGUMENT");
    }

    [Test]
    [Arguments("C:a.cs")]
    [Arguments("C:db/a.cs")]
    [Arguments(" /a.cs")]
    public async Task Name_NoPackagePathCanHold_IsTheCallersError(string name) {
        if (OperatingSystem.IsWindows())
            return; // no name there is like these
        var root = Tree((name, "class C { }"));

        await Assert.That(await RefusalOf(root, Request(name.StartsWith(' ') ? " /../ " : "."))).IsEqualTo("INVALID_ARGUMENT");
        var stderr = new StringWriter();
        await Assert.That(PolyApp.Run(["conversions", name.StartsWith(' ') ? Path.Combine(root, " ") : root], TextReader.Null, false, new StringWriter(), stderr)).IsEqualTo(1);
    }

    [Test]
    public async Task Schema_ThatIsALinkInTheListedDirectory_IsNoDocument() {
        if (OperatingSystem.IsWindows())
            return; // creating a link there needs a privilege
        var root = Tree(("db/demo_pkg.pkb", PlSqlFixtures.Demo), ("tables.sql", PlSqlSchemaFixture.Ddl));
        File.CreateSymbolicLink(Path.Combine(root, "db", "s.sql"), "../tables.sql");

        var answer = await Answer(root, Request("db", "db/s.sql"));

        await Assert.That((int)answer["coverage"]!["totals"]!["documents"]!).IsEqualTo(1);
        await Assert.That((int)answer["summary"]!["found"]!).IsEqualTo(11);
    }

    [Test]
    public async Task Root_ThatIsALink_HoldsWhatItLeadsTo() {
        if (OperatingSystem.IsWindows())
            return; // creating a link there needs a privilege
        var outer = Tree(("real/a.pkb", PlSqlFixtures.Demo));
        var link = Path.Combine(outer, "link");
        Directory.CreateSymbolicLink(link, "real");

        await Assert.That(await RefusalOf(link, Request("a.pkb"))).IsNull();
        await Assert.That(await RefusalOf(link, Request(Path.Combine(link, "a.pkb")))).IsNull();
        await Assert.That(() => new CodeRoot(Path.Combine(outer, "none"))).Throws<PackageInputException>();
        await Assert.That(() => new CodeRoot(Path.Combine(outer, "real", "a.pkb"))).Throws<PackageInputException>();
    }

    [Test]
    public async Task Project_IsNeverEvaluated_AndProjectsAboveTheRootAreNotRead() {
        const string usings = "<Project><ItemGroup><Using Include=\"System.Text\" /></ItemGroup></Project>";
        var outer = Tree(("Directory.Build.props", usings), ("root/App.csproj", "<Project"), ("root/UPPER.CSPROJ", "<Project"), ("root/src/a.cs", "class C { StringBuilder B; }"));
        var root = Path.Combine(outer, "root");

        await Assert.That(await RefusalOf(root, Request("App.csproj"))).IsEqualTo("PATH_REFUSED");
        await Assert.That(await RefusalOf(root, Request("UPPER.CSPROJ"))).IsEqualTo("PATH_REFUSED");
        if (!OperatingSystem.IsWindows()) {
            File.CreateSymbolicLink(Path.Combine(root, "b.cs"), "App.csproj");
            await Assert.That(await RefusalOf(root, Request("b.cs"))).IsEqualTo("PATH_REFUSED");
        }
        File.Delete(Path.Combine(root, "App.csproj"));
        File.Delete(Path.Combine(root, "UPPER.CSPROJ"));
        await Assert.That((bool)(await Answer(root, Request("src")))["coverage"]!["complete"]!).IsFalse().Because("the using is stated outside the root");
        await Assert.That((bool)(await Answer(outer, Request("root/src")))["coverage"]!["complete"]!).IsTrue();
    }

    [Test]
    public async Task Project_WithOptIn_UsesItsEvaluatedDocumentsReferencesAndOptions() {
        const string source = """
            #if POLY_PROJECT
            public class C {
              public List<int> Items = new();
              public object M(string? s) => s;
              public float F(long x) => x;
            }
            #endif
            """;
        var root = Tree(("App.csproj", "<Project />"), ("src/a.cs", source), ("outside.cs", "class O { }"));
        var calls = new List<(string Project, string? Framework)>();
        var codeRoot = new CodeRoot(root, allowProjectEvaluation: true, evaluateProject: (project, framework, _, _) => {
            calls.Add((project, framework));
            return Task.FromResult(new ProjectEvaluation(
                ["src/a.cs"], [typeof(object).Assembly.Location],
                new Dictionary<string, string> {
                    [RoslynCSharpFrontEnd.DefineConstantsOption] = "POLY_PROJECT",
                    [RoslynCSharpFrontEnd.NullableOption] = "enable",
                    [RoslynCSharpFrontEnd.GlobalUsingsOption] = "System.Collections.Generic",
                    [RoslynCSharpFrontEnd.OutputKindOption] = "library",
                }));
        });

        var input = new PackageInput("App.csproj") { Within = codeRoot, Framework = "net11.0" };
        var (language, request) = await input.ToRequestAsync(default);
        await Assert.That(language).IsEqualTo("csharp");
        await Assert.That(string.Join(' ', request.Documents)).IsEqualTo("src/a.cs");
        await Assert.That(request.References).Contains(typeof(object).Assembly.Location);
        await Assert.That(request.Options[RoslynCSharpFrontEnd.DefineConstantsOption]).IsEqualTo("POLY_PROJECT");
        await Assert.That(request.Options[RoslynCSharpFrontEnd.NullableOption]).IsEqualTo("enable");
        await Assert.That(request.Options[RoslynCSharpFrontEnd.GlobalUsingsOption]).IsEqualTo("System.Collections.Generic");
        await Assert.That(request.Options[RoslynCSharpFrontEnd.OutputKindOption]).IsEqualTo("library");

        var answer = await Answer(codeRoot, Request("App.csproj") with { Framework = "net11.0" });

        await Assert.That(calls.Count).IsEqualTo(2);
        await Assert.That(calls.All(call => call.Project == Path.Combine(codeRoot.FullPath, "App.csproj") && call.Framework == "net11.0")).IsTrue();
        await Assert.That((int)answer["coverage"]!["totals"]!["documents"]!).IsEqualTo(1);
        await Assert.That(answer["coverage"]!["entries"]!.AsArray().All(static entry =>
            (string?)entry!["code"] is not "CS0103" and not "CS0246" and not "CS8632")).IsTrue()
            .Because(answer["coverage"]!.ToJsonString());
        var facts = answer["conversions"]!.AsArray();
        await Assert.That(facts.Any(static fact => (string)fact!["source"]! == "long" && (string)fact["target"]! == "float")).IsTrue();
    }

    [Test]
    public async Task Project_WithoutOptIn_IsRefusedWithoutEvaluating() {
        var root = Tree(("App.csproj", "<Project />"), ("a.cs", "class C { }"));
        var called = false;
        var codeRoot = new CodeRoot(root, allowProjectEvaluation: false, evaluateProject: (_, _, _, _) => {
            called = true;
            return Task.FromResult(new ProjectEvaluation(["a.cs"], [], new()));
        });

        await Assert.That(await RefusalOf(codeRoot, Request("App.csproj"))).IsEqualTo("PATH_REFUSED");
        await Assert.That(called).IsFalse();
    }

    [Test]
    public async Task Project_WithOptIn_CompileItemOutsideTheRoot_IsRefused() {
        var outer = Tree(("secret.cs", "class S { }"), ("root/App.csproj", "<Project />"), ("root/a.cs", "class C { }"));
        var root = Path.Combine(outer, "root");
        var codeRoot = new CodeRoot(root, allowProjectEvaluation: true, evaluateProject: (_, _, _, _) =>
            Task.FromResult(new ProjectEvaluation(["../secret.cs"], [], new())));

        await Assert.That(await RefusalOf(codeRoot, Request("App.csproj"))).IsEqualTo("PATH_REFUSED");
    }

    [Test]
    public async Task Project_WithOptIn_RequestedPathOutsideTheRoot_IsRefused() {
        var outer = Tree(("secret.cs", "class S { }"), ("root/App.csproj", "<Project />"));
        var codeRoot = new CodeRoot(Path.Combine(outer, "root"), allowProjectEvaluation: true, evaluateProject: (_, _, _, _) =>
            throw new InvalidOperationException("must not evaluate a path outside the root"));

        await Assert.That(await RefusalOf(codeRoot, Request("../secret.cs"))).IsEqualTo("PATH_REFUSED");
    }

    [Test]
    public async Task Project_WithOptIn_GeneratorAndAdditionalFiles_AreLimitedToTheRoot() {
        var outer = Tree(("secret.txt", "secret"), ("gen/outside.dll", "x"), ("root/App.csproj", "<Project />"), ("root/a.cs", "class C { }"), ("root/notes.txt", "notes"), ("root/gen.dll", "x"));
        var root = Path.Combine(outer, "root");
        var separator = Path.PathSeparator;
        var codeRoot = new CodeRoot(root, allowProjectEvaluation: true, evaluateProject: (_, _, _, _) =>
            Task.FromResult(new ProjectEvaluation(["a.cs"], [], new Dictionary<string, string> {
                [CompilationSettings.SourceGeneratorsOption] = string.Join(separator, Path.Combine(root, "gen.dll"), Path.Combine(outer, "gen", "outside.dll")),
                [CompilationSettings.AdditionalFilesOption] = string.Join(separator, Path.Combine(root, "notes.txt"), Path.Combine(outer, "secret.txt")),
            })));

        var (_, request) = await new PackageInput("App.csproj") { Within = codeRoot }.ToRequestAsync(default);

        await Assert.That(request.Options[CompilationSettings.SourceGeneratorsOption]).IsEqualTo(Path.Combine(root, "gen.dll"));
        await Assert.That(request.Options[CompilationSettings.AdditionalFilesOption]).IsEqualTo(Path.Combine(root, "notes.txt"));
        await Assert.That(request.Options["ExcludedInputs"]).IsEqualTo("source-generator;additional-file");
    }

    [Test]
    public async Task Project_WithOptIn_OutsideGeneratorAndAdditionalFiles_AreSkippedAndLedgered() {
        var outer = Tree(("secret.txt", "secret"), ("outside.dll", "x"), ("root/App.csproj", "<Project />"), ("root/a.cs", "class C { }"));
        var root = Path.Combine(outer, "root");
        var codeRoot = new CodeRoot(root, allowProjectEvaluation: true, evaluateProject: (_, _, _, _) =>
            Task.FromResult(new ProjectEvaluation(["a.cs"], [], new Dictionary<string, string> {
                [CompilationSettings.SourceGeneratorsOption] = Path.Combine(outer, "outside.dll"),
                [CompilationSettings.AdditionalFilesOption] = Path.Combine(outer, "secret.txt"),
            })));

        var answer = await Answer(codeRoot, Request("App.csproj"));

        var entries = answer["coverage"]!["entries"]!.AsArray();
        await Assert.That(entries.Any(static entry =>
            (string)entry!["construct"]! == "source-generator" && (string)entry["code"]! == "outside-root")).IsTrue().Because(answer.ToJsonString());
        await Assert.That(entries.Any(static entry =>
            (string)entry!["construct"]! == "additional-file" && (string)entry["code"]! == "outside-root")).IsTrue().Because(answer.ToJsonString());
        await Assert.That(entries.Any(static entry => (string)entry!["code"]! == "load-failed")).IsFalse();
    }

    [Test]
    public async Task Project_WithOptIn_SymlinkToProject_IsJudgedByItsTarget() {
        if (OperatingSystem.IsWindows())
            return; // creating a link there needs a privilege
        var outer = Tree(("secret.cs", "class S { }"), ("root/App.csproj", "<Project />"), ("root/a.cs", "class C { }"));
        var root = Path.Combine(outer, "root");
        File.CreateSymbolicLink(Path.Combine(root, "b.cs"), "App.csproj");
        var codeRoot = new CodeRoot(root, allowProjectEvaluation: true, evaluateProject: (project, _, _, _) =>
            Task.FromResult(new ProjectEvaluation(["a.cs"], [], new())));

        await Assert.That(await RefusalOf(new CodeRoot(root), Request("b.cs"))).IsEqualTo("PATH_REFUSED");
        await Assert.That(await RefusalOf(codeRoot, Request("b.cs"))).IsNull();
    }

    [Test]
    public async Task Summary_AndPageText_DoNotRepeatTheLedger() {
        var root = Demo();
        var tool = new ConversionsTool(_queries, new CodeRoot(root));
        var summary = await tool.AnswerAsync(Request("db", "s.sql") with { Summary = true }, default);
        var summaryPage = JsonNode.Parse(summary.Json.GetRawText())!;
        await Assert.That(summaryPage["conversions"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(summaryPage["coverage"]!["entries"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That((int)summaryPage["coverage"]!["summary"]!["entries"]!).IsGreaterThan(0);
        await Assert.That(summaryPage["page"]!["nextCursor"]).IsNull();
        await Assert.That(summary.Text).DoesNotContain("Entries:");

        var page = await tool.AnswerAsync(Request("db", "s.sql") with { Limit = 1 }, default);
        var parsed = JsonNode.Parse(page.Json.GetRawText())!;
        await Assert.That(parsed["coverage"]!["entries"]!.AsArray().Count).IsLessThanOrEqualTo(1);
        await Assert.That(page.Text).Contains("Coverage: partial");
        await Assert.That(page.Text).DoesNotContain("Entries:");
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
        var tool = ConversionsMcpTool.Create(static (_, _) => throw new InvalidOperationException());

        var published = tool.ProtocolTool;
        await Assert.That((published.Name, published.Annotations!.ReadOnlyHint, published.Annotations.OpenWorldHint, published.OutputSchema is not null))
            .IsEqualTo(("poly_conversions", true, false, true));
        await Assert.That(string.Join(' ', ArgumentSpecCatalog.Map(published.Name, published.InputSchema)
            .Select(static argument => $"{argument.Name}{(argument.Required ? "!" : "")}:{string.Join('|', argument.JsonTypes.Order(StringComparer.Ordinal))}")))
            .IsEqualTo("path!:string language:null|string framework:null|string schema:array|null lengthSemantics:null|string implicitOnly:boolean category:array|null trait:array|null site:array|null "
                + "from:null|string to:null|string limit:integer|null cursor:null|string references:array|null summary:boolean");
        await Assert.That(PolySurfaceTools.McpTools().Select(static own => own.ProtocolTool.Name)).DoesNotContain(published.Name);

        var evaluating = ConversionsMcpTool.Create(static (_, _) => throw new InvalidOperationException(), allowProjectEvaluation: true).ProtocolTool;
        await Assert.That((evaluating.Annotations!.ReadOnlyHint, evaluating.Annotations.IdempotentHint, evaluating.Annotations.OpenWorldHint))
            .IsEqualTo((false, false, true));
        await Assert.That(evaluating.Description).Contains("build targets");
        await Assert.That(evaluating.Description).Contains("outside the code root");
    }
}
