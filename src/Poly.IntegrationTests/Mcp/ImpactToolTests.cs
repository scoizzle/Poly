using System.Text.Json.Nodes;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Mcp;

/// <summary><c>poly_impact</c> at the wire: there behind <c>--code-root</c>, its structured impact answer, warm-cache
/// invalidation after an edit, and one path refusal.</summary>
public class ImpactToolTests {
    private static readonly string[] _default = [
        "poly_check", "poly_define", "poly_export", "poly_guide", "poly_inspect", "poly_simulate", "poly_workspace",
    ];

    private static Task<McpClient> StartAsync(params string[] options) =>
        PolyProcess.McpAsync(TimeSpan.FromSeconds(60), options: options);

    private static string Write(string directory, string relative, string text) {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Fixture() {
        var root = HostingTestSupport.TempDir();
        Write(root, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(root, "Lib/Target.cs", "namespace Lib; public class Target { public static int Value() => 1; }");
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(root, "App/Use.cs", "using Lib; public class Use { public int Run() => Target.Value(); }");
        Write(root, "Tests/Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(root, "Tests/TargetTests.cs", "using Lib; public class TargetTests { public void Uses() { var x = Target.Value(); } }");
        Write(root, "Test.slnx", """
            <Solution>
              <Project Path="Lib/Lib.csproj" />
              <Project Path="App/App.csproj" />
              <Project Path="Tests/Tests.csproj" />
            </Solution>
            """);
        return root;
    }

    [Test]
    public async Task WithACodeRoot_ImpactToolAnswersAcrossTheSolutionAndSeesFileEdits() {
        var root = Fixture();
        using var host = await StartAsync("--code-root", root);
        await host.InitializeAsync();

        var tools = await host.ToolsListAsync();
        var names = tools.Select(static tool => tool["name"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToList();
        await Assert.That(string.Join(' ', names)).IsEqualTo(
            string.Join(' ', _default.Concat(["poly_analyze", "poly_conversions", "poly_impact"]).Order(StringComparer.Ordinal)));
        var tool = tools.Single(item => (string)item["name"]! == "poly_impact")!;
        await Assert.That((string)tool["description"]!).Contains("grep");
        await Assert.That((bool?)tool["annotations"]!["readOnlyHint"]).IsTrue();

        var result = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_impact",
            ["arguments"] = new JsonObject { ["symbol"] = "Lib.Target.Value", ["path"] = "Test.slnx" },
        }))["result"]!;
        await Assert.That((bool?)result["isError"] ?? false).IsFalse().Because(result.ToJsonString());
        var answer = result["structuredContent"]!;
        await Assert.That((string)answer["status"]!).IsEqualTo("resolved");
        await Assert.That((string)answer["declaringProject"]!).IsEqualTo("Lib/Lib.csproj");
        await Assert.That(answer["projects"]!.AsArray().Any(project => (string)project!["project"]! == "Tests/Tests.csproj"
            && (bool)project["isTest"]!)).IsTrue();
        await Assert.That(answer["tests"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That(answer["dependentProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "App/App.csproj", "Tests/Tests.csproj" });
        await Assert.That((bool)answer["coverage"]!["complete"]!).IsTrue();
        var text = result["content"]!.AsArray().Single()!["text"]!.GetValue<string>();
        await Assert.That(text).Contains("Coverage: complete");

        Write(root, "App/Use.cs", """
            using Lib;
            public class Use {
                public int Run() => Target.Value();
                public int Again() => Target.Value();
            }
            """);
        var edited = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_impact",
            ["arguments"] = new JsonObject { ["symbol"] = "Lib.Target.Value", ["path"] = "Test.slnx" },
        }))["result"]!;
        await Assert.That((bool?)edited["isError"] ?? false).IsFalse().Because(edited.ToJsonString());
        await Assert.That(edited["structuredContent"]!["references"]!.AsArray()
            .Count(static hit => (string)hit!["kind"]! == "call")).IsEqualTo(3);

        var refused = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_impact",
            ["arguments"] = new JsonObject { ["symbol"] = "Lib.Target.Value", ["path"] = "../outside.slnx" },
        }))["result"]!;
        await Assert.That((bool?)refused["isError"]).IsTrue();
        await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo("PATH_REFUSED");
    }
}
