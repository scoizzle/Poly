using System.Text.Json.Nodes;

using Poly.Compilation;
using Poly.Diagnostics;
using Poly.Extensions.Product;
using Poly.Hosting;
using Poly.Hosting.Tracing;

namespace Poly.Tests.Hosting;

/// <summary>Tracing spans for impact workspace internals, workspace produce documents, domain-tagged
/// module analysis, compiler purpose tags, and simulation children of <c>simulate</c>.</summary>
public class PolyTracingSliceTests {
    private static (int Exit, string Out, string Err) Run(string[] args) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(args, TextReader.Null, false, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static List<JsonObject> ReadTrace(string path) =>
        File.ReadLines(path).Select(line => JsonNode.Parse(line)!.AsObject()).ToList();

    private static List<JsonObject> SpanRows(IEnumerable<JsonObject> rows) =>
        rows.Where(row => row["type"]?.GetValue<string>() != "summary").ToList();

    private static List<JsonObject> Spans(IEnumerable<JsonObject> rows, string name) =>
        rows.Where(row => row["name"]?.GetValue<string>() == name).ToList();

    private static string? TagString(JsonObject span, string key) =>
        span["tags"]?[key]?.GetValue<string>();

    private static int? TagInt(JsonObject span, string key) =>
        span["tags"]?[key]?.GetValue<int>();

    private static JsonObject? ById(IEnumerable<JsonObject> spans, string? id) =>
        id is null ? null : spans.FirstOrDefault(span => span["spanId"]?.GetValue<string>() == id);

    [Test]
    [NotInParallel]
    public async Task WorkspaceProduce_EmitsDocumentParentAndDomainTags() {
        var dir = HostingTestSupport.TempDir();
        var trace = Path.Combine(dir, "workspace.jsonl");
        var file = Path.Combine(dir, "simple.poly");
        const string text = "domain Simple\nThing: entity {\n  Name: Text\n}\n";
        using (HostTracing.Start(new HostTracingOptions(true, trace, false, false, "poly"), new StringWriter())) {
            var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
                .Compile([new WorkspaceDocument(file, text)]);
            await Assert.That(compiled.Succeeded).IsTrue();
        }

        var spans = SpanRows(ReadTrace(trace));
        var produceDocument = spans.Single(span =>
            span["name"]?.GetValue<string>() == "compile.document"
            && TagString(span, "purpose") == "workspace-produce");
        await Assert.That(TagString(produceDocument, "domain")).IsEqualTo("Simple");
        await Assert.That(TagString(produceDocument, "file")).IsEqualTo(file);
        await Assert.That(produceDocument["tags"]?["produce"]?.GetValue<bool>()).IsTrue();

        var produce = spans.Single(span =>
            span["name"]?.GetValue<string>() == "compile.produce"
            && span["parent"]?.GetValue<string>() == produceDocument["spanId"]?.GetValue<string>());
        var moduleAnalysis = spans.Single(span =>
            span["name"]?.GetValue<string>() == "compile.module_analysis"
            && span["parent"]?.GetValue<string>() == produce["spanId"]?.GetValue<string>());
        await Assert.That(TagString(moduleAnalysis, "domain")).IsEqualTo("Simple");
        var modulePasses = Spans(spans, "compile.module_analysis.pass");
        await Assert.That(modulePasses.Count).IsGreaterThan(0);
        await Assert.That(modulePasses.All(pass =>
            pass["parent"]?.GetValue<string>() == moduleAnalysis["spanId"]?.GetValue<string>()
            && TagString(pass, "domain") == "Simple")).IsTrue();
        await Assert.That(spans.Any(span =>
            span["name"]?.GetValue<string>() == "compile.lower"
            && span["parent"]?.GetValue<string>() == produce["spanId"]?.GetValue<string>())).IsTrue();
        await Assert.That(spans.Any(span =>
            span["name"]?.GetValue<string>() == "compile.generate"
            && span["parent"]?.GetValue<string>() == produce["spanId"]?.GetValue<string>())).IsTrue();
    }

    [Test]
    [NotInParallel]
    public async Task CompilerPurpose_TagsDocumentSpan() {
        var dir = HostingTestSupport.TempDir();
        var trace = Path.Combine(dir, "purpose.jsonl");
        using (HostTracing.Start(new HostTracingOptions(true, trace, false, false, "poly"), new StringWriter())) {
            var compiler = HostCompilation.CreateCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);
            compiler.Purpose = "gate";
            var result = compiler.Compile("domain P\nThing: entity {\n  Name: Text\n}\n", "<workspace>");
            await Assert.That(result.Succeeded).IsTrue();
        }
        var spans = SpanRows(ReadTrace(trace));
        var document = spans.Single(span => span["name"]?.GetValue<string>() == "compile.document");
        await Assert.That(TagString(document, "purpose")).IsEqualTo("gate");
    }

    [Test]
    [NotInParallel]
    public async Task ImpactRefs_EmitsIndexParseCompileBindAndSearchSpansWithCounts() {
        var dir = HostingTestSupport.TempDir();
        var lib = Path.Combine(dir, "Lib");
        var app = Path.Combine(dir, "App");
        Directory.CreateDirectory(lib);
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(lib, "Lib.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>\n</Project>\n");
        File.WriteAllText(Path.Combine(lib, "Target.cs"),
            "namespace Lib; public class Target { public static int Value() => 1; }");
        File.WriteAllText(Path.Combine(app, "App.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>\n  <ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>\n</Project>\n");
        File.WriteAllText(Path.Combine(app, "Use.cs"),
            "using Lib; public class Use { public int Run() => Target.Value(); }");
        var solution = Path.Combine(dir, "Test.slnx");
        File.WriteAllText(solution,
            "<Solution><Project Path=\"Lib/Lib.csproj\" /><Project Path=\"App/App.csproj\" /></Solution>");
        var trace = Path.Combine(dir, "refs.jsonl");

        var run = Run(["refs", "Lib.Target.Value", solution, "--trace", "--trace-file", trace]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Out + run.Err);
        var spans = SpanRows(ReadTrace(trace));
        var index = spans.Single(span => span["name"]?.GetValue<string>() == "query.impact.index");
        await Assert.That(TagInt(index, "projects")).IsEqualTo(2);
        await Assert.That(TagInt(index, "documents")).IsEqualTo(2);

        var parse = spans.First(span => span["name"]?.GetValue<string>() == "query.impact.parse"
            && (TagInt(span, "documents") ?? 0) > 0);
        await Assert.That(TagString(parse, "project")).IsNotEmpty();
        await Assert.That(TagInt(parse, "documents.total") ?? -1).IsGreaterThan(0);

        var compile = spans.First(span => span["name"]?.GetValue<string>() == "query.impact.compile");
        await Assert.That(TagString(compile, "project")).IsNotEmpty();
        await Assert.That(TagInt(compile, "documents") ?? -1).IsGreaterThan(0);

        var bind = spans.First(span => span["name"]?.GetValue<string>() == "query.impact.bind");
        await Assert.That(TagString(bind, "project")).IsNotEmpty();
        await Assert.That(TagInt(bind, "documents") ?? -1).IsGreaterThan(0);

        var search = spans.Single(span => span["name"]?.GetValue<string>() == "query.impact.search");
        await Assert.That(TagString(search, "symbol")).IsEqualTo("Lib.Target.Value");
        await Assert.That(TagString(search, "status")).IsEqualTo("resolved");
        await Assert.That(TagInt(search, "references") ?? -1).IsGreaterThan(0);
        await Assert.That(search["tags"]?["cached"]?.GetValue<bool>()).IsFalse();
        var workspace = ById(spans, search["parent"]?.GetValue<string>());
        await Assert.That(workspace?["name"]?.GetValue<string>()).IsEqualTo("query.impact.workspace");
        await Assert.That(ById(spans, workspace!["parent"]?.GetValue<string>())?["name"]?.GetValue<string>()).IsEqualTo("query.impact");
    }

    [Test]
    [NotInParallel]
    public async Task CliSimulate_EmitsStepExecutorAnalyzeCompileAndOperationSpans() {
        var dir = HostingTestSupport.TempDir();
        var poly = Path.Combine(dir, "Simple.poly");
        File.WriteAllText(poly, """
            domain Simple
            Thing: entity {
              Name: Text
              Touch: action { }
            }
            """);
        var trace = Path.Combine(dir, "simulate.jsonl");

        var run = Run([
            "simulate", poly, "--steps",
            "[{\"op\":\"create\",\"entity\":\"Thing\",\"properties\":{\"Name\":\"a\"},\"as\":\"t\"},{\"op\":\"invoke\",\"instanceId\":\"t\",\"action\":\"Touch\"}]",
            "--trace", "--trace-file", trace,
        ]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Out + run.Err);
        var spans = SpanRows(ReadTrace(trace));
        var simulate = spans.Single(span => span["name"]?.GetValue<string>() == "simulate");
        var steps = spans.Where(span => span["name"]?.GetValue<string>() == "simulate.step").ToList();
        await Assert.That(steps.Count).IsEqualTo(2);
        await Assert.That(steps.All(step => step["parent"]?.GetValue<string>() == simulate["spanId"]?.GetValue<string>())).IsTrue();
        await Assert.That(steps.Select(step => TagString(step, "op")).SequenceEqual(["create", "invoke"])).IsTrue();

        var executor = spans.Single(span => span["name"]?.GetValue<string>() == "simulate.executor");
        await Assert.That(TagString(executor, "domain")).IsEqualTo("Simple");
        var analyze = spans.Single(span => span["name"]?.GetValue<string>() == "simulate.analyze");
        await Assert.That(analyze["parent"]?.GetValue<string>()).IsEqualTo(executor["spanId"]?.GetValue<string>());
        await Assert.That(spans.Any(span => span["name"]?.GetValue<string>() == "simulate.compile"
            && TagString(span, "entity") == "Thing")).IsTrue();
        var create = spans.Single(span => span["name"]?.GetValue<string>() == "simulate.create");
        await Assert.That(TagString(create, "entity")).IsEqualTo("Thing");
        await Assert.That(TagString(create, "domain")).IsEqualTo("Simple");
        var invoke = spans.Single(span => span["name"]?.GetValue<string>() == "simulate.invoke");
        await Assert.That(TagString(invoke, "entity")).IsEqualTo("Thing");
        await Assert.That(TagString(invoke, "action")).IsEqualTo("Touch");
    }
}
