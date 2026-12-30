using System.Text.Json.Nodes;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Mcp;

/// <summary><c>poly_impact</c> at the wire: there behind <c>--code-root</c>, its structured impact answer, warm-cache
/// invalidation after an edit, sites/includeTests/writes/notFound scope and its published schema and annotations.</summary>
public class ImpactToolTests {
    private static readonly string[] _default = [
        "poly_check", "poly_define", "poly_export", "poly_inspect", "poly_simulate",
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
        Write(root, "Lib/Target.cs", "namespace Lib; public class Target { public static int Counter; public static int Value() => 1; }");
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(root, "App/Use.cs", "using Lib; public class Use { public int Run() => Target.Value(); }");
        Write(root, "App/CounterUse.cs", """
            using Lib;
            public class CounterUse {
                public int Get() => Target.Counter;
                public void Set() { Target.Counter = 1; Target.Counter += 2; }
            }
            """);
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
        await Assert.That(names.Contains("poly_impact")).IsTrue();
        var expectedFinal = _default.Concat(["poly_analyze", "poly_impact"]).Order(StringComparer.Ordinal).ToList();
        var finalSurface = names.Where(expectedFinal.Contains).Order(StringComparer.Ordinal).ToList();
        await Assert.That(string.Join(' ', finalSurface)).IsEqualTo(string.Join(' ', expectedFinal));
        var tool = tools.Single(item => (string)item["name"]! == "poly_impact")!;
        await Assert.That((string)tool["description"]!).Contains("grep");
        await Assert.That((string)tool["description"]!).Contains("untrusted");
        await Assert.That((bool?)tool["annotations"]!["readOnlyHint"]).IsTrue();
        await Assert.That((bool?)tool["annotations"]!["idempotentHint"]).IsTrue();
        await Assert.That((bool?)tool["annotations"]!["openWorldHint"] ?? false).IsFalse();
        await Assert.That((bool?)tool["annotations"]!["destructiveHint"] ?? false).IsFalse();
        var inputProperties = tool["inputSchema"]!["properties"]!.AsObject();
        await Assert.That(string.Join(' ', inputProperties.Select(pair => pair.Key).Order(StringComparer.Ordinal)))
            .IsEqualTo(string.Join(' ', new[] { "framework", "includeTests", "path", "references", "sites", "symbol" }.Order(StringComparer.Ordinal)));
        await Assert.That(inputProperties["sites"]!["enum"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "all", "callers", "writes" });
        await Assert.That(inputProperties["includeTests"]!["default"]!.GetValue<bool>()).IsTrue();
        var outputSchema = tool["outputSchema"]!.AsObject();
        var outputProperties = outputSchema["properties"]!.AsObject();
        foreach (var field in (string[])["status", "reason", "scope", "references", "projects", "callers", "writes", "tests", "coverage", "candidates", "summary"]) {
            await Assert.That(outputProperties.ContainsKey(field)).IsTrue().Because(field);
        }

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
        await Assert.That((string)answer["scope"]!["mode"]!).IsEqualTo("workspace");
        await Assert.That(answer["scope"]!["path"]!.GetValue<string>()).IsEqualTo("Test.slnx");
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

        var writesResult = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_impact",
            ["arguments"] = new JsonObject {
                ["symbol"] = "Lib.Target.Counter", ["path"] = "Test.slnx", ["sites"] = "writes",
            },
        }))["result"]!;
        await Assert.That((bool?)writesResult["isError"] ?? false).IsFalse().Because(writesResult.ToJsonString());
        var writesAnswer = writesResult["structuredContent"]!;
        await Assert.That(writesAnswer["writes"]!.AsArray().Count).IsEqualTo(2).Because(writesAnswer.ToJsonString());
        await Assert.That(writesAnswer["references"]!.AsArray().Count).IsEqualTo(2);
        await Assert.That(writesAnswer["references"]!.AsArray().All(hit => (string)hit!["kind"]! == "write")).IsTrue();
        await Assert.That((int)writesAnswer["summary"]!["writes"]!).IsEqualTo(2);

        var skippedTests = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_impact",
            ["arguments"] = new JsonObject {
                ["symbol"] = "Lib.Target.Value", ["path"] = "Test.slnx", ["includeTests"] = false,
            },
        }))["result"]!;
        await Assert.That((bool?)skippedTests["isError"] ?? false).IsFalse().Because(skippedTests.ToJsonString());
        var skippedAnswer = skippedTests["structuredContent"]!;
        await Assert.That(skippedAnswer["tests"]!.AsObject()["skipped"]!.GetValue<bool>()).IsTrue();
        await Assert.That((bool)skippedAnswer["coverage"]!["complete"]!).IsFalse();
        await Assert.That(skippedAnswer["scope"]!["skippedProjects"]!.AsArray().Select(item => (string)item!).ToList())
            .IsEquivalentTo(new[] { "Tests/Tests.csproj" });
        await Assert.That(skippedAnswer["projects"]!.AsArray().Any(project => (string)project!["project"]! == "Tests/Tests.csproj")).IsFalse();

        var notFound = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_impact",
            ["arguments"] = new JsonObject { ["symbol"] = "Lib.Target.Valu", ["path"] = "Test.slnx" },
        }))["result"]!;
        await Assert.That((bool?)notFound["isError"] ?? false).IsFalse();
        var notFoundAnswer = notFound["structuredContent"]!;
        await Assert.That((string)notFoundAnswer["status"]!).IsEqualTo("notFound");
        await Assert.That((string)notFoundAnswer["reason"]!).IsEqualTo("noDeclaration");
        await Assert.That(notFoundAnswer["candidates"]!.AsArray().Count).IsGreaterThan(0);
        await Assert.That((string)notFoundAnswer["scope"]!["mode"]!).IsEqualTo("workspace");
        await Assert.That(notFoundAnswer["scope"]!["path"]!.GetValue<string>()).IsEqualTo("Test.slnx");

        var refused = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_impact",
            ["arguments"] = new JsonObject { ["symbol"] = "Lib.Target.Value", ["path"] = "../outside.slnx" },
        }))["result"]!;
        await Assert.That((bool?)refused["isError"]).IsTrue();
        await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo("PATH_REFUSED");

        var badSites = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_impact",
            ["arguments"] = new JsonObject { ["symbol"] = "Lib.Target.Value", ["path"] = "Test.slnx", ["sites"] = "declarations" },
        }))["result"]!;
        await Assert.That((bool?)badSites["isError"]).IsTrue();
        await Assert.That((string?)badSites["structuredContent"]!["errorCode"]).IsEqualTo("INVALID_ARGUMENT");
    }

    [Test]
    public async Task WithAllowProjectEvaluation_ImpactAnnotationsAreOpenWorldAndNotReadOnly() {
        var root = Fixture();
        using var host = await StartAsync("--code-root", root, "--allow-project-eval");
        await host.InitializeAsync();

        var tools = await host.ToolsListAsync();
        var tool = tools.Single(item => (string)item["name"]! == "poly_impact")!;
        await Assert.That((bool?)tool["annotations"]!["readOnlyHint"] ?? false).IsFalse();
        await Assert.That((bool?)tool["annotations"]!["idempotentHint"] ?? false).IsFalse();
        await Assert.That((bool?)tool["annotations"]!["openWorldHint"]).IsTrue();
        await Assert.That((bool?)tool["annotations"]!["destructiveHint"] ?? false).IsFalse();
    }
}
