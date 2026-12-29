using System.Text.Json.Nodes;

using Poly.Hosting.Conversions;
using Poly.Hosting.Review;
using Poly.Mcp;

namespace Poly.Tests.Hosting;

/// <summary><c>poly_impact</c>'s in-process answers, path boundary and workspace cache invalidation. The wire is
/// <c>Poly.IntegrationTests.Mcp.ImpactToolTests</c>' job.</summary>
public class PolyImpactToolTests {
    private static string Write(string directory, string relative, string text) {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Fixture() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(dir, "Lib/Target.cs", "namespace Lib; public class Target { public static int Value() => 1; }");
        Write(dir, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(dir, "App/Use.cs", "using Lib; public class Use { public int Run() => Target.Value(); }");
        Write(dir, "Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);
        return dir;
    }

    private static ImpactRequest Request(string symbol, string path) =>
        new(symbol, path, null, [], null, [], false);

    private static async Task<JsonNode> Answer(ImpactTool tool, string symbol, string path) =>
        JsonNode.Parse((await tool.AnswerAsync(Request(symbol, path), default)).Json.GetRawText())!;

    [Test]
    public async Task WorkspaceCache_IsReusedAndInvalidatesWhenAFileChanges() {
        var root = Fixture();
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var first = await Answer(tool, "Lib.Target.Value", "Test.slnx");
        await Assert.That(first["references"]!.AsArray().Count(static hit => (string)hit!["kind"]! == "call")).IsEqualTo(1);
        await Assert.That((int)first["references"]!.AsArray().Single(hit => (string)hit!["kind"]! == "call")!["line"]!).IsEqualTo(1);

        Write(root, "App/Use.cs", """
            using Lib;
            public class Use {
                public int Run() => Target.Value();
                public int Again() => Target.Value();
            }
            """);
        var second = await Answer(tool, "Lib.Target.Value", "Test.slnx");
        await Assert.That(second["references"]!.AsArray().Count(static hit => (string)hit!["kind"]! == "call")).IsEqualTo(2);
        await Assert.That(second["references"]!.AsArray().Any(static hit => (int)hit!["line"]! == 4)).IsTrue();
    }

    [Test]
    public async Task PathsAndReferencesOutsideTheCodeRoot_AreRefused() {
        var root = Fixture();
        var outer = Path.GetDirectoryName(root)!;
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        foreach (var request in new[] {
            Request("Lib.Target.Value", "../outside.slnx"),
            Request("Lib.Target.Value", "../other/Test.slnx"),
        }) {
            try {
                await tool.AnswerAsync(request, default);
                throw new InvalidOperationException("expected refusal");
            }
            catch (ImpactRefusedException refusal) {
                await Assert.That(refusal.ErrorCode).IsEqualTo("PATH_REFUSED");
            }
        }

        var outside = Write(outer, Path.GetFileName(root) + "-outside.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
        try {
            await tool.AnswerAsync(new ImpactRequest("Lib.Target.Value", "Test.slnx", null, [outside], null, [], false), default);
            throw new InvalidOperationException("expected refusal");
        }
        catch (ImpactRefusedException refusal) {
            await Assert.That(refusal.ErrorCode).IsEqualTo("PATH_REFUSED");
        }
        finally {
            File.Delete(outside);
        }
    }

    [Test]
    public async Task ProjectReferenceOutsideTheRoot_IsNotReadAndIsLedgered() {
        var root = Fixture();
        var outer = Path.GetDirectoryName(root)!;
        var outside = Path.Combine(outer, "outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try {
            Write(outside, "Outside.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
            Write(outside, "Outside.cs", "using Lib; public class OutsideUse { public int Run() => Target.Value(); }");
            Write(root, "App/App.csproj", $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /><ProjectReference Include="../../{{Path.GetFileName(outside)}}/Outside.csproj" /></ItemGroup>
                </Project>
                """);
            var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

            var answer = await Answer(tool, "Lib.Target.Value", "Test.slnx");

            await Assert.That(answer["references"]!.AsArray().Any(hit => ((string)hit!["file"]!).Contains("Outside", StringComparison.Ordinal))).IsFalse();
            await Assert.That((bool)answer["coverage"]!["complete"]!).IsFalse();
            await Assert.That(answer["coverage"]!["entries"]!.AsArray().Any(entry => (string)entry!["code"]! == "outside-root")).IsTrue();
        }
        finally {
            Directory.Delete(outside, recursive: true);
        }
    }
}
