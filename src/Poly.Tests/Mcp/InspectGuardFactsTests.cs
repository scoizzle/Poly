using System.Text.Json.Nodes;

using Poly.Tests.DomainModeling.Analysis;

namespace Poly.Tests.Mcp;

/// <summary>
/// #1765 slice D: <c>poly_inspect</c> exposes the cross-aggregate write and non-SQL guard refusal
/// facts as read-only element facts. Brief keeps its description-only contract; full detail carries
/// the scoped facts.
/// </summary>
internal sealed class InspectGuardFactsTests {
    private const string PolicyRefusal = """
        domain PolicyGuardRefusals
        uses persistence

        Ledger: entity key(Id) {
          Id: Text unique
          label: Text
          Same: policy { label == "ok" }
          Check: action require Same { }
        }
        """;

    private const string Quiet = """
        domain QuietInspect

        Item: entity {
          Name: Text default("")
          Count: Number range(0, 10) default(0)
          Ok: policy { Count > 0 }
          Noop: action { }
        }
        """;

    [Test]
    public async Task Inspect_EntityPolicyAndActionPolicy_ExposeGuardRefusals() {
        var surface = McpTestTools.Surface;
        var workspace = surface.Open("PolicyRefusals");
        var defined = surface.Define(workspace, PolicyRefusal);
        await Assert.That(defined.Success).IsTrue().Because(defined.Summary);

        var policy = surface.Inspect(workspace, "Ledger.Same", "full");
        await Assert.That(policy.Success).IsTrue().Because(policy.Summary);
        var policyRefusals = policy.Data!["sqlGuardRefusals"]!.AsArray();
        await Assert.That(policyRefusals.Count).IsGreaterThan(0);
        await Assert.That(policyRefusals.Any(r =>
            r!["reasonKind"]!.GetValue<string>() == "StringCollation"
            && r["entityName"]!.GetValue<string>() == "Ledger"
            && r["guardName"]!.GetValue<string>() == "Same"
            && r["elementPath"]!.GetValue<string>().Contains("Same")
            && !string.IsNullOrWhiteSpace(r["message"]!.GetValue<string>()))).IsTrue();

        var action = surface.Inspect(workspace, "Ledger.Check", "full");
        await Assert.That(action.Success).IsTrue().Because(action.Summary);
        var actionRefusals = action.Data!["sqlGuardRefusals"]!.AsArray();
        await Assert.That(actionRefusals.Any(r =>
            r!["reasonKind"]!.GetValue<string>() == "StringCollation"
            && r["siteKind"]!.GetValue<string>() == "ActionPolicy"
            && r["actionName"]!.GetValue<string>() == "Check"
            && r["guardName"]!.GetValue<string>() == "Same")).IsTrue();
    }

    [Test]
    public async Task Inspect_OverviewExposesTypedRefusals_AndElementFactsAreOmittedWhenAbsent() {
        var surface = McpTestTools.Surface;
        var workspace = surface.Open("GuardOverview");
        var defined = surface.Define(workspace, GuardSqlPassTests.RefusalFixture);
        await Assert.That(defined.Success).IsTrue().Because(defined.Summary);

        var overview = surface.Inspect(workspace);
        await Assert.That(overview.Success).IsTrue().Because(overview.Summary);
        var refusals = overview.Data!["sqlGuardRefusals"]!.AsArray();
        await Assert.That(refusals.Any(r =>
            r!["reasonKind"]!.GetValue<string>() == "DateTimeParameterComparison"
            && r["elementPath"]!.GetValue<string>().Contains("DateCompare")
            && !string.IsNullOrWhiteSpace(r["message"]!.GetValue<string>()))).IsTrue();

        var quiet = surface.Open("QuietInspect");
        var quietDefined = surface.Define(quiet, Quiet);
        await Assert.That(quietDefined.Success).IsTrue().Because(quietDefined.Summary);

        var action = surface.Inspect(quiet, "Item.Noop", "full");
        await Assert.That(action.Success).IsTrue().Because(action.Summary);
        var actionJson = action.Data!.ToJsonString();
        await Assert.That(actionJson).DoesNotContain("\"actionWrites\"");
        await Assert.That(actionJson).DoesNotContain("\"commitGroups\"");
        await Assert.That(actionJson).DoesNotContain("\"sqlGuardRefusals\"");

        var policy = surface.Inspect(quiet, "Item.Ok", "full");
        await Assert.That(policy.Success).IsTrue().Because(policy.Summary);
        await Assert.That(policy.Data!.ToJsonString()).DoesNotContain("\"sqlGuardRefusals\"");
    }
}
