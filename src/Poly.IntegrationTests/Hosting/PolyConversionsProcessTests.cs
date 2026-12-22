using System.Text.Json.Nodes;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary><c>poly conversions</c> as a built command: project evaluation by a real MSBuild, and one real answer.</summary>
[NotInParallel("ChildProcessSlots")]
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
}
