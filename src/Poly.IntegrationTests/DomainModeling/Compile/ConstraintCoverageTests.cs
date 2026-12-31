using System.Text.Json.Nodes;

namespace Poly.IntegrationTests.DomainModeling.Compile;

/// <summary>
/// C-05 (#684) at the stdio door: the MCP define path refuses a constraint no loaded library compiles.
/// The in-process doors are <c>Poly.Tests.DomainModeling.Compile.ConstraintCoverageTests</c>' job.
/// </summary>
public class ConstraintCoverageTests {
    [Test]
    public async Task PolyMcp_PolyDefine_UsesStorageUnique_IsRejectedWithDMLIB001_AndKeepsTheRevision() {
        const string Rejected = """
            domain StorageOnly
            uses storage

            Agent: public entity {
              Email: Text unique
            }
            """;
        const string Accepted = """
            domain StorageOnly
            uses storage
            uses persistence

            Agent: public entity {
              Email: Text unique
            }
            """;

        using var host = await PolyProcess.McpAsync();
        await host.InitializeAsync();
        var rejected = await host.ToolAsync("poly_define", new JsonObject { ["name"] = "StorageOnly", ["poly"] = Rejected });
        var workspace = rejected["state"]!["workspace"]!.GetValue<string>();
        var before = rejected["state"]!["revision"]!.GetValue<long>();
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