using System.Text.Json.Nodes;

using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Mcp;

/// <summary><c>poly_analyze</c> at the wire: there with a code root, the command's answer paged, and one refusal.</summary>
public class AnalyzeToolTests {
    private static readonly string[] _default = [
        "poly_check", "poly_define", "poly_export", "poly_guide", "poly_inspect", "poly_simulate", "poly_workspace",
    ];

    private static Task<McpClient> StartAsync(params string[] options) => PolyProcess.McpAsync(TimeSpan.FromSeconds(60), options: options);

    private static async Task<string> ToolNamesAsync(McpClient host) =>
        string.Join(' ', (await host.ToolsListAsync()).Select(static tool => tool["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));

    [Test]
    public async Task WithACodeRoot_PagesHoldTheCommandsJson() {
        var directory = DemoPackage.Write();
        var command = await PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll,
            ["analyze", directory, "--schema", Path.Combine(directory, "schema.sql"), "--json"]));
        var expected = JsonNode.Parse(command.Stdout)!.AsObject();

        using var host = await StartAsync("--code-root", Path.GetDirectoryName(directory)!);
        await host.InitializeAsync();
        await Assert.That(await ToolNamesAsync(host)).IsEqualTo(
            string.Join(' ', _default.Concat(["poly_analyze", "poly_conversions"]).Order(StringComparer.Ordinal)));

        var listed = new JsonArray();
        var diagnostics = new JsonArray();
        string? cursor = null;
        do {
            var arguments = new JsonObject { ["path"] = "demo", ["schema"] = new JsonArray("demo/schema.sql"), ["limit"] = 3, ["cursor"] = cursor };
            var response = (await host.CallAsync("tools/call", new JsonObject { ["name"] = "poly_analyze", ["arguments"] = arguments }))["result"]!;
            var page = response["structuredContent"]!.DeepClone().AsObject();
            await Assert.That(response["content"]!.AsArray().Single()!["text"]!.GetValue<string>()).Contains("Coverage: partial");
            foreach (var finding in page["findings"]!.AsArray())
                listed.Add(finding!.DeepClone());
            foreach (var diagnostic in page["diagnostics"]!.AsArray())
                diagnostics.Add(diagnostic!.DeepClone());
            await Assert.That(page["diagnostics"]!.AsArray().Count).IsEqualTo(page["findings"]!.AsArray().Count);
            cursor = (string?)page["page"]!["nextCursor"];
            page.Remove("page");
            page["findings"] = expected["findings"]!.DeepClone();
            page["diagnostics"] = expected["diagnostics"]!.DeepClone();
            await Assert.That(page.ToJsonString()).IsEqualTo(expected.ToJsonString());
        } while (cursor is not null);
        await Assert.That(listed.ToJsonString()).IsEqualTo(expected["findings"]!.ToJsonString());
        await Assert.That(diagnostics.ToJsonString()).IsEqualTo(expected["diagnostics"]!.ToJsonString());

        (JsonObject Arguments, string Code)[] refusals = [
            (new() { ["path"] = "../" }, "PATH_REFUSED"),
            (new() { ["path"] = "none" }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["limit"] = "3" }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["kind"] = new JsonArray("nope") }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["root"] = "/" }, "UNKNOWN_ARGUMENT"),
        ];
        foreach (var (arguments, code) in refusals) {
            var row = arguments.ToJsonString();
            var refused = (await host.CallAsync("tools/call", new JsonObject { ["name"] = "poly_analyze", ["arguments"] = arguments }))["result"]!;
            await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo(code).Because(row);
            await Assert.That((bool?)refused["isError"]).IsTrue().Because(row);
        }
    }

    [Test]
    public async Task Project_IsRefusedByDefault_AndOptInResolvesItsEvaluationInsideTheRoot() {
        var root = await ProjectFixture.RestoredAsync();

        using (var plain = await StartAsync("--code-root", root)) {
            await plain.InitializeAsync();
            var refused = (await plain.CallAsync("tools/call", new JsonObject {
                ["name"] = "poly_analyze",
                ["arguments"] = new JsonObject { ["path"] = "App.csproj" },
            }))["result"]!;
            await Assert.That((bool?)refused["isError"]).IsTrue();
            await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo("PATH_REFUSED");
        }

        using var host = await StartAsync("--code-root", root, "--allow-project-eval");
        await host.InitializeAsync();
        var answer = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_analyze",
            ["arguments"] = new JsonObject { ["path"] = "App.csproj", ["language"] = "csharp" },
        }))["result"]!;
        await Assert.That((bool?)answer["isError"] ?? false).IsFalse().Because(answer.ToJsonString());
        var page = answer["structuredContent"]!;
        var entries = page["coverage"]!["entries"]!.AsArray();
        await Assert.That(entries.Any(static entry =>
            (string)entry!["construct"]! == "source-generator" && (string)entry["code"]! == "outside-root")).IsTrue().Because(page["coverage"]!.ToJsonString());
        await Assert.That(entries.All(static entry =>
            !((string)entry!["code"]!).StartsWith("CS", StringComparison.Ordinal))).IsTrue().Because(page["coverage"]!.ToJsonString());
        var finding = page["findings"]!.AsArray().Single()!;
        await Assert.That(((string)finding["source"]!, (string)finding["target"]!)).IsEqualTo(("long", "float"));
        await Assert.That((int)page["coverage"]!["totals"]!["documents"]!).IsEqualTo(1);
    }

    [Test]
    public async Task WithOptIn_PathTraversalAndCompileItemsOutsideTheRoot_AreRefused() {
        var root = await ProjectFixture.RestoredAsync();
        using var host = await StartAsync("--code-root", root, "--allow-project-eval");
        await host.InitializeAsync();

        foreach (var path in (string[])["../secret.cs", "Escape.csproj"]) {
            var refused = (await host.CallAsync("tools/call", new JsonObject {
                ["name"] = "poly_analyze",
                ["arguments"] = new JsonObject { ["path"] = path, ["language"] = "csharp" },
            }))["result"]!;
            await Assert.That((bool?)refused["isError"]).IsTrue().Because(path);
            await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo("PATH_REFUSED").Because(path);
        }
    }

    [Test]
    public async Task Tools_PublishUnifiedCamelCaseArguments_IncludingLanguage() {
        using var host = await StartAsync("--code-root", HostingTestSupport.TempDir());
        await host.InitializeAsync();
        var tools = await host.ToolsListAsync();
        foreach (var tool in tools) {
            var properties = tool["inputSchema"]!["properties"]!.AsObject();
            foreach (var property in properties) {
                await Assert.That(System.Text.RegularExpressions.Regex.IsMatch(property.Key, "^[a-z][a-zA-Z0-9]*$")).IsTrue()
                    .Because($"{tool["name"]}:{property.Key}");
                await Assert.That(property.Key).IsNotEqualTo("lang").Because($"{tool["name"]} must use language");
            }
        }
        foreach (var name in (string[])["poly_analyze", "poly_conversions"]) {
            var properties = tools.Single(tool => (string)tool["name"]! == name)["inputSchema"]!["properties"]!.AsObject();
            await Assert.That(properties.ContainsKey("language")).IsTrue().Because(name);
            await Assert.That(properties.ContainsKey("framework")).IsTrue().Because(name);
        }
    }
}
