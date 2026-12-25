using System.Text.Json.Nodes;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>The review commands as the built <c>poly</c> host: outline, refs, graph, dead and eval.</summary>
[NotInParallel("ChildProcessSlots")]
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
            Item: entity {
              Name: Text
              Never: Text optional
              children: many Child
              Open: stage { Go: action { transition to Done } }
              Done: stage { }
              Ghost: stage { }
              when children Active { assign Name to "x" }
            }
            Child: entity {
              Label: Text
              Active: stage { }
            }
            """);

        var run = await Review("dead", file, "--format", "json");

        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stderr);
        var json = JsonNode.Parse(run.Stdout)!;
        await Assert.That((int)json["summary"]!["unreachableStages"]!).IsEqualTo(1);
        await Assert.That((int)json["summary"]!["neverAssignedProperties"]!).IsEqualTo(2);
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
                await Assert.That(run.Stdout).Contains("error:");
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
}
