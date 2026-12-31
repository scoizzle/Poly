using System.Text.Json.Nodes;

using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Mcp;

/// <summary>
/// A directory workspace over stdio: <c>poly_inspect</c> reaches sibling documents by qualified or
/// unambiguous unqualified path, reports an ambiguity with selectable qualified candidates, and
/// <c>poly_check</c> covers every document while refusing an ambiguous select.
/// </summary>
public class WorkspaceInspectWireTests {
    private const string Authoring = """
        domain Authoring

        Project: public entity {
          Title: Text
        }

        Account: public entity {
          Name: Text
        }
        """;

    private const string Billing = """
        domain Billing

        Invoice: public entity {
          Amount: Number range(0, 100)
        }

        Account: public entity {
          Label: Text
        }
        """;

    [Test]
    public async Task MultiDocumentWorkspace_InspectSiblingAndAmbiguity_CheckSibling() {
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "authoring.poly"), Authoring);
        await File.WriteAllTextAsync(Path.Combine(dir, "billing.poly"), Billing);
        using var host = await PolyProcess.McpAsync(TimeSpan.FromSeconds(30));
        await host.InitializeAsync();

        var opened = await host.ToolAsync("poly_define", new JsonObject { ["path"] = dir });
        await Assert.That(opened["ok"]?.GetValue<bool>()).IsTrue().Because(opened.ToJsonString());
        var workspace = opened["state"]!["workspace"]!.GetValue<string>();
        Task<JsonNode> Call(string tool, JsonObject arguments) {
            arguments["workspace"] = workspace;
            return host.ToolAsync(tool, arguments);
        }

        var sibling = await Call("poly_inspect", new JsonObject { ["select"] = "Authoring.Project.Title", ["detail"] = "full" });
        await Assert.That(sibling["ok"]?.GetValue<bool>()).IsTrue().Because(sibling.ToJsonString());
        await Assert.That(sibling["data"]!["kind"]!.GetValue<string>()).IsEqualTo("property");
        await Assert.That(sibling["data"]!["name"]!.GetValue<string>()).IsEqualTo("Title");

        var siblingEntity = await Call("poly_inspect", new JsonObject { ["select"] = "Authoring.Project", ["detail"] = "full" });
        await Assert.That(siblingEntity["ok"]?.GetValue<bool>()).IsTrue().Because(siblingEntity.ToJsonString());
        await Assert.That(siblingEntity["data"]!["name"]!.GetValue<string>()).IsEqualTo("Project");

        var unqualified = await Call("poly_inspect", new JsonObject { ["select"] = "Invoice", ["detail"] = "full" });
        await Assert.That(unqualified["ok"]?.GetValue<bool>()).IsTrue().Because(unqualified.ToJsonString());
        await Assert.That(unqualified["data"]!["name"]!.GetValue<string>()).IsEqualTo("Invoice");

        var ambiguous = await Call("poly_inspect", new JsonObject { ["select"] = "Account" });
        await Assert.That(ambiguous["ok"]?.GetValue<bool>()).IsFalse().Because(ambiguous.ToJsonString());
        await Assert.That(ambiguous["errorCode"]!.GetValue<string>()).IsEqualTo("ELEMENT_NOT_FOUND");
        await Assert.That(ambiguous["data"]!["reason"]!.GetValue<string>()).IsEqualTo("ambiguous");
        var candidates = ambiguous["data"]!["candidates"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
        await Assert.That(candidates).Contains("Authoring.Account").And.Contains("Billing.Account");
        var matches = ambiguous["data"]!["matches"]!.AsArray();
        await Assert.That(matches.Any(m => m!["path"]!.GetValue<string>() == "Authoring.Account")).IsTrue();
        await Assert.That(matches.Any(m => m!["path"]!.GetValue<string>() == "Billing.Account")).IsTrue();

        foreach (var candidate in candidates) {
            var each = await Call("poly_inspect", new JsonObject { ["select"] = candidate, ["detail"] = "full" });
            await Assert.That(each["ok"]?.GetValue<bool>()).IsTrue().Because($"{candidate}: {each.ToJsonString()}");
            await Assert.That(each["data"]!["name"]!.GetValue<string>()).IsEqualTo("Account");
        }

        var overview = await Call("poly_inspect", new JsonObject());
        var domains = overview["data"]!["domains"]!.AsArray().Select(d => d!["name"]!.GetValue<string>()).ToList();
        await Assert.That(domains).Contains("Authoring").And.Contains("Billing");

        var checkSibling = await Call("poly_check", new JsonObject { ["select"] = "Billing.Invoice" });
        await Assert.That(checkSibling["ok"]?.GetValue<bool>()).IsTrue().Because(checkSibling.ToJsonString());

        var checkAmbiguous = await Call("poly_check", new JsonObject { ["select"] = "Account" });
        await Assert.That(checkAmbiguous["ok"]?.GetValue<bool>()).IsFalse().Because(checkAmbiguous.ToJsonString());
        await Assert.That(checkAmbiguous["errorCode"]!.GetValue<string>()).IsEqualTo("ELEMENT_NOT_FOUND");
        await Assert.That(checkAmbiguous["data"]!["reason"]!.GetValue<string>()).IsEqualTo("ambiguous");
    }
}
