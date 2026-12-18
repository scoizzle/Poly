using System.Text.Json.Nodes;

namespace Poly.IntegrationTests.DomainModeling.Compile;

/// <summary>
/// C-05 (#684) at the stdio door: the MCP define path refuses a constraint no loaded library compiles.
/// The in-process doors are <c>Poly.Tests.DomainModeling.Compile.ConstraintCoverageTests</c>' job.
/// </summary>
public class ConstraintCoverageTests {
    [Test]
    public async Task PolycMcp_PolyDefine_UsesStorageUnique_IsRejectedWithDMLIB001_AndKeepsTheRevision() {
        const string Rejected = """
            domain StorageOnly
            uses storage

            Agent: entity {
              Email: Text unique
            }
            """;
        const string Accepted = """
            domain StorageOnly
            uses storage
            uses persistence

            Agent: entity {
              Email: Text unique
            }
            """;

        using var host = await PolycProcess.McpAsync();
        await host.InitializeAsync();
        var opened = await host.ToolAsync("poly_workspace", new JsonObject { ["name"] = "StorageOnly" });
        var workspace = opened["state"]!["workspace"]!.GetValue<string>();
        var before = opened["state"]!["revision"]!.GetValue<long>();

        var rejected = await host.ToolAsync("poly_define", new JsonObject { ["workspace"] = workspace, ["poly"] = Rejected });
        await Assert.That(rejected["ok"]!.GetValue<bool>()).IsFalse();
        var findings = rejected["findings"]!.AsArray();
        var refusal = findings.FirstOrDefault(f =>
            string.Equals(f!["code"]?.GetValue<string>(), "DMLIB001", StringComparison.Ordinal)
            && string.Equals(f!["severity"]!.GetValue<string>(), "Error", StringComparison.OrdinalIgnoreCase));
        await Assert.That(refusal).IsNotNull();
        await Assert.That(refusal!["message"]!.GetValue<string>()).Contains("uses persistence");
        await Assert.That(rejected["state"]!["revision"]!.GetValue<long>()).IsEqualTo(before);

        var accepted = await host.ToolAsync("poly_define", new JsonObject { ["workspace"] = workspace, ["poly"] = Accepted });
        await Assert.That(accepted["ok"]!.GetValue<bool>()).IsTrue();
        await Assert.That(accepted["state"]!["revision"]!.GetValue<long>()).IsEqualTo(before + 1);
    }
}