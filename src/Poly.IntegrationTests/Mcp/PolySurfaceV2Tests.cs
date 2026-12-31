using System.Text.Json;
using System.Text.Json.Nodes;

namespace Poly.IntegrationTests.Mcp;

/// <summary>
/// The stdio wire surface of the built server: started through <see cref="PolyProcess.McpAsync"/>, so every
/// host holds a child slot and is killed as a tree on dispose. The in-process tool-object contract is
/// <c>Poly.Tests.Mcp.PolySurfaceV2Tests</c>' job.
/// </summary>
public class PolySurfaceV2Tests {
    private const string Valid = """
        domain V2
        Product: public entity {
          Total: Number range(0, 100)
          Note: Text optional
          Draft: stage { Submit: public action { transition to Active } }
          Active: stage {}
        }
        """;

    private static async Task TextCarriesEssentialsAndStructuredKeepsDetailAsync(
        Func<string, Dictionary<string, object?>, Task<JsonNode>> call) {
            var definedIn = await call("poly_define", new Dictionary<string, object?> { ["name"] = "Surf", ["poly"] = Valid });
            var handle = definedIn["result"]!["structuredContent"]!["state"]!["workspace"]!.GetValue<string>();
            var definedText = TextOf(definedIn);
            await Assert.That(definedText).Contains("workspace: " + handle);
            await Assert.That(definedText).Contains("next:");
            await Assert.That(definedText).DoesNotContain("\"findings\":[");
            await Assert.That(definedIn["result"]!["structuredContent"]!["ok"]!.GetValue<bool>()).IsTrue();
            await Assert.That(definedIn["result"]!["structuredContent"]!["summary"]).IsNotNull();
            await Assert.That(TextOf(definedIn).Length)
                .IsLessThan(definedIn["result"]!["structuredContent"]!.ToJsonString().Length);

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
    }

    private static async Task ExportTextCarriesBodyInlineAndPathWhenLargeAsync(
        Func<string, Dictionary<string, object?>, Task<JsonNode>> call) {
            var big = "domain Big\n" + string.Concat(Enumerable.Range(0, 60).Select(i =>
                $"Entity{i}: entity {{\n  Name{i}: Text\n  Total{i}: Number range(0, 100)\n}}\n"));
            var defined = await call("poly_define", new Dictionary<string, object?> { ["poly"] = big });
            var handle = defined["result"]!["structuredContent"]!["state"]!["workspace"]!.GetValue<string>();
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
    }

    /// <summary>
    /// #1235: a large export is content-addressed, so a second export of the same model reuses
    /// one temp file that stays readable and is tracked by the session store for removal.
    /// </summary>
    private static async Task ExportedTempFileIsContentAddressedAndStaysReadableAsync(
        Func<string, Dictionary<string, object?>, Task<JsonNode>> call) {
            var big = "domain Leak\n" + string.Concat(Enumerable.Range(0, 60).Select(i =>
                $"Entity{i}: entity {{\n  Name{i}: Text\n  Total{i}: Number range(0, 100)\n}}\n"));
            var defined = await call("poly_define", new Dictionary<string, object?> { ["poly"] = big });
            var handle = defined["result"]!["structuredContent"]!["state"]!["workspace"]!.GetValue<string>();
            await Assert.That(defined["result"]!["structuredContent"]!["ok"]!.GetValue<bool>()).IsTrue();

            var file = await call("poly_export", new Dictionary<string, object?> {
                ["workspace"] = handle,
                ["format"] = "csharp",
                ["inline"] = false,
            });
            var path = file["result"]!["structuredContent"]!["data"]!["path"]!.GetValue<string>();
            try {
                await Assert.That(File.Exists(path)).IsTrue();
                var again = await call("poly_export", new Dictionary<string, object?> {
                    ["workspace"] = handle,
                    ["format"] = "csharp",
                    ["inline"] = false,
                });
                await Assert.That(again["result"]!["structuredContent"]!["data"]!["path"]!.GetValue<string>()).IsEqualTo(path);
            }
            finally {
                File.Delete(path);
            }
    }

    [Test]
    public async Task StdioSurface_Cases() {
        using var host = new SharedStdioHost();
        var cases = new List<TestCase> {
            new("stdio/text-carries-essentials-and-structured-keeps-detail",
                "poly_define, poly_inspect, poly_simulate",
                "text carries the essentials while structured content keeps detail",
                async _ => {
                    host.Reset();
                    await host.RunAsync(TextCarriesEssentialsAndStructuredKeepsDetailAsync);
                    return CaseObservation.Pass("ok");
                }),
            new("stdio/export-text-carries-body-inline-and-path-when-large",
                "poly_export dsl inline and file",
                "inline text carries the body; file export carries path/size/hash only",
                async _ => {
                    host.Reset();
                    await host.RunAsync(ExportTextCarriesBodyInlineAndPathWhenLargeAsync);
                    return CaseObservation.Pass("ok");
                }),
            new("stdio/exported-temp-file-is-content-addressed",
                "poly_export csharp inline:false twice reuses one temp file",
                "identical exports reuse one content-addressed temp file",
                async _ => {
                    host.Reset();
                    await host.RunAsync(ExportedTempFileIsContentAddressedAndStaysReadableAsync);
                    return CaseObservation.Pass("ok");
                }),
        };
        await CaseRunner.RunAsync("integration/stdio-surface", cases, expectedCount: 3);
    }

    private static string TextOf(JsonNode response) =>
        response["result"]!["content"]![0]!["text"]!.GetValue<string>();
}