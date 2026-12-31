using System.Text.Json.Nodes;

using Poly.Tests.Hosting;

namespace Poly.Tests.Mcp;

/// <summary>
/// Multi-document directory workspaces: <c>poly_inspect</c> resolves every document by qualified or
/// unambiguous unqualified name (and reports ambiguity with qualified candidates), the overview
/// lists every domain, and <c>poly_check</c> covers every sibling document.
/// </summary>
internal sealed class WorkspaceInspectTests {
    private const string Authoring = """
        domain Authoring

        Project: entity {
          Title: Text
        }

        Account: entity {
          Name: Text
        }
        """;

    private const string Billing = """
        domain Billing

        Invoice: entity {
          Amount: Number range(0, 100)
        }

        Order: entity {
          Total: Number
          lines: many Line
          HasLines: policy { count lines > 0 }
        }

        Line: entity {
          Value: Number
        }

        Account: entity {
          Name: Text
          Label: Text
        }
        """;

    private static async Task<(PolySurfaceHarness Harness, string Workspace)> OpenAsync() {
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "authoring.poly"), Authoring);
        await File.WriteAllTextAsync(Path.Combine(dir, "billing.poly"), Billing);
        var harness = PolySurfaceHarness.New();
        var opened = harness.DefineImplicit(path: dir);
        if (!opened.Success)
            throw new InvalidOperationException(opened.Summary);
        return (harness, opened.Workspace!);
    }

    private static string Str(HarnessResult r, string key) => r.Data![key]!.GetValue<string>();

    private static List<string> Strings(JsonNode? array) =>
        (array as JsonArray ?? []).Select(n => n!.GetValue<string>()).ToList();

    [Test]
    public async Task Inspect_MultiDocumentWorkspace_ResolvesQualifiedAndUnambiguousSiblingElements() {
        var (harness, workspace) = await OpenAsync();

        var qualified = harness.Inspect(workspace, "Authoring.Project", "full");
        await Assert.That(qualified.Success).IsTrue().Because(qualified.Summary);
        await Assert.That(qualified.Data!["name"]!.GetValue<string>()).IsEqualTo("Project");

        var slash = harness.Inspect(workspace, "Billing/Invoice", "full");
        await Assert.That(slash.Success).IsTrue().Because(slash.Summary);
        await Assert.That(slash.Data!["name"]!.GetValue<string>()).IsEqualTo("Invoice");

        var unqualified = harness.Inspect(workspace, "Invoice", "full");
        await Assert.That(unqualified.Success).IsTrue().Because(unqualified.Summary);
        await Assert.That(unqualified.Data!["name"]!.GetValue<string>()).IsEqualTo("Invoice");

        var member = harness.Inspect(workspace, "Authoring.Project.Title", "full");
        await Assert.That(member.Success).IsTrue().Because(member.Summary);
        await Assert.That(Str(member, "kind")).IsEqualTo("property");
        await Assert.That(Str(member, "parentEntity")).IsEqualTo("Project");
        var memberPath = Str(member, "path");
        var again = harness.Inspect(workspace, memberPath, "full");
        await Assert.That(again.Success).IsTrue().Because($"{memberPath}: {again.Summary}");
        await Assert.That(Str(again, "kind")).IsEqualTo("property");
    }

    [Test]
    public async Task Inspect_MultiDocumentWorkspace_AmbiguousUnqualifiedName_ListsQualifiedCandidates() {
        var (harness, workspace) = await OpenAsync();

        var ambiguous = harness.Inspect(workspace, "Account");
        await Assert.That(ambiguous.Success).IsFalse();
        await Assert.That(ambiguous.Code).IsEqualTo("ELEMENT_NOT_FOUND");
        await Assert.That(Str(ambiguous, "reason")).IsEqualTo("ambiguous");
        var candidates = Strings(ambiguous.Data!["candidates"]);
        await Assert.That(candidates).Contains("Authoring.Account").And.Contains("Billing.Account");

        foreach (var candidate in candidates) {
            var each = harness.Inspect(workspace, candidate, "full");
            await Assert.That(each.Success).IsTrue().Because($"{candidate}: {each.Summary}");
            await Assert.That(each.Data!["name"]!.GetValue<string>()).IsEqualTo("Account");
        }
    }

    [Test]
    public async Task Inspect_MultiDocumentWorkspace_AmbiguousMember_ListsDomainQualifiedMembers() {
        var (harness, workspace) = await OpenAsync();

        var ambiguous = harness.Inspect(workspace, "Account.Name");

        await Assert.That(ambiguous.Success).IsFalse();
        await Assert.That(ambiguous.Code).IsEqualTo("ELEMENT_NOT_FOUND");
        await Assert.That(Str(ambiguous, "reason")).IsEqualTo("ambiguous");
        var candidates = Strings(ambiguous.Data!["candidates"]);
        await Assert.That(candidates).Contains("Authoring.Account.Name").And.Contains("Billing.Account.Name");
        foreach (var candidate in candidates) {
            var each = harness.Inspect(workspace, candidate, "full");
            await Assert.That(each.Success).IsTrue().Because($"{candidate}: {each.Summary}");
            await Assert.That(Str(each, "kind")).IsEqualTo("property");
        }
    }

    [Test]
    public async Task Inspect_DomainNameAlsoMatchesSiblingEntity_ReportsAmbiguityAndResolvesPath() {
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "billing.poly"), """
            domain Billing
            Invoice: entity { Amount: Number }
            """);
        await File.WriteAllTextAsync(Path.Combine(dir, "sales.poly"), """
            domain Sales
            Billing: entity { Amount: Number }
            """);
        var harness = PolySurfaceHarness.New();
        var opened = harness.DefineImplicit(path: dir);
        await Assert.That(opened.Success).IsTrue().Because(opened.Summary);
        var workspace = opened.Workspace!;

        var named = harness.Inspect(workspace, "Billing");
        await Assert.That(named.Success).IsFalse();
        await Assert.That(named.Code).IsEqualTo("ELEMENT_NOT_FOUND");
        await Assert.That(Str(named, "reason")).IsEqualTo("ambiguous");
        var matches = named.Data!["matches"]!.AsArray()
            .Select(m => (Kind: m!["kind"]!.GetValue<string>(), Path: m["path"]!.GetValue<string>()))
            .ToList();
        await Assert.That(matches.Select(m => m.Kind).ToList()).Contains("domain").And.Contains("entity");
        foreach (var match in matches) {
            var each = harness.Inspect(workspace, match.Path, "full");
            await Assert.That(each.Success).IsTrue().Because($"{match.Path}: {each.Summary}");
        }

        var path = harness.Inspect(workspace, "Billing.Amount", "full");
        await Assert.That(path.Success).IsTrue().Because(path.Summary);
        await Assert.That(Str(path, "kind")).IsEqualTo("property");
        await Assert.That(Str(path, "parentEntity")).IsEqualTo("Billing");
        await Assert.That(Str(path, "name")).IsEqualTo("Amount");
    }

    [Test]
    public async Task Inspect_MultiDocumentWorkspace_OverviewListsEveryDomainAndAggregatesEntities() {
        var (harness, workspace) = await OpenAsync();

        var overview = harness.Inspect(workspace);

        await Assert.That(overview.Success).IsTrue().Because(overview.Summary);
        var domains = overview.Data!["domains"]!.AsArray();
        await Assert.That(domains.Select(d => d!["name"]!.GetValue<string>()).ToList()).IsEquivalentTo(new[] { "Authoring", "Billing" });
        var byName = domains.ToDictionary(d => d!["name"]!.GetValue<string>(), d => Strings(d!["entityNames"]));
        await Assert.That(byName["Authoring"]).Contains("Project");
        await Assert.That(byName["Billing"]).Contains("Invoice");
        var entityNames = Strings(overview.Data["entityNames"]);
        await Assert.That(entityNames).Contains("Project").And.Contains("Invoice");
        await Assert.That(overview.Data["entityCount"]!.GetValue<int>()).IsEqualTo(6);
    }

    [Test]
    public async Task InspectAndCheck_MultiDocumentWorkspace_ShowAuthoredNamedAndPropertyReferenceTypes() {
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "authoring.poly"), """
            domain Authoring

            ProjectName: public Text length(1, 256)

            Project: public entity {
              Name: ProjectName
              Rename: action (nameText: Project.Name) {
                assign Name to nameText
              }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(dir, "billing.poly"), """
            domain Billing
            uses authoring

            Snapshot: entity {
              Copy: Project.Name
              Name: ProjectName
            }
            """);
        var harness = PolySurfaceHarness.New();
        var opened = harness.DefineImplicit(path: dir);
        await Assert.That(opened.Success).IsTrue().Because(opened.Summary);
        var workspace = opened.Workspace!;

        var namedProperty = harness.Inspect(workspace, "Authoring.Project.Name", "full");
        await Assert.That(namedProperty.Success).IsTrue().Because(namedProperty.Summary);
        await Assert.That(Str(namedProperty, "type")).IsEqualTo("ProjectName");

        var coupledProperty = harness.Inspect(workspace, "Billing.Snapshot.Copy", "full");
        await Assert.That(coupledProperty.Success).IsTrue().Because(coupledProperty.Summary);
        await Assert.That(Str(coupledProperty, "type")).IsEqualTo("Project.Name");

        var action = harness.Inspect(workspace, "Authoring.Project.Rename", "full");
        await Assert.That(action.Success).IsTrue().Because(action.Summary);
        await Assert.That(action.Summary).Contains("Project.Name");

        var check = harness.Check(workspace);
        await Assert.That(check.Success).IsTrue().Because(check.Summary);
    }

    [Test]
    public async Task Inspect_MultiDocumentWorkspace_UnknownMember_CandidatesAreSelectable() {
        var (harness, workspace) = await OpenAsync();

        var missing = harness.Inspect(workspace, "Authoring.Project.Titl");

        await Assert.That(missing.Success).IsFalse();
        await Assert.That(Str(missing, "reason")).IsEqualTo("unknown");
        var candidates = Strings(missing.Data!["candidates"]);
        await Assert.That(candidates).Contains("Authoring.Project.Title");
        var each = harness.Inspect(workspace, "Authoring.Project.Title", "full");
        await Assert.That(each.Success).IsTrue().Because(each.Summary);
    }

    [Test]
    public async Task Check_MultiDocumentWorkspace_CoversSiblingDocumentsAndRejectsAmbiguousSelect() {
        var (harness, workspace) = await OpenAsync();

        var whole = harness.Check(workspace);
        await Assert.That(whole.Success).IsTrue().Because(whole.Summary);
        await Assert.That(whole.Findings.Any(f => f.Code == "DMREL002" && f.Path.Contains("Order", StringComparison.Ordinal))).IsTrue()
            .Because("the sibling Billing document's warning must be reported: " + whole.Summary);

        var sibling = harness.Check(workspace, select: "Billing.Invoice");
        await Assert.That(sibling.Success).IsTrue().Because(sibling.Summary);
        await Assert.That(sibling.Findings.Any(f => f.Code == "DMREL002")).IsFalse();
        await Assert.That(sibling.Data!["warningCount"]!.GetValue<int>()).IsEqualTo(0);

        var ambiguous = harness.Check(workspace, select: "Account");
        await Assert.That(ambiguous.Success).IsFalse();
        await Assert.That(ambiguous.Code).IsEqualTo("ELEMENT_NOT_FOUND");
        await Assert.That(Str(ambiguous, "reason")).IsEqualTo("ambiguous");
    }

    [Test]
    public async Task Check_MultiDocumentWorkspace_SelectKeepsSingleModelShorthandAndWitness() {
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "workflow.poly"), """
            domain Workflow
            Order: entity {
              Draft: stage {
                Cancel: action { transition to Closed }
                Close: action { transition to Closed }
              }
              Closed: stage {
                Cancel: action { }
              }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(dir, "other.poly"), """
            domain Other
            Thing: entity { Name: Text }
            """);
        var harness = PolySurfaceHarness.New();
        var opened = harness.DefineImplicit(path: dir);
        await Assert.That(opened.Success).IsTrue().Because(opened.Summary);
        var workspace = opened.Workspace!;

        var multiStage = harness.Check(workspace, select: "Order.Cancel");
        await Assert.That(multiStage.Success).IsTrue().Because(multiStage.Summary);
        var stages = multiStage.Data!["witness"]!.AsArray()
            .Select(w => w!["stageName"]!.GetValue<string>())
            .ToList();
        await Assert.That(stages).IsEquivalentTo(new[] { "Closed", "Draft" });

        var shorthand = harness.Check(workspace, select: "Order.Close");
        await Assert.That(shorthand.Success).IsTrue().Because(shorthand.Summary);
        await Assert.That(shorthand.Data!["witness"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That(shorthand.Data!["witness"]![0]!["stageName"]!.GetValue<string>()).IsEqualTo("Draft");
    }

    [Test]
    public async Task Workspace_MultiDocumentPrimaryOnlyOperations_AreRefusedClearly() {
        var (harness, workspace) = await OpenAsync();

        var exported = harness.Export(workspace, "dsl");
        await Assert.That(exported.Success).IsFalse();
        await Assert.That(exported.Code).IsEqualTo("INVALID_ARGUMENT");

        var expression = harness.Check(workspace, expression: "1 == 1");
        await Assert.That(expression.Success).IsFalse();
        await Assert.That(expression.Code).IsEqualTo("INVALID_ARGUMENT");
    }

    [Test]
    public async Task Define_NameAndPathTogether_IsRefusedWithoutCreatingAWorkspace() {
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "authoring.poly"), Authoring);
        var harness = PolySurfaceHarness.New();

        var combined = harness.DefineImplicit(name: "Authoring", path: dir);

        await Assert.That(combined.Success).IsFalse();
        await Assert.That(combined.Code).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(harness.Store.DefaultSessionId).IsNull();
    }
}
