using System.Text.Json.Nodes;

using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Mcp;

/// <summary>Conversion-only <c>poly_analyze</c> at the wire: there only with a code root, and the command's answer.
/// What it refuses is <c>Poly.Tests.Hosting.PolyConversionsToolTests</c>' job; one refusal here proves the envelope.</summary>
public class ConversionsToolTests {
    private static readonly string[] _default = [
        "poly_check", "poly_define", "poly_export", "poly_inspect", "poly_simulate",
    ];

    private static Task<McpClient> StartAsync(params string[] options) => PolyProcess.McpAsync(TimeSpan.FromSeconds(60), options: options);

    private static async Task<string> ToolNamesAsync(McpClient host) =>
        string.Join(' ', (await host.ToolsListAsync()).Select(static tool => tool["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));

    private static JsonObject ConversionArguments(string path) => new() {
        ["path"] = path,
        ["filter"] = new JsonObject { ["fact"] = new JsonArray("conversion") },
    };

    [Test]
    public async Task WithoutACodeRoot_TheToolIsNotThere() {
        using var host = await StartAsync();
        await host.InitializeAsync();

        await Assert.That(await ToolNamesAsync(host)).IsEqualTo(string.Join(' ', _default));
    }

    private static JsonObject ProjectConversion(JsonNode finding) {
        var source = finding.AsObject();
        var projected = new JsonObject();
        foreach (var key in (string[])["id", "file", "offset", "length", "line", "column", "endLine", "endColumn",
            "source", "target", "kind", "innerKind", "category", "implicit", "site", "method", "traits", "member", "constant", "occurrence"])
            if (source.TryGetPropertyValue(key, out var value))
                projected[key] = value?.DeepClone();
        return projected;
    }

    [Test]
    public async Task WithACodeRoot_PagesHoldTheConversionFacts() {
        var directory = DemoPackage.Write();
        var command = await PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll,
            ["conversions", directory, "--schema", Path.Combine(directory, "schema.sql"), "--json"]));
        var expected = JsonNode.Parse(command.Stdout)!.AsObject();

        using var host = await StartAsync("--code-root", Path.GetDirectoryName(directory)!);
        await host.InitializeAsync();
        await Assert.That(await ToolNamesAsync(host)).IsEqualTo(string.Join(' ', _default.Concat(["poly_analyze", "poly_impact"]).Order(StringComparer.Ordinal)));

        var listed = new JsonArray();
        var entries = new JsonArray();
        string? cursor = null;
        do {
            var arguments = ConversionArguments("demo");
            arguments["schema"] = new JsonArray("demo/schema.sql");
            arguments["limit"] = 4;
            arguments["cursor"] = cursor;
            var response = (await host.CallAsync("tools/call", new JsonObject { ["name"] = "poly_analyze", ["arguments"] = arguments }))["result"]!;
            var page = response["structuredContent"]!.DeepClone().AsObject();
            var text = response["content"]!.AsArray().Single()!["text"]!.GetValue<string>();
            await Assert.That(text).Contains("Coverage: partial");
            await Assert.That(text).DoesNotContain("Entries:");
            var findings = page["findings"]!.AsArray();
            await Assert.That(findings.All(static finding => (string)finding!["factKind"]! == "conversion")).IsTrue();
            await Assert.That(page["diagnostics"]!.AsArray().Count).IsEqualTo(findings.Count);
            await Assert.That(page["summary"]!["matched"]!.GetValue<int>()).IsEqualTo(11);
            await Assert.That(page["summary"]!["found"]!.GetValue<int>()).IsEqualTo(11);
            await Assert.That(page["coverage"]!["complete"]!.GetValue<bool>()).IsEqualTo(expected["coverage"]!["complete"]!.GetValue<bool>());
            await Assert.That(page["coverage"]!["totals"]!.ToJsonString()).IsEqualTo(expected["coverage"]!["totals"]!.ToJsonString());
            foreach (var finding in findings)
                listed.Add(ProjectConversion(finding!));
            foreach (var entry in page["coverage"]!["entries"]!.AsArray())
                entries.Add(entry!.DeepClone());
            cursor = (string?)page["page"]!["nextCursor"];
        } while (cursor is not null);
        await Assert.That(listed.Count).IsEqualTo(11);
        await Assert.That(listed.ToJsonString()).IsEqualTo(expected["conversions"]!.ToJsonString());
        await Assert.That(entries.ToJsonString()).IsEqualTo(expected["coverage"]!["entries"]!.ToJsonString());

        (JsonObject Arguments, string Code)[] refusals = [
            (new() { ["path"] = "../" }, "PATH_REFUSED"),
            (new() { ["path"] = "none" }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["limit"] = "4" }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["schema"] = new JsonArray(1) }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["filter"] = new JsonObject { ["unknown"] = true } }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["root"] = "/" }, "UNKNOWN_ARGUMENT"),
            (new(), "INVALID_ARGUMENT"),
        ];
        foreach (var (arguments, code) in refusals) {
            var row = arguments.ToJsonString();
            var refused = (await host.CallAsync("tools/call", new JsonObject { ["name"] = "poly_analyze", ["arguments"] = arguments }))["result"]!;
            await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo(code).Because(row);
            await Assert.That((bool?)refused["isError"]).IsTrue().Because(row);
        }
    }

    [Test]
    public async Task CodeRoot_ThatIsNoDirectoryOrGivenTwice_StopsTheHost() {
        var directory = HostingTestSupport.TempDir();
        string[][] invocations = [["--code-root", Path.Combine(directory, "none")], ["--code-root", ""], ["--code-root"], ["--code-root", directory, "--code-root", directory], ["--allow-project-eval"]];
        foreach (var options in invocations) {
            var run = await PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, ["mcp", .. options]) { KeepStdinOpen = false });
            await Assert.That(run.ExitCode).IsEqualTo(1).Because(string.Join(' ', options));
            await Assert.That(run.Stdout).IsEmpty();
        }
    }

    [Test]
    public async Task Project_IsRefusedByDefault_AndOptInResolvesItsEvaluationInsideTheRoot() {
        var root = await ProjectFixture.RestoredAsync();

        using (var plain = await StartAsync("--code-root", root)) {
            await plain.InitializeAsync();
            var refused = (await plain.CallAsync("tools/call", new JsonObject {
                ["name"] = "poly_analyze",
                ["arguments"] = ConversionArguments("App.csproj"),
            }))["result"]!;
            await Assert.That((bool?)refused["isError"]).IsTrue();
            await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo("PATH_REFUSED");
        }

        using var host = await StartAsync("--code-root", root, "--allow-project-eval");
        await host.InitializeAsync();
        var arguments = ConversionArguments("App.csproj");
        arguments["language"] = "csharp";
        var answer = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_analyze",
            ["arguments"] = arguments,
        }))["result"]!;
        await Assert.That((bool?)answer["isError"] ?? false).IsFalse().Because(answer.ToJsonString());
        var page = answer["structuredContent"]!;
        var findings = page["findings"]!.AsArray();
        await Assert.That(findings.Any(static fact =>
            (string)fact!["source"]! == "long" && (string)fact["target"]! == "float")).IsTrue().Because(page.ToJsonString());
        await Assert.That(page["coverage"]!["entries"]!.AsArray().All(static entry =>
            !((string)entry!["code"]!).StartsWith("CS", StringComparison.Ordinal))).IsTrue().Because(page["coverage"]!.ToJsonString());
        await Assert.That((int)page["coverage"]!["totals"]!["documents"]!).IsEqualTo(1);
    }

    [Test]
    public async Task WithOptIn_AnalyzerAndAdditionalFilesOutsideTheRoot_AreSkippedAndLedgered() {
        var root = await ProjectFixture.RestoredAsync();
        using var host = await StartAsync("--code-root", root, "--allow-project-eval");
        await host.InitializeAsync();

        var arguments = ConversionArguments("OutsideInputs.csproj");
        arguments["language"] = "csharp";
        var answer = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_analyze",
            ["arguments"] = arguments,
        }))["result"]!;

        await Assert.That((bool?)answer["isError"] ?? false).IsFalse().Because(answer.ToJsonString());
        var entries = answer["structuredContent"]!["coverage"]!["entries"]!.AsArray();
        await Assert.That(entries.Any(static entry =>
            (string)entry!["construct"]! == "source-generator" && (string)entry["code"]! == "outside-root")).IsTrue().Because(answer.ToJsonString());
        await Assert.That(entries.Any(static entry =>
            (string)entry!["construct"]! == "additional-file" && (string)entry["code"]! == "outside-root")).IsTrue().Because(answer.ToJsonString());
    }

    [Test]
    public async Task WithOptIn_Framework_SelectsOneTargetOfMultiTargetProject() {
        var root = await ProjectFixture.RestoredMultiAsync();
        using var host = await StartAsync("--code-root", root, "--allow-project-eval");
        await host.InitializeAsync();

        var arguments = ConversionArguments("multi/Multi.csproj");
        arguments["language"] = "csharp";
        var refused = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_analyze",
            ["arguments"] = arguments,
        }))["result"]!;
        await Assert.That((bool?)refused["isError"]).IsTrue();
        await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo("INVALID_ARGUMENT");

        arguments = ConversionArguments("multi/Multi.csproj");
        arguments["language"] = "csharp";
        arguments["framework"] = "net11.0";
        var answer = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_analyze",
            ["arguments"] = arguments,
        }))["result"]!;
        await Assert.That((bool?)answer["isError"] ?? false).IsFalse().Because(answer.ToJsonString());
        var findings = answer["structuredContent"]!["findings"]!.AsArray();
        await Assert.That(findings.Any(static fact =>
            (string)fact!["source"]! == "long" && (string)fact["target"]! == "float")).IsTrue().Because(answer.ToJsonString());
    }

    [Test]
    public async Task WithOptIn_ProjectReferenceOutsideRoot_DoesNotAddItsDocuments() {
        var outer = HostingTestSupport.TempDir();
        var referenced = Path.Combine(outer, "Ref");
        var root = Path.Combine(outer, "root");
        Directory.CreateDirectory(referenced);
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(referenced, "Ref.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(referenced, "Ref.cs"), "public class Ref { public float F(long x) => x; }");
        File.WriteAllText(Path.Combine(root, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Ref/Ref.csproj" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(root, "A.cs"), "public class C { }");
        var restore = await PolyProcess.RunAsync(new ChildSpec("restore", [Path.Combine(root, "App.csproj"), "-nodeReuse:false"]));
        await Assert.That(restore.ExitCode).IsEqualTo(0).Because(restore.Stdout + restore.Stderr);
        var build = await PolyProcess.RunAsync(new ChildSpec("build", [Path.Combine(referenced, "Ref.csproj"), .. PolyProcess.IsolatedBuildSwitches]));
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        using var host = await StartAsync("--code-root", root, "--allow-project-eval");
        await host.InitializeAsync();
        var arguments = ConversionArguments("App.csproj");
        arguments["language"] = "csharp";
        var answer = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_analyze",
            ["arguments"] = arguments,
        }))["result"]!;

        await Assert.That((bool?)answer["isError"] ?? false).IsFalse().Because(answer.ToJsonString());
        var page = answer["structuredContent"]!;
        await Assert.That((int)page["coverage"]!["totals"]!["documents"]!).IsEqualTo(1);
        await Assert.That(page["findings"]!.AsArray().Any(static fact => (string?)fact!["source"] == "long")).IsFalse();
    }

    [Test]
    public async Task WithOptIn_ToolsAreNotPublishedReadOnly() {
        using var host = await StartAsync("--code-root", HostingTestSupport.TempDir(), "--allow-project-eval");
        await host.InitializeAsync();
        var tools = await host.ToolsListAsync();
        foreach (var name in (string[])["poly_analyze"]) {
            var annotations = tools.Single(tool => (string)tool["name"]! == name)["annotations"]!;
            await Assert.That((bool?)annotations["readOnlyHint"]).IsFalse().Because(name);
            await Assert.That((bool?)annotations["idempotentHint"]).IsFalse().Because(name);
            await Assert.That((bool?)annotations["openWorldHint"]).IsTrue().Because(name);
        }
    }

    [Test]
    public async Task WithOptIn_PathTraversalAndCompileItemsOutsideTheRoot_AreRefused() {
        var root = await ProjectFixture.RestoredAsync();
        using var host = await StartAsync("--code-root", root, "--allow-project-eval");
        await host.InitializeAsync();

        foreach (var path in (string[])["../secret.cs", "Escape.csproj"]) {
            var arguments = ConversionArguments(path);
            arguments["language"] = "csharp";
            var refused = (await host.CallAsync("tools/call", new JsonObject {
                ["name"] = "poly_analyze",
                ["arguments"] = arguments,
            }))["result"]!;
            await Assert.That((bool?)refused["isError"]).IsTrue().Because(path);
            await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo("PATH_REFUSED").Because(path);
        }
    }
}
