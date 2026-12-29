using System.Text.Json.Nodes;

using Poly.Extensions.CSharp.Roslyn;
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

    private static ImpactRequest Request(string symbol, string path, IReadOnlyList<string>? references = null) =>
        new(symbol, path, null, references ?? [], null, [], false);

    private static async Task<JsonNode> Answer(ImpactTool tool, string symbol, string path, IReadOnlyList<string>? references = null) =>
        JsonNode.Parse((await tool.AnswerAsync(Request(symbol, path, references), default)).Json.GetRawText())!;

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

        Write(root, "App/Extra.cs", "using Lib; public class Extra { public int Run() => Target.Value(); }");
        var third = await Answer(tool, "Lib.Target.Value", "Test.slnx");
        await Assert.That(third["references"]!.AsArray().Any(static hit =>
            (string)hit!["file"]! == "Extra.cs" && (string)hit["kind"]! == "call")).IsTrue();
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
    [Test]
    public async Task Workspace_MetadataOverloadsAreAmbiguousInsteadOfPickingFirst() {
        var root = Fixture();
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var answer = await Answer(tool, "System.Console.WriteLine", "Test.slnx");

        await Assert.That((string)answer["status"]!).IsEqualTo("ambiguous");
        await Assert.That(answer["candidates"]!.AsArray().Count).IsGreaterThan(1);
    }

    [Test]
    public async Task OutsideHintPathAssemblyIsNotReadAndIsLedgered() {
        var root = Fixture();
        var outer = Path.GetDirectoryName(root)!;
        var outside = Path.Combine(outer, "outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var dll = Path.Combine(outside, "Secret.dll");
        File.Copy(typeof(Poly.Mcp.ImpactAnswer).Assembly.Location, dll);
        try {
            Write(root, "App/App.csproj", $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../Lib/Lib.csproj" />
                    <Reference Include="Secret"><HintPath>{{dll}}</HintPath></Reference>
                  </ItemGroup>
                </Project>
                """);
            var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

            var answer = await Answer(tool, "Poly.Mcp.ImpactAnswer", "Test.slnx");

            await Assert.That((string)answer["status"]!).IsEqualTo("notFound");
            await Assert.That((bool)answer["coverage"]!["complete"]!).IsFalse();
            await Assert.That(answer["coverage"]!["entries"]!.AsArray().Any(entry => (string)entry!["code"]! == "outside-root")).IsTrue();
        }
        finally {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Test]
    public async Task SymlinkedAssemblyInReferenceDirectoryIsNotRead() {
        if (OperatingSystem.IsWindows())
            return;
        var root = Fixture();
        var outer = Path.GetDirectoryName(root)!;
        var outside = Path.Combine(outer, "outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var dll = Path.Combine(outside, "Secret.dll");
        File.Copy(typeof(Poly.Mcp.ImpactAnswer).Assembly.Location, dll);
        try {
            var lib = Path.Combine(root, "lib");
            Directory.CreateDirectory(lib);
            File.CreateSymbolicLink(Path.Combine(lib, "Secret.dll"), dll);
            var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

            var answer = await Answer(tool, "Poly.Mcp.ImpactAnswer", "Test.slnx", ["lib"]);

            await Assert.That((string)answer["status"]!).IsEqualTo("notFound");
            await Assert.That(answer["coverage"]!["entries"]!.AsArray().Any(entry => (string)entry!["code"]! == "outside-root")).IsTrue();
        }
        finally {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Test]
    public async Task CsprojGlobalUsingAliasIsSearched() {
        var root = Fixture();
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <Using Include="Lib.Target" Alias="G" />
                <ProjectReference Include="../Lib/Lib.csproj" />
              </ItemGroup>
            </Project>
            """);
        Write(root, "App/GlobalAlias.cs", "public class GlobalAliasUse { public int Run() => G.Value(); }");
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var answer = await Answer(tool, "Lib.Target", "Test.slnx");

        await Assert.That(answer["references"]!.AsArray().Any(hit =>
            (string)hit!["file"]! == "GlobalAlias.cs" && (string)hit["kind"]! == "type")).IsTrue().Because(answer.ToJsonString());
    }

    [Test]
    public async Task MetadataNamePrefilterReadFailureFallsBackToFullLookup() {
        var dir = HostingTestSupport.TempDir();
        var copy = Path.Combine(dir, "Copied.dll");
        File.Copy(typeof(CSharpWorkspaceIndex).Assembly.Location, copy);
        var project = new CSharpWorkspaceProject("P", Path.Combine(dir, "P.csproj"), [], [copy], [],
            new Dictionary<string, string>());
        using var index = new CSharpWorkspaceIndex([project]);
        File.WriteAllBytes(copy, [0, 1, 2, 3]);

        var answer = index.Search("Poly.Extensions.CSharp.Roslyn.CSharpReferenceAnswer");

        await Assert.That(answer.Status).IsEqualTo("resolved");
    }

    [Test]
    public async Task WorkspaceCache_InvalidatesWhenAncestorDirectoryBuildPropsAppears() {
        var root = HostingTestSupport.TempDir();
        Write(root, "sub/Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(root, "sub/Lib/Widget.cs", """
            namespace L;
            public class Widget {
                internal int InternalValue() => 1;
            }
            """);
        Write(root, "sub/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(root, "sub/App/Use.cs", "public class Use { }");
        Write(root, "sub/Test.slnx", """
            <Solution><Project Path="Lib/Lib.csproj" /><Project Path="App/App.csproj" /></Solution>
            """);
        var tool = new ImpactTool(new ImpactQueries(false, new CodeRoot(root)));

        var first = await Answer(tool, "L.Widget.InternalValue", "sub/Test.slnx");
        await Assert.That(first["dependentProjects"]!.AsArray().Count).IsEqualTo(0).Because(first.ToJsonString());

        Write(root, "Directory.Build.props", """
            <Project><ItemGroup><InternalsVisibleTo Include="App" /></ItemGroup></Project>
            """);
        var second = await Answer(tool, "L.Widget.InternalValue", "sub/Test.slnx");

        await Assert.That(second["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "App/App.csproj" }).Because(second.ToJsonString());
    }

}
