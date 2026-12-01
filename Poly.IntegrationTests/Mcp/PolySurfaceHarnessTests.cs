using System.Text.Json.Nodes;

namespace Poly.IntegrationTests.Mcp;

/// <summary>
/// The one wire test of the v2 harness: the built server over stdio, decoded into the harness's typed result.
/// The in-process harness contract is <c>Poly.Tests.Mcp.PolySurfaceHarnessTests</c>' job.
/// </summary>
public class PolySurfaceHarnessTests {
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
    /// The only wire test here. Rows overlap <c>McpProtocolTests.CallerErrors_ReturnTypedErrors_AtTheWire</c>
    /// on purpose: that test pins the wire, this one pins the harness decode. Envelope fields only,
    /// never Data: the wire casing differs from the in-process one.
    /// </summary>
    [Test]
    public async Task Harness_ReturnsTypedErrorCodes_ForWrongTypeAndMissingArgs() {
        using var host = await PolycProcess.McpAsync(TimeSpan.FromSeconds(20));
        await host.InitializeAsync();
        var opened = HarnessResult.FromEnvelope(await host.ToolAsync("poly_workspace", new JsonObject { ["name"] = "Wire" }));
        var workspace = opened.Workspace!;

        var rows = new (string Row, string Tool, JsonObject Arguments, string Code, string[] Fragments)[] {
            ("reset:\"yes\" names reset/boolean", "poly_simulate",
                new JsonObject { ["workspace"] = workspace, ["steps"] = "[]", ["reset"] = "yes" },
                "INVALID_ARGUMENT", ["reset", "boolean"]),
            ("a missing required steps", "poly_simulate",
                new JsonObject { ["workspace"] = workspace },
                "INVALID_ARGUMENT", ["steps"]),
            ("a missing required workspace", "poly_define",
                new JsonObject { ["poly"] = Valid },
                "WORKSPACE_REQUIRED", ["poly_workspace"]),
            ("an unknown argument names the valid ones", "poly_guide",
                new JsonObject { ["bogus"] = 1 },
                "UNKNOWN_ARGUMENT", ["Valid: topic"]),
        };

        var observed = new List<HarnessResult>();
        foreach (var row in rows)
            observed.Add(HarnessResult.FromEnvelope(await host.ToolAsync(row.Tool, row.Arguments)));

        var table = string.Join("\n", rows.Select((row, i) => $"  {row.Row} => {observed[i].Code}: {observed[i].Summary}"));
        await Assert.That(opened.Success).IsTrue().Because(opened.Summary);
        for (var i = 0; i < rows.Length; i++) {
            await Assert.That(observed[i].Success).IsFalse().Because($"{rows[i].Row}\nobserved:\n{table}");
            await Assert.That(observed[i].Code).IsEqualTo(rows[i].Code).Because($"{rows[i].Row}\nobserved:\n{table}");
            foreach (var fragment in rows[i].Fragments)
                await Assert.That(observed[i].Summary).Contains(fragment).Because($"{rows[i].Row}\nobserved:\n{table}");
        }

        await Assert.That(observed[2].Next).Contains("poly_workspace");
    }
}