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
}
