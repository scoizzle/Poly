using System.Text.Json;
using System.Text.Json.Nodes;

namespace Poly.IntegrationTests.Mcp;

/// <summary>
/// The stdio wire surface of the built server: started through <see cref="PolycProcess.McpAsync"/>, so every
/// host holds a child slot and is killed as a tree on dispose. The in-process tool-object contract is
/// <c>Poly.Tests.Mcp.PolySurfaceV2Tests</c>' job.
/// </summary>
public class PolySurfaceV2Tests {
    private const string Valid = """
        domain V2
        Product: entity {
          Total: Number range(0, 100)
          Note: Text optional
          Draft: stage { Submit: action { transition to Active } }
          Active: stage {}
        }
        """;

    /// <summary>
    /// The real transport, not the in-process tool objects: start the built server, read
    /// the initialize instructions, and confirm the advertised catalog. The default (unset)
    /// must be v2; the v1 flag must expose 30 tools without v2 instructions.
    /// </summary>
    [Test]
    public async Task StdioSurface_DefaultAdvertisesSevenToolsAndInstructions() {
        var (instructions, tools) = await ReadSurfaceAsync();
        var names = tools.Select(t => t["name"]!.GetValue<string>())
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        await Assert.That(instructions).Contains("describe the domain you are working in");
        await Assert.That(string.Join(",", names)).IsEqualTo(
            "poly_check,poly_define,poly_export,poly_guide,poly_inspect,poly_simulate,poly_workspace");
        foreach (var tool in tools) {
            await Assert.That(tool["annotations"]).IsNotNull();
            await Assert.That(tool["outputSchema"]).IsNotNull();
            await Assert.That(tool["annotations"]!["title"]).IsNotNull();
        }
    }

    [Test]
    public async Task StdioSurface_RejectsUnknownArgumentsWithValidNames() {
        using var mcp = await PolycProcess.McpAsync(TimeSpan.FromSeconds(15));
        await mcp.InitializeAsync("2024-11-05");

        var response = await mcp.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_guide",
            ["arguments"] = new JsonObject { ["bogus"] = 1 },
        });
        var text = response["result"]!["content"]![0]!["text"]!.GetValue<string>();

        await Assert.That(response["result"]!["isError"]!.GetValue<bool>()).IsTrue();
        await Assert.That(text).Contains("UNKNOWN_ARGUMENT");
        await Assert.That(text).Contains("Valid: topic");
    }

    [Test]
    public async Task StdioSurface_TextCarriesEssentialsAndStructuredKeepsDetail() {
        await WithStdioServerAsync(async call => {
            var guide = await call("poly_guide", new Dictionary<string, object?>());
            var guideText = TextOf(guide);
            await Assert.That(guideText).Contains(guide["result"]!["structuredContent"]!["data"]!["guide"]!.GetValue<string>());

            var created = await call("poly_workspace", new Dictionary<string, object?> { ["name"] = "Surf" });
            var handle = created["result"]!["structuredContent"]!["state"]!["workspace"]!.GetValue<string>();
            var createdText = TextOf(created);
            await Assert.That(createdText).Contains("workspace: " + handle);
            await Assert.That(createdText).Contains("next:");
            await Assert.That(createdText).DoesNotContain("\"findings\":[");
            await Assert.That(created["result"]!["structuredContent"]!["ok"]!.GetValue<bool>()).IsTrue();
            await Assert.That(created["result"]!["structuredContent"]!["summary"]).IsNotNull();

            var defined = await call("poly_define", new Dictionary<string, object?> { ["workspace"] = handle, ["poly"] = Valid });
            await Assert.That(defined["result"]!["structuredContent"]!["ok"]!.GetValue<bool>()).IsTrue();
            await Assert.That(TextOf(defined).Length)
                .IsLessThan(defined["result"]!["structuredContent"]!.ToJsonString().Length);

            var inspected = await call("poly_inspect", new Dictionary<string, object?> { ["workspace"] = handle });
            await Assert.That(TextOf(inspected)).Contains("Product");

            var simulated = await call("poly_simulate", new Dictionary<string, object?> {
                ["workspace"] = handle,
                ["steps"] = """
                    [{"op":"create","entity":"Product","properties":{"Total":42},"as":"p1"},
                     {"op":"invoke","instanceId":"p1","action":"Submit"},
                     {"op":"get","instanceId":"p1"}]
                    """,
            });
            await Assert.That(TextOf(simulated)).Contains("Active");
        });
    }

    [Test]
    public async Task StdioSurface_ExportTextCarriesBodyInlineAndPathWhenLarge() {
        await WithStdioServerAsync(async call => {
            var created = await call("poly_workspace", new Dictionary<string, object?> { ["name"] = "Big" });
            var handle = created["result"]!["structuredContent"]!["state"]!["workspace"]!.GetValue<string>();
            var big = "domain Big\n" + string.Concat(Enumerable.Range(0, 60).Select(i =>
                $"Entity{i}: entity {{\n  Name{i}: Text\n  Total{i}: Number range(0, 100)\n}}\n"));
            var defined = await call("poly_define", new Dictionary<string, object?> { ["workspace"] = handle, ["poly"] = big });
            await Assert.That(defined["result"]!["structuredContent"]!["ok"]!.GetValue<bool>()).IsTrue();

            var inline = await call("poly_export", new Dictionary<string, object?> {
                ["workspace"] = handle,
                ["format"] = "dsl",
                ["inline"] = true,
            });
            var content = inline["result"]!["structuredContent"]!["data"]!["content"]!.GetValue<string>();
            await Assert.That(TextOf(inline)).StartsWith("ok — ");
            await Assert.That(TextOf(inline)).Contains($"artifact dsl {System.Text.Encoding.UTF8.GetByteCount(content)}B\n{content}");

            var file = await call("poly_export", new Dictionary<string, object?> { ["workspace"] = handle, ["format"] = "dsl" });
            var data = file["result"]!["structuredContent"]!["data"]!;
            await Assert.That(TextOf(file)).Contains(
                $"artifact dsl {data["path"]!.GetValue<string>()} {data["bytes"]!.GetValue<int>()}B sha256={data["sha256"]!.GetValue<string>()}");
            await Assert.That(TextOf(file)).DoesNotContain(content);
        });
    }

    private static string TextOf(JsonNode response) =>
        response["result"]!["content"]![0]!["text"]!.GetValue<string>();

    /// <summary>Boots the built server over stdio and hands the script a tools/call function. Through the one
    /// runner: the child holds a gate slot, and its lifetime is bounded by the client's absolute limit.</summary>
    private static async Task WithStdioServerAsync(Func<Func<string, Dictionary<string, object?>, Task<JsonNode>>, Task> script) {
        using var mcp = await PolycProcess.McpAsync(TimeSpan.FromSeconds(30));
        await mcp.InitializeAsync("2024-11-05");
        await script(async (name, arguments) => await mcp.CallAsync("tools/call", new JsonObject {
            ["name"] = name,
            ["arguments"] = JsonSerializer.SerializeToNode(arguments),
        }));
    }

    private static async Task<(string? Instructions, List<JsonObject> Tools)> ReadSurfaceAsync() {
        using var mcp = await PolycProcess.McpAsync(TimeSpan.FromSeconds(15));
        var initialized = await mcp.InitializeAsync("2024-11-05");
        var tools = (await mcp.ToolsListAsync()).ToList();
        return (initialized["instructions"]?.GetValue<string>(), tools);
    }
}