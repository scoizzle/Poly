using System.Text.Json.Nodes;

namespace Poly.IntegrationTests.Mcp;

/// <summary>
/// #1765 slice D: the stdio wire exposes cross-aggregate write and non-SQL guard refusal facts in
/// <c>poly_inspect</c> (overview and full element detail) while <c>poly_check</c> stays clean.
/// </summary>
public class InspectFactsTests {
    private const string Domain = """
        domain InspectFacts
        uses persistence

        Root: entity key(Id) {
          Id: Text unique
          Name: Text default("")
          children: many Child
          other: Other optional
          Same: policy { Name == "ok" }
          Check: action require Same { }
          Rename: action { assign Name to "renamed" }
          TouchOther: action { invoke other.Change }
        }

        Child: entity key(Id) {
          Id: Text
          root: Root
          flag: Boolean default(false)
          Draft: stage {
            Publish: action { transition to Published }
          }
          Published: stage { }
        }

        Other: entity key(Id) {
          Id: Text
          Name: Text default("")
          Change: action { assign Name to "changed" }
        }

        Watcher: entity {
          seen: Boolean default(false)
          child: Child optional
          when child Published { assign seen to true }
        }
        """;

    [Test]
    public async Task PolyInspect_ExposesGuardRefusalAndCrossAggregateWriteFacts_WithoutFailingCheck() {
        using var host = await PolyProcess.McpAsync(TimeSpan.FromSeconds(60));
        await host.InitializeAsync();

        var created = await host.ToolAsync("poly_workspace", new JsonObject { ["name"] = "InspectFacts" });
        var workspace = created["state"]!["workspace"]!.GetValue<string>();
        var defined = await host.ToolAsync("poly_define", new JsonObject { ["workspace"] = workspace, ["poly"] = Domain });
        await Assert.That(defined["ok"]?.GetValue<bool>()).IsTrue().Because(defined.ToJsonString());

        var overview = await host.ToolAsync("poly_inspect", new JsonObject { ["workspace"] = workspace });
        await Assert.That(overview["ok"]?.GetValue<bool>()).IsTrue().Because(overview.ToJsonString());
        var overviewData = overview["data"]!;
        var refusals = overviewData["sqlGuardRefusals"]!.AsArray();
        await Assert.That(refusals.Any(r =>
            r!["reasonKind"]!.GetValue<string>() == "StringCollation"
            && r["entityName"]!.GetValue<string>() == "Root"
            && !string.IsNullOrWhiteSpace(r["elementPath"]!.GetValue<string>())
            && !string.IsNullOrWhiteSpace(r["message"]!.GetValue<string>()))).IsTrue();
        var groups = overviewData["commitGroups"]!.AsArray();
        await Assert.That(groups.Any(g =>
            g!["commitGroup"]!.GetValue<string>() == "inline:InspectFacts.Root.Published"
            && g["crossesAggregateBoundary"]!.GetValue<bool>()
            && g["crossAggregateWrites"]!.AsArray().Any(w => w!["targetEntityName"]!.GetValue<string>() == "Watcher"))).IsTrue();
        var writes = overviewData["actionWrites"]!.AsArray();
        await Assert.That(writes.Any(w =>
            w!["actionName"]!.GetValue<string>() == "TouchOther"
            && w["crossesAggregateBoundary"]!.GetValue<bool>())).IsTrue();

        var action = await host.ToolAsync("poly_inspect", new JsonObject {
            ["workspace"] = workspace,
            ["select"] = "Root.TouchOther",
            ["detail"] = "full",
        });
        await Assert.That(action["ok"]?.GetValue<bool>()).IsTrue().Because(action.ToJsonString());
        var actionWrites = action["data"]!["actionWrites"]!.AsArray();
        await Assert.That(actionWrites.Count).IsEqualTo(1);
        await Assert.That(actionWrites[0]!["crossesAggregateBoundary"]!.GetValue<bool>()).IsTrue();
        await Assert.That(actionWrites[0]!["writes"]![0]!["entityName"]!.GetValue<string>()).IsEqualTo("Other");

        var policy = await host.ToolAsync("poly_inspect", new JsonObject {
            ["workspace"] = workspace,
            ["select"] = "Root.Same",
            ["detail"] = "full",
        });
        await Assert.That(policy["ok"]?.GetValue<bool>()).IsTrue().Because(policy.ToJsonString());
        await Assert.That(policy["data"]!["sqlGuardRefusals"]!.AsArray().Any(r =>
            r!["reasonKind"]!.GetValue<string>() == "StringCollation"
            && r["guardName"]!.GetValue<string>() == "Same"
            && r["elementPath"]!.GetValue<string>().Contains("Same"))).IsTrue();

        var childAction = await host.ToolAsync("poly_inspect", new JsonObject {
            ["workspace"] = workspace,
            ["select"] = "Child.Draft.Publish",
            ["detail"] = "full",
        });
        await Assert.That(childAction["ok"]?.GetValue<bool>()).IsTrue().Because(childAction.ToJsonString());
        await Assert.That(childAction["data"]!["commitGroups"]!.AsArray().Any(g =>
            g!["commitGroup"]!.GetValue<string>() == "inline:InspectFacts.Root.Published"
            && g["crossAggregateWrites"]!.AsArray().Any(w => w!["targetEntityName"]!.GetValue<string>() == "Watcher"))).IsTrue();

        var entity = await host.ToolAsync("poly_inspect", new JsonObject {
            ["workspace"] = workspace,
            ["select"] = "Root",
            ["detail"] = "full",
        });
        await Assert.That(entity["ok"]?.GetValue<bool>()).IsTrue().Because(entity.ToJsonString());
        await Assert.That(entity["data"]!["sqlGuardRefusals"]!.AsArray().Any(r =>
            r!["reasonKind"]!.GetValue<string>() == "StringCollation")).IsTrue();
        await Assert.That(entity["data"]!["actionWrites"]!.AsArray().Any(w =>
            w!["actionName"]!.GetValue<string>() == "TouchOther")).IsTrue();
        await Assert.That(entity["data"]!["commitGroups"]!.AsArray().Any(g =>
            g!["commitGroup"]!.GetValue<string>() == "inline:InspectFacts.Root.Published")).IsTrue();

        var check = await host.ToolAsync("poly_check", new JsonObject { ["workspace"] = workspace });
        await Assert.That(check["ok"]?.GetValue<bool>()).IsTrue().Because(check.ToJsonString());
        await Assert.That(check["data"]!["errorCount"]!.GetValue<int>()).IsEqualTo(0);
        await Assert.That(check["data"]!["warningCount"]!.GetValue<int>()).IsEqualTo(0);
        await Assert.That(check["data"]!["verdict"]!.GetValue<string>()).IsNotEqualTo("violated");
    }
}
