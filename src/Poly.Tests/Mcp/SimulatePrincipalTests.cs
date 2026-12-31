using System.Text.Json;

using Poly.DomainModeling.Runtime;
using Poly.Mcp.Surface;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Mcp;

/// <summary>
/// #1504 slice 2: <c>poly_simulate</c> publishes and accepts an optional host principal,
/// and existing scenarios run unchanged when it is omitted.
/// </summary>
public sealed class SimulatePrincipalTests {
    private const string Shop = """
        domain PrincipalShop
        Item: entity {
          Name: Text
          Rename: action (name: Text) { assign Name to name }
        }
        """;

    [Test]
    public async Task PolySimulate_PublishesOptionalPrincipalArgument() {
        var tool = PolySurfaceTools.McpTools().Single(candidate => candidate.ProtocolTool.Name == "poly_simulate");
        var principal = tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("principal");
        await Assert.That(principal.GetProperty("description").GetString()).Contains("principal");
        var required = tool.ProtocolTool.InputSchema.TryGetProperty("required", out var requiredNames)
            && requiredNames.EnumerateArray().Any(name => name.GetString() == "principal");
        await Assert.That(required).IsFalse();
    }

    [Test]
    public async Task Principal_Json_BindsIdRolesAndClaims() {
        const string json = """{"id":"alice@example.com","roles":["reviewer"],"claims":{"Department":"ops"}}""";
        var principal = JsonSerializer.Deserialize<Principal>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        await Assert.That(principal).IsNotNull();
        await Assert.That(principal!.Id).IsEqualTo("alice@example.com");
        await Assert.That(principal.Roles).IsEquivalentTo(new[] { "reviewer" });
        await Assert.That(principal.Claims["Department"]).IsEqualTo("ops");
    }

    [Test]
    public async Task PolySimulate_PrincipalReachesSimulation_AndOmissionStaysUnchanged() {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("PrincipalShop");
        await Assert.That(harness.Define(workspace, Shop).Success).IsTrue();

        var principal = new Principal("alice@example.com", ["reviewer"], new Dictionary<string, string> {
            ["Department"] = "ops",
        });
        var withPrincipal = harness.SimulateWithPrincipal(workspace, """
            [{"op":"create","entity":"Item","properties":{"Name":"A"},"as":"i"},
             {"op":"invoke","instanceId":"i","action":"Rename","args":{"name":"B"}},
             {"op":"get","instanceId":"i"}]
            """, principal);
        var without = harness.Simulate(workspace, """
            [{"op":"create","entity":"Item","properties":{"Name":"C"},"as":"i"},
             {"op":"invoke","instanceId":"i","action":"Rename","args":{"name":"D"}},
             {"op":"get","instanceId":"i"}]
            """);

        await Assert.That(withPrincipal.Step(0).Ok).IsTrue().Because(withPrincipal.Step(0).Summary);
        await Assert.That(withPrincipal.Step(1).Ok).IsTrue().Because(withPrincipal.Step(1).Summary);
        await Assert.That(withPrincipal.Step(2).Property("Name")).IsEqualTo("B");
        await Assert.That(without.Step(0).Ok).IsTrue().Because(without.Step(0).Summary);
        await Assert.That(without.Step(1).Ok).IsTrue().Because(without.Step(1).Summary);
        await Assert.That(without.Step(2).Property("Name")).IsEqualTo("D");
    }
}
