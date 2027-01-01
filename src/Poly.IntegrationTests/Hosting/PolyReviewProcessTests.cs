using System.Text.Json.Nodes;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>The review commands as the built <c>poly</c> host: outline, refs, graph, dead and eval.</summary>
[ParallelLimiter<ChildProcessTestLimit>]
public class PolyReviewProcessTests {
    private static Task<ProcessResult> Review(params string[] args) =>
        PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, args));

    private static string Write(string directory, string relative, string text) {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Test]
    public async Task OutlineAndRefs_Process_AnswerCSharpQueries() {
        var directory = HostingTestSupport.TempDir();
        var file = Write(directory, "Greeter.cs", """
            namespace Demo;
            public class Greeter {
                public int Run(int x) => Helper(x);
                private int Helper(int x) => x + 1;
                public int Twice() => Helper(2);
            }
            """);

        var outline = await Review("outline", file, "--format", "json");
        await Assert.That(outline.ExitCode).IsEqualTo(0).Because(outline.Stderr);
        var items = JsonNode.Parse(outline.Stdout)!.AsArray();
        await Assert.That(items.Any(item => (string)item!["kind"]! == "method"
            && (string)item["signature"]! == "int Demo.Greeter.Helper(int x)")).IsTrue();

        var refs = await Review("refs", "Helper", file, "--format", "json");
        await Assert.That(refs.ExitCode).IsEqualTo(0).Because(refs.Stderr);
        var answer = JsonNode.Parse(refs.Stdout)!;
        await Assert.That((string)answer["symbol"]!).IsEqualTo("Demo.Greeter.Helper(int)");
        await Assert.That(answer["references"]!.AsArray().Count(item => (string)item!["kind"]! == "call")).IsEqualTo(2);
        await Assert.That(answer["references"]!.AsArray().Any(item => (string)item!["kind"]! == "declaration")).IsTrue();
    }

    [Test]
    public async Task Refs_ProjectMode_ResolvesSymbolFromReferencedProject() {
        var outer = HostingTestSupport.TempDir();
        var library = Path.Combine(outer, "Lib");
        var app = Path.Combine(outer, "App");
        Directory.CreateDirectory(library);
        Directory.CreateDirectory(app);
        Write(library, "Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(library, "Thing.cs", "namespace Lib; public class Thing { public static int Value() => 1; }");
        Write(app, "App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(app, "Use.cs", "public class Use { public int M() => Lib.Thing.Value(); }");
        var restore = await PolyProcess.RunAsync(new ChildSpec("restore", [Path.Combine(app, "App.csproj"), "-nodeReuse:false"]));
        await Assert.That(restore.ExitCode).IsEqualTo(0).Because(restore.Stdout + restore.Stderr);
        var build = await PolyProcess.RunAsync(new ChildSpec("build", [Path.Combine(app, "App.csproj"), .. PolyProcess.IsolatedBuildSwitches]));
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        var jsonRun = await Review("refs", "Lib.Thing.Value", Path.Combine(app, "App.csproj"), "--callers", "--format", "json");
        await Assert.That(jsonRun.ExitCode).IsEqualTo(0).Because(jsonRun.Stderr);
        var answer = JsonNode.Parse(jsonRun.Stdout)!;
        await Assert.That((string)answer["symbol"]!).Contains("Lib.Thing.Value");
        await Assert.That(answer["references"]!.AsArray().Any(static item =>
            (string)item!["file"]! == "Use.cs" && (string)item["kind"]! == "call")).IsTrue().Because(jsonRun.Stdout);

        var typeRun = await Review("refs", "Thing", Path.Combine(app, "App.csproj"), "--format", "json");
        await Assert.That(typeRun.ExitCode).IsEqualTo(0).Because(typeRun.Stderr);
        await Assert.That((string)JsonNode.Parse(typeRun.Stdout)!["symbolKind"]!).IsEqualTo("NamedType");
    }

    [Test]
    public async Task Graph_Process_ReportsEdgesAndUnreferencedProjects() {
        var directory = HostingTestSupport.TempDir();
        Write(directory, "A/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"../B/B.csproj\" /></ItemGroup></Project>");
        Write(directory, "B/B.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        Write(directory, "C/C.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        var solution = Write(directory, "Test.slnx", """
            <Solution><Project Path="A/A.csproj" /><Project Path="B/B.csproj" /><Project Path="C/C.csproj" /></Solution>
            """);

        var run = await Review("graph", solution, "--format", "json");

        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stderr);
        var json = JsonNode.Parse(run.Stdout)!;
        await Assert.That(json["edges"]!.AsArray().Single()!["to"]!.GetValue<string>()).IsEqualTo("B/B.csproj");
        await Assert.That(json["unreferenced"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "A/A.csproj", "C/C.csproj" });
    }

    [Test]
    public async Task Dead_Process_ReportsUnreachableDomainFacts() {
        var directory = HostingTestSupport.TempDir();
        var file = Write(directory, "dead.poly", """
            domain Dead
            Item: public entity {
              Name: Text
              Never: Text optional
              children: many Child
              Open: stage { Go: public action { transition to Done } }
              Done: stage { }
              Ghost: stage { }
              when children Active { assign Name to "x" }
            }
            Child: public entity {
              Label: Text
              Active: stage { }
            }
            """);

        var run = await Review("dead", file, "--format", "json");

        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stderr);
        var json = JsonNode.Parse(run.Stdout)!;
        await Assert.That((int)json["summary"]!["unreachableStages"]!).IsEqualTo(1);
        await Assert.That((int)json["summary"]!["neverAssignedProperties"]!).IsEqualTo(1);
        await Assert.That(json["issues"]!.AsArray().Any(item => (string)item!["kind"]! == "unreachable-stage"
            && (string)item["stage"]! == "Ghost")).IsTrue();
    }

    [Test]
    public async Task Eval_Process_FoldsAndRunsSnippet() {
        var run = await Review("eval", "40 + 2", "--format", "json");

        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stderr);
        var json = JsonNode.Parse(run.Stdout)!;
        await Assert.That((bool)json["success"]!).IsTrue();
        await Assert.That((string)json["resultType"]!).IsEqualTo("System.Int32");
        await Assert.That((string)json["value"]!).IsEqualTo("42");
        await Assert.That((string)json["foldedNode"]!).Contains("42");
    }

    [Test]
    public async Task ReviewCommands_BadInput_ExitOneWithDiagnostic() {
        var directory = HostingTestSupport.TempDir();
        string[][] invocations = [
            ["outline", Path.Combine(directory, "missing.cs")],
            ["refs", "Missing", directory],
            ["graph", Path.Combine(directory, "missing.slnx")],
            ["dead", Path.Combine(directory, "missing.poly")],
            ["eval", "1 +"],
        ];
        foreach (var args in invocations) {
            var run = await Review(args);
            await Assert.That(run.ExitCode).IsEqualTo(1).Because(string.Join(' ', args));
            if (args[0] == "eval")
                await Assert.That(run.Stdout).Contains("  error GrammarException  ");
            else
                await Assert.That(run.Stderr).StartsWith("poly: ").Because(string.Join(' ', args));
        }
    }

    [Test]
    public async Task Graph_Process_UsesMsbuildForConditionsAndImports() {
        var directory = HostingTestSupport.TempDir();
        Write(directory, "Directory.Build.props", """
            <Project><ItemGroup><ProjectReference Include="$(MSBuildThisFileDirectory)B/B.csproj" Condition="'$(MSBuildProjectName)' != 'B'" /></ItemGroup></Project>
            """);
        Write(directory, "B/B.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        Write(directory, "A/A.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><ItemGroup Condition="false"><ProjectReference Include="../B/B.csproj" /></ItemGroup></Project>
            """);

        var run = await Review("graph", directory, "--format", "json");

        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stderr);
        var edges = JsonNode.Parse(run.Stdout)!["edges"]!.AsArray();
        await Assert.That(edges.Count).IsEqualTo(1).Because(run.Stdout);
        await Assert.That((string)edges[0]!["from"]!).IsEqualTo("A/A.csproj");
        await Assert.That((string)edges[0]!["to"]!).IsEqualTo("B/B.csproj");
    }
    [Test]
    public async Task Refs_SolutionImpact_Process_ReportsGroupsTestsDependentsAndCoverage() {
        var directory = HostingTestSupport.TempDir();
        Write(directory, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(directory, "Lib/Target.cs", "namespace Lib; public class Target { public static int Value() => 1; }");
        Write(directory, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(directory, "App/Use.cs", "using Lib; public class Use { public int Run() => Target.Value(); }");
        Write(directory, "Tests/Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(directory, "Tests/TargetTests.cs", "using Lib; public class TargetTests { public void Uses() { var x = Target.Value(); } }");
        Write(directory, "App/Other.cs", "namespace Other; public class Target { }");
        var solution = Write(directory, "Test.slnx", """
            <Solution>
              <Project Path="Lib/Lib.csproj" />
              <Project Path="App/App.csproj" />
              <Project Path="Tests/Tests.csproj" />
            </Solution>
            """);

        var jsonRun = await Review("refs", "Lib.Target.Value", solution, "--format", "json");
        await Assert.That(jsonRun.ExitCode).IsEqualTo(0).Because(jsonRun.Stderr);
        var json = JsonNode.Parse(jsonRun.Stdout)!;
        await Assert.That((string)json["status"]!).IsEqualTo("resolved");
        await Assert.That((string)json["declaringProject"]!).IsEqualTo("Lib/Lib.csproj");
        await Assert.That(json["projects"]!.AsArray().Any(project => (string)project!["project"]! == "Tests/Tests.csproj"
            && (bool)project["isTest"]!)).IsTrue();
        await Assert.That(json["tests"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That(json["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "App/App.csproj", "Tests/Tests.csproj" });
        await Assert.That((bool)json["coverage"]!["complete"]!).IsTrue();

        var textRun = await Review("refs", "Lib.Target.Value", solution);
        await Assert.That(textRun.ExitCode).IsEqualTo(0).Because(textRun.Stderr);
        await Assert.That(textRun.Stdout).Contains("Tests (1):");
        await Assert.That(textRun.Stdout).Contains("Dependent projects (2):");

        var ambiguous = await Review("refs", "Target", solution, "--format", "json");
        await Assert.That(ambiguous.ExitCode).IsEqualTo(1);
        await Assert.That((string)JsonNode.Parse(ambiguous.Stdout)!["status"]!).IsEqualTo("ambiguous");
    }

    [Test]
    public async Task Outline_Poly_Process_ReportsAggregateCommitGroupsAndCrossAggregateWriteFacts() {
        var directory = HostingTestSupport.TempDir();
        var file = Write(directory, "aggregate.poly", """
            domain Demo

            Root: public entity key(Id) {
              Id: Text
              Name: Text default("")
              children: many Child
              other: Other optional
              Rename: public action { assign Name to "renamed" }
              TouchOther: public action { invoke other.Change }
            }

            Child: public entity key(Id) {
              Id: Text
              root: Root
              flag: Boolean default(false)
              Draft: stage {
                Publish: public action { transition to Published }
              }
              Published: stage { }
            }

            Other: public entity key(Id) {
              Id: Text
              Name: Text default("")
              Change: public action { assign Name to "changed" }
            }

            Watcher: public entity {
              seen: Boolean default(false)
              child: Child optional
              when child Published { assign seen to true }
            }
            """);

        var run = await Review("outline", file, "--format", "json");
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stderr);
        var items = JsonNode.Parse(run.Stdout)!.AsArray();
        var group = items.Single(item => (string)item!["kind"]! == "commit-group")!;
        await Assert.That((string)group["name"]!).IsEqualTo("inline:Demo.Root.Published");
        await Assert.That((string)group["producerAggregateRoot"]!).IsEqualTo("Root");
        await Assert.That((bool)group["crossesAggregateBoundary"]!).IsTrue();
        await Assert.That(group["crossAggregateWrites"]!.AsArray().Select(node => (string)node!)
            .Any(text => text.Contains("Watcher", StringComparison.Ordinal))).IsTrue();
        var touchOther = items.Single(item => (string)item!["kind"]! == "action"
            && (string)item["name"]! == "TouchOther")!;
        await Assert.That((bool)touchOther["crossesAggregateBoundary"]!).IsTrue();
    }

}
