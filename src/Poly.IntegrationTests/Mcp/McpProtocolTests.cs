using System.Text.Json.Nodes;

namespace Poly.IntegrationTests.Mcp;

/// <summary>
/// The wire contract for caller mistakes. One filter, derived from each tool's published
/// <c>inputSchema</c>, runs before the SDK binder, so an unknown name, a wrong JSON type, or a
/// missing workspace comes back as a typed envelope instead of <c>INTERNAL_ERROR</c>.
/// The validator and boundary in process are <c>Poly.Tests.Integration.McpArgumentValidationTests</c>.
/// </summary>
public class McpProtocolTests {
    private const string Valid = """
        domain V2
        Product: entity {
          Total: Number range(0, 100)
          Draft: stage { Submit: action { transition to Active } }
          Active: stage {}
        }
        """;

    [Test]
    public async Task CallerErrors_ReturnTypedErrors_AtTheWire() {
        using var host = await PolycProcess.McpAsync(TimeSpan.FromSeconds(20));
        await host.InitializeAsync();
        var workspace = await OpenWorkspaceAsync(host);

        // One defect per row: every other argument in the row is valid. Every row runs before
        // any assertion, so one run reports all of them.
        var explicitNull = JsonNode.Parse("""{"workspace":null}""")!.AsObject();
        explicitNull["poly"] = Valid;
        var rows = new (string Row, string Tool, JsonObject Arguments, string Code, string[] Fragments)[] {
            ("reset:\"yes\" names reset/boolean", "poly_simulate",
                new JsonObject { ["workspace"] = workspace, ["steps"] = "[]", ["reset"] = "yes" },
                "INVALID_ARGUMENT", ["reset", "boolean"]),
            ("a missing required workspace", "poly_define",
                new JsonObject { ["poly"] = Valid },
                "WORKSPACE_REQUIRED", ["poly_workspace"]),
            // A4 characterisation, green on master: blank and explicit null already reach
            // TryWorkspace, so the filter hands both to the tool body instead of re-producing it.
            ("workspace:\"\" is blank", "poly_define",
                new JsonObject { ["workspace"] = "", ["poly"] = Valid },
                "WORKSPACE_REQUIRED", ["poly_workspace"]),
            ("workspace:null is explicit null", "poly_define",
                explicitNull,
                "WORKSPACE_REQUIRED", ["poly_workspace"]),
            ("workspace:42 is the wrong type", "poly_define",
                new JsonObject { ["workspace"] = 42, ["poly"] = Valid },
                "INVALID_ARGUMENT", ["workspace", "string"]),
            // N1: a missing workspace must not mask a defect in another argument.
            ("a wrong-typed steps with no workspace names steps", "poly_simulate",
                new JsonObject { ["steps"] = 42 },
                "INVALID_ARGUMENT", ["steps"]),
            // #488's repro is inverted below (`Simulate_StepsAsArray_RunsTheSameScenarioAsItsJsonText`):
            // M-07 widens `steps` to array-or-string, so the refusal this row used to pin now
            // covers the JSON kinds that union still does not take.
            ("steps as a boolean is the wrong type", "poly_simulate",
                new JsonObject { ["workspace"] = workspace, ["steps"] = true },
                "INVALID_ARGUMENT", ["steps", "array or string"]),
            ("steps: null is not a step list", "poly_simulate",
                new JsonObject { ["workspace"] = workspace, ["steps"] = null },
                "INVALID_ARGUMENT", ["steps", "array or string"]),
            // Green on master: the unknown-name error is not folded into INVALID_ARGUMENT.
            ("an unknown argument still names the valid ones", "poly_guide",
                new JsonObject { ["bogus"] = 1 },
                "UNKNOWN_ARGUMENT", ["Valid: topic"]),
        };

        var observed = new List<(string Code, string Summary)>();
        foreach (var row in rows) {
            var result = await host.ToolAsync(row.Tool, row.Arguments);
            observed.Add((result["errorCode"]?.GetValue<string>() ?? "<none>",
                result["summary"]?.GetValue<string>() ?? ""));
        }

        var table = string.Join("\n", rows.Select((row, i) => $"  {row.Row} => {observed[i].Code}: {observed[i].Summary}"));
        for (var i = 0; i < rows.Length; i++) {
            await Assert.That(observed[i].Code).IsEqualTo(rows[i].Code)
                .Because($"{rows[i].Row}\nobserved:\n{table}");
            foreach (var fragment in rows[i].Fragments)
                await Assert.That(observed[i].Summary).Contains(fragment)
                    .Because($"{rows[i].Row}\nobserved:\n{table}");
        }

        // N2: an explicit null on a nullable optional string is valid at the wire.
        var nullTopic = await host.ToolAsync("poly_guide", JsonNode.Parse("""{"topic":null}""")!.AsObject());
        await Assert.That(nullTopic["ok"]?.GetValue<bool>()).IsTrue();
    }

    /// <summary>
    /// #488: an agent's natural `steps` is the array the description names, not its escaped JSON
    /// text. M-07 publishes `steps` as array-or-string and both forms are one scenario — this was
    /// pinned invalid until then, so the assertion is inverted rather than deleted: the refusal
    /// for a JSON kind the union does not take lives on in the number, boolean and null rows above.
    /// </summary>
    [Test]
    public async Task Simulate_StepsAsArray_RunsTheSameScenarioAsItsJsonText() {
        using var host = await PolycProcess.McpAsync(TimeSpan.FromSeconds(20));
        await host.InitializeAsync();
        var workspace = await OpenWorkspaceAsync(host);
        await host.ToolAsync("poly_define", new JsonObject { ["workspace"] = workspace, ["poly"] = Valid });

        // The second step reaches the first through its alias, so the trace only matches when the
        // array really ran as steps instead of being echoed back as an unparsed value.
        var steps = new JsonArray(
            JsonNode.Parse("""{"op":"create","entity":"Product","properties":{"Total":42},"as":"p"}""")!,
            JsonNode.Parse("""{"op":"get","instanceId":"p"}""")!);
        var arrayForm = await SimulateAsync(host, workspace, steps.DeepClone());
        var textForm = await SimulateAsync(host, workspace, steps.ToJsonString());

        await Assert.That(arrayForm["ok"]?.GetValue<bool>()).IsTrue()
            .Because($"the array form must run, not be refused: {arrayForm.ToJsonString()}");
        await Assert.That(arrayForm["data"]!["count"]!.GetValue<int>()).IsEqualTo(2);
        await Assert.That(arrayForm["data"]!["failedAt"]).IsNull();
        await Assert.That(Outcomes(arrayForm)).IsEqualTo("create:True,get:True")
            .Because("the get resolves the alias the create bound");
        await Assert.That(Outcomes(textForm)).IsEqualTo(Outcomes(arrayForm))
            .Because("an array and its JSON text are the same scenario");

        // A step that is not an object is the body's failure in either form, never the wire's.
        var badArray = await SimulateAsync(host, workspace, JsonNode.Parse("[1]")!);
        var badText = await SimulateAsync(host, workspace, JsonValue.Create("[1]")!);
        await Assert.That(badArray["data"]!["failedAt"]!.GetValue<int>()).IsEqualTo(0);
        await Assert.That(badText["data"]!["failedAt"]!.GetValue<int>()).IsEqualTo(0);
        await Assert.That(badArray["data"]!["trace"]!.ToJsonString())
            .IsEqualTo(badText["data"]!["trace"]!.ToJsonString());
    }

    private static Task<JsonNode> SimulateAsync(McpClient host, string workspace, JsonNode steps) =>
        host.ToolAsync("poly_simulate", new JsonObject { ["workspace"] = workspace, ["steps"] = steps });

    private static string Outcomes(JsonNode result) => string.Join(",", result["data"]!["trace"]!.AsArray()
        .Select(step => $"{step!["op"]!.GetValue<string>()}:{step["ok"]!.GetValue<bool>()}"));

    private static async Task<string> OpenWorkspaceAsync(McpClient host) {
        var created = await host.ToolAsync("poly_workspace", new JsonObject { ["name"] = "Protocol" });
        return created["state"]!["workspace"]!.GetValue<string>();
    }
}