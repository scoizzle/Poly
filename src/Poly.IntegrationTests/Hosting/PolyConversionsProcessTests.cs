using System.Text.Json.Nodes;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary><c>poly conversions</c> as a built command: project evaluation by a real MSBuild, and one real answer.</summary>
[ParallelLimiter<ChildProcessTestLimit>]
public class PolyConversionsProcessTests {
    private static Task<ProcessResult> Conversions(params string[] args) =>
        PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, ["conversions", .. args]));

    private static string Project(string framework) {
        var directory = Path.Combine(HostingTestSupport.TempDir(), "App");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "App.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>{framework}<ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
              <ItemGroup><Compile Include="../Linked.cs" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory, "C.cs"), "class C { float F(long x) => x; }");
        File.WriteAllText(Path.Combine(directory, "../Linked.cs"), "class Linked { }");
        return Path.Combine(directory, "App.csproj");
    }

    [Test]
    public async Task Project_Restored_ReadsItsCompileItemsWithoutGeneratedOnes() {
        var project = Project("<TargetFramework>net11.0</TargetFramework>");
        var restore = await PolyProcess.RunAsync(new ChildSpec("restore", [project, "-nodeReuse:false"]));
        await Assert.That(restore.ExitCode).IsEqualTo(0).Because(restore.Stdout + restore.Stderr);

        var run = await Conversions(project, "--json");

        await Assert.That(run.ExitCode is 0 or 3).IsTrue().Because(run.Stderr);
        var json = JsonNode.Parse(run.Stdout)!;
        await Assert.That((string)json["package"]!["id"]!).IsEqualTo("App");
        await Assert.That((int)json["coverage"]!["totals"]!["documents"]!).IsEqualTo(2);
        await Assert.That(run.Stdout).DoesNotContain("obj/");
    }

    [Test]
    public async Task Project_NotRestored_ExitsOne() {
        var run = await Conversions(Project("<TargetFramework>net11.0</TargetFramework>"), "--json");

        await Assert.That(run.ExitCode).IsEqualTo(1);
        await Assert.That(run.Stdout).IsEmpty();
        await Assert.That(run.Stderr).StartsWith("poly: ");
    }

    [Test]
    public async Task Project_MultiTargetWithoutFramework_NamesTheFrameworks() {
        var run = await Conversions(Project("<TargetFrameworks>net11.0;net10.0</TargetFrameworks>"));

        await Assert.That(run.ExitCode).IsEqualTo(1);
        await Assert.That(run.Stdout).IsEmpty();
        await Assert.That(run.Stderr).Contains("--framework");
        await Assert.That(run.Stderr).Contains("net11.0, net10.0");
    }

    [Test]
    public async Task Project_Malformed_ReportsMSBuildsError() {
        var project = Path.Combine(HostingTestSupport.TempDir(), "Broken.csproj");
        await File.WriteAllTextAsync(project, "<Project");

        var run = await Conversions(project);

        await Assert.That(run.ExitCode).IsEqualTo(1);
        await Assert.That(run.Stderr).Contains("MSB4025");
    }

    [Test]
    public async Task Directory_LongToFloat_IsTheOneLossyConversion() {
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "C.cs"), "class C { float F(long x) => x; }");

        var run = await Conversions(directory, "--json");

        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        var fact = JsonNode.Parse(run.Stdout)!["conversions"]!.AsArray().Single()!;
        await Assert.That((string)fact["source"]!).IsEqualTo("long");
        await Assert.That((string)fact["target"]!).IsEqualTo("float");
        await Assert.That((string)fact["category"]!).IsEqualTo("csharp.numeric.lossy");
        await Assert.That(fact["traits"]!.ToJsonString()).IsEqualTo("""["Lossy"]""");
        await Assert.That(((int)fact["line"]!, (int)fact["column"]!, (int)fact["endLine"]!, (int)fact["endColumn"]!)).IsEqualTo((1, 30, 1, 31));
    }

    private static string FactsOf(string json) => string.Join('\n', JsonNode.Parse(json)!["conversions"]!.AsArray().Select(static fact =>
        $"{fact!["line"]}:{fact["column"]}-{fact["endLine"]}:{fact["endColumn"]} {fact["source"]} -> {fact["target"]} {fact["site"]}"));

    [Test]
    public async Task PlSql_WithItsSchema_ListsTheElevenConversionsAndIsPartial() {
        var directory = DemoPackage.Write();

        var run = await Conversions(directory, "--schema", Path.Combine(directory, "schema.sql"), "--json");

        await Assert.That(run.ExitCode).IsEqualTo(3).Because(run.Stderr);
        await Assert.That(FactsOf(run.Stdout)).IsEqualTo(DemoPackage.Conversions);
        var entry = JsonNode.Parse(run.Stdout)!["coverage"]!["entries"]!.AsArray().Single()!;
        await Assert.That(((string)entry["code"]!, (int)entry["line"]!, (string)entry["member"]!)).IsEqualTo(("PLSQL0201", 30, "DEMO_PKG.DYN"));
    }

    [Test]
    public async Task PlSql_WithoutDynamicSql_IsComplete() {
        var directory = DemoPackage.Write(dynamicSql: false);

        var run = await Conversions(directory, "--schema", Path.Combine(directory, "schema.sql"), "--json");

        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(FactsOf(run.Stdout).Split('\n').Length).IsEqualTo(9);
    }

    [Test]
    public async Task PlSql_MissingOrMalformedSchemaOrMixedDirectory_ExitsOne() {
        var directory = DemoPackage.Write();
        var malformed = Path.Combine(directory, "columns.json");
        await File.WriteAllTextAsync(malformed, "[{");
        var mixed = DemoPackage.Write();
        await File.WriteAllTextAsync(Path.Combine(mixed, "C.cs"), "class C { }");
        string[][] invocations = [
            [directory, "--lang", "plsql", "--schema", Path.Combine(directory, "none.sql")],
            [directory, "--lang", "plsql", "--schema", malformed],
            [mixed, "--schema", Path.Combine(mixed, "schema.sql")],
        ];
        foreach (var args in invocations) {
            var run = await Conversions([.. args, "--json"]);
            await Assert.That(run.ExitCode).IsEqualTo(1).Because(string.Join(' ', args));
            await Assert.That(run.Stdout).IsEmpty();
            await Assert.That(run.Stderr).StartsWith("poly: ");
        }
    }

    [Test]
    [Arguments("text")]
    [Arguments("json")]
    [Arguments("sarif")]
    public async Task PlSql_FromTwoDirectories_IsTheSameApartFromTheRoot(string format) {
        var outputs = new List<string>();
        foreach (var _ in Enumerable.Range(0, 2)) {
            var directory = DemoPackage.Write();
            var run = await Conversions(directory, "--schema", Path.Combine(directory, "schema.sql"), "--format", format);
            await Assert.That(run.ExitCode).IsEqualTo(3);
            var root = format == "sarif" ? new Uri(directory + "/").AbsoluteUri : directory;
            await Assert.That(run.Stdout.Split(root).Length - 1).IsEqualTo(format == "text" ? 0 : 1).Because("the root is stated once");
            outputs.Add(run.Stdout.Replace(root, "ROOT"));
        }

        await Assert.That(outputs[1]).IsEqualTo(outputs[0]);
    }
}
