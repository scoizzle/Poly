using System.Text;
using System.Text.Json.Nodes;

using Poly.IntegrationTests.Hosting;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Mcp;

/// <summary>
/// Blank workspace to a served app, through one <c>poly mcp</c> process: author, check, simulate, export the
/// project, build and call it, then rename an entity and export over the same directory.
/// </summary>
// Runs SDK builds and boots a child: one of the width-limited child-process classes.
[ParallelLimiter<ChildProcessTestLimit>]
public class ProjectExportLoopTests {
    private const string Billing = """
        domain Billing
        uses sqlite
        uses http

        Customer: public entity {
          Code: Text unique
          Name: Text length(1, 80)
          invoices: many Invoice via customer

          Draft: public action (number: Text) -> Invoice {
            create in invoices { Number: number }
          }
        }

        Invoice: public entity {
          Number: Text unique
          customer: Customer via invoices

          Drafted: stage {
            Issue: public action { transition to Issued }
          }
          Issued: stage { }
        }

        Tag: public entity {
          Label: Text length(1, 20)
        }
        """;

    [Test]
    [Category("OracleFull")]
    [Timeout(600_000)]
    public async Task BlankWorkspace_ToAServedApp_ThenARenameOverTheSameDirectory(CancellationToken cancellationToken) {
        _ = cancellationToken;
        // The host stays up across two SDK builds.
        using var host = await PolyProcess.McpAsync(lifetime: TimeSpan.FromMinutes(9));
        await host.InitializeAsync();
        var workspace = (await host.ToolAsync("poly_check", new JsonObject()))["state"]!["workspace"]!.GetValue<string>();
        Task<JsonNode> Call(string tool, JsonObject arguments) {
            arguments["workspace"] = workspace;
            return host.ToolAsync(tool, arguments);
        }

        await Assert.That((await Call("poly_check", []))["data"]!["verdict"]!.GetValue<string>()).IsEqualTo("unknown");
        await Ok(await Call("poly_define", new JsonObject { ["poly"] = Billing }));
        var check = await Call("poly_check", []);
        await Assert.That(check["data"]!["verdict"]!.GetValue<string>()).IsEqualTo("proven").Because(check.ToJsonString());

        var run = await Ok(await Call("poly_simulate", new JsonObject {
            ["steps"] = JsonNode.Parse("""
                [{"op":"create","entity":"Customer","properties":{"Code":"ACME","Name":"Acme"},"as":"acme"},
                 {"op":"invoke","instanceId":"acme","action":"Draft","args":{"number":"INV-1"},"as":"invoice"},
                 {"op":"invoke","instanceId":"invoice","action":"Issue"},
                 {"op":"get","instanceId":"invoice"}]
                """),
        }));
        await Assert.That(run["data"]!["failedAt"]).IsNull().Because(run.ToJsonString());
        await Assert.That(run["data"]!["trace"]![3]!["data"]!["instance"]!["currentStage"]!.GetValue<string>()).IsEqualTo("Issued");

        var dir = HostingTestSupport.TempDir();
        var exported = await Ok(await Call("poly_export", new JsonObject { ["format"] = "project", ["out"] = dir }));
        await Assert.That(exported["state"]!["revision"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(exported["state"]!["instances"]!.GetValue<int>()).IsEqualTo(2);
        var directory = exported["data"]!["directory"]!.GetValue<string>();
        await Assert.That(directory).IsEqualTo(Path.Combine(dir, "Billing"));

        await EmittedProjectTests.SdkBuild(directory);
        var dll = Path.Combine(directory, "bin", "Debug", "net11.0", "Billing.dll");
        await using (var oracle = await PackOracle.BootAppAsync(new CompiledApp(Path.GetDirectoryName(dll)!, dll, "Billing", "sdk"))) {
            using var body = new StringContent("""{"Code":"ACME","Name":"Acme"}""", Encoding.UTF8, "application/json");
            using var created = await oracle.Client.PostAsync("/api/customers", body);
            await Assert.That((int)created.StatusCode).IsEqualTo(201);
            using var read = await oracle.Client.GetAsync("/api/customers/ACME");
            await Assert.That((int)read.StatusCode).IsEqualTo(200);
            await Assert.That(JsonNode.Parse(await read.Content.ReadAsStringAsync())!["name"]!.GetValue<string>()).IsEqualTo("Acme");
        }

        await Ok(await Call("poly_define", new JsonObject {
            ["edit"] = """[{"op":"replace","path":"Tag","dsl":"Badge: public entity {\n  Label: Text length(1, 20)\n}"}]""",
        }));
        await Assert.That(File.Exists(Path.Combine(directory, "Tag.cs"))).IsTrue();
        var again = await Ok(await Call("poly_export", new JsonObject { ["format"] = "project", ["out"] = dir }));
        await Assert.That(again["data"]!["removed"]!.AsArray().Select(name => name!.GetValue<string>())).IsEquivalentTo(["Tag.cs"]);
        await Assert.That(File.Exists(Path.Combine(directory, "Tag.cs"))).IsFalse();
        await Assert.That(File.Exists(Path.Combine(directory, "Badge.cs"))).IsTrue();
        await EmittedProjectTests.SdkBuild(directory);
    }

    private static async Task<JsonNode> Ok(JsonNode response) {
        await Assert.That(response["ok"]!.GetValue<bool>()).IsTrue().Because(response.ToJsonString());
        return response;
    }
}
