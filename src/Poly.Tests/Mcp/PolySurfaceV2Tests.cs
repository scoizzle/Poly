using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol.Server;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Mcp.Surface;
using Poly.Tests.Hosting;

namespace Poly.Tests.Mcp;

/// <summary>
/// Contract tests for the v2 surface: five outcome tools, one envelope, implicit
/// default workspace with optional handles, and the author → prove → export/simulate loop.
/// </summary>
public class PolySurfaceV2Tests {
    private const string Valid = """
        domain V2
        Product: entity {
          Total: Number range(0, 100)
          Note: Text optional
          Draft: stage { Submit: action { transition to Active } }
          Active: stage {}
        }
        """;

    private const string Invalid = """
        domain V2Bad
        Product: entity {
          Total: Number range(0, 100)
          Raise: action { assign Total to Total + 250 }
        }
        """;

    private static PolySurfaceTools Surface() =>
        new(McpTestTools.Store, NullLogger<PolySurfaceTools>.Instance);

    private static string Open(PolySurfaceTools surface, string name = "V2") {
        _ = surface;
        return McpTestTools.Store.Create(name).SessionId;
    }

    [Test]
    public async Task Define_WithoutWorkspace_CreatesImplicitDefaultAndReturnsHandle() {
        var harness = PolySurfaceHarness.New();

        var response = harness.DefineImplicit(poly: Valid);

        await Assert.That(response.Success).IsTrue().Because(response.Summary);
        await Assert.That(response.Workspace).IsNotNull();
        await Assert.That(response.Model).IsEqualTo("V2");
        await Assert.That(response.Revision).IsEqualTo(1);
        await Assert.That(response.Next.Any(n => n.StartsWith("poly_check(workspace:\"", StringComparison.Ordinal))).IsTrue();
        var again = harness.DefineImplicit(poly: Valid);
        await Assert.That(again.Workspace).IsEqualTo(response.Workspace);
        await Assert.That(again.Revision).IsEqualTo(2);
    }

    [Test]
    public async Task Define_WithName_OnlyAppliesOnFirstImplicitCall() {
        var harness = PolySurfaceHarness.New();

        var named = harness.DefineImplicit(name: "Orders", poly: Valid, apply: false);
        await Assert.That(named.Success).IsTrue().Because(named.Summary);
        await Assert.That(named.Model).IsEqualTo("Orders");
        await Assert.That(named.Revision).IsEqualTo(0);

        var secondName = harness.DefineImplicit(name: "Other", poly: Valid);
        await Assert.That(secondName.Success).IsFalse();
        await Assert.That(secondName.Code).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(secondName.Workspace).IsEqualTo(named.Workspace);
        await Assert.That(secondName.Revision).IsEqualTo(0);

        var explicitWithName = harness.Define(named.Workspace!, name: "Other", poly: Valid);
        await Assert.That(explicitWithName.Success).IsFalse();
        await Assert.That(explicitWithName.Code).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(explicitWithName.Workspace).IsEqualTo(named.Workspace);
    }

    [Test]
    public async Task Define_WithPath_CreatesMultiDomainDefaultAndRejectsPolyOrEdit() {
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "mcp.poly"), """
            domain Mcp
            Thing: entity { Name: Text }
            """);
        var harness = PolySurfaceHarness.New();

        var combined = harness.DefineImplicit(path: dir, poly: Valid);
        await Assert.That(combined.Success).IsFalse();
        await Assert.That(combined.Code).IsEqualTo("INVALID_ARGUMENT");

        var opened = harness.DefineImplicit(path: dir);
        await Assert.That(opened.Success).IsTrue().Because(opened.Summary);
        await Assert.That(opened.Workspace).IsNotNull();
        var data = JsonSerializer.SerializeToNode(opened.Data)!;
        await Assert.That(data["domains"]!.AsArray().Select(n => n!.GetValue<string>())).Contains("mcp");

        var afterPath = harness.DefineImplicit(path: dir);
        await Assert.That(afterPath.Success).IsFalse();
        await Assert.That(afterPath.Code).IsEqualTo("INVALID_ARGUMENT");
    }

    [Test]
    public async Task ReadOnlyFirstCall_ThenDefineWithPath_ReplacesEmptyPlaceholderDefault() {
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "mcp.poly"), """
            domain Mcp
            Thing: entity { Name: Text }
            """);
        var harness = PolySurfaceHarness.New();

        var inspected = harness.InspectImplicit();
        await Assert.That(inspected.Success).IsTrue().Because(inspected.Summary);
        var placeholder = inspected.Workspace!;
        await Assert.That(harness.Store.DefaultSessionId).IsEqualTo(placeholder);

        var opened = harness.DefineImplicit(path: dir);
        await Assert.That(opened.Success).IsTrue().Because(opened.Summary);
        await Assert.That(opened.Workspace).IsNotNull();
        await Assert.That(opened.Workspace).IsNotEqualTo(placeholder);
        await Assert.That(harness.Store.DefaultSessionId).IsEqualTo(opened.Workspace);
        await Assert.That(harness.Store.TryGet(placeholder, out _)).IsFalse()
            .Because("the replaced empty placeholder must not linger as an orphan session");
        var data = JsonSerializer.SerializeToNode(opened.Data)!;
        await Assert.That(data["domains"]!.AsArray().Select(n => n!.GetValue<string>())).Contains("mcp");

        var second = harness.DefineImplicit(path: dir);
        await Assert.That(second.Success).IsFalse();
        await Assert.That(second.Code).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(second.Workspace).IsEqualTo(opened.Workspace);
    }

    [Test]
    public async Task ReadOnlyFirstCall_ThenDefineWithName_ReplacesEmptyPlaceholderDefault() {
        var harness = PolySurfaceHarness.New();

        var checkedFirst = harness.CheckImplicit();
        await Assert.That(checkedFirst.Success).IsTrue().Because(checkedFirst.Summary);
        var placeholder = checkedFirst.Workspace!;

        var orders = Valid.Replace("domain V2", "domain Orders", StringComparison.Ordinal);
        var named = harness.DefineImplicit(name: "Orders", poly: orders);
        await Assert.That(named.Success).IsTrue().Because(named.Summary);
        await Assert.That(named.Workspace).IsNotNull();
        await Assert.That(named.Workspace).IsNotEqualTo(placeholder);
        await Assert.That(named.Model).IsEqualTo("Orders");
        await Assert.That(named.Revision).IsEqualTo(1);
        await Assert.That(harness.Store.DefaultSessionId).IsEqualTo(named.Workspace);
        await Assert.That(harness.Store.TryGet(placeholder, out _)).IsFalse()
            .Because("the replaced empty placeholder must not linger as an orphan session");

        var secondName = harness.DefineImplicit(name: "Other", poly: orders);
        await Assert.That(secondName.Success).IsFalse();
        await Assert.That(secondName.Code).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(secondName.Workspace).IsEqualTo(named.Workspace);
    }

    [Test]
    public async Task ConcurrentFirstDefineAndReadOnlyCall_ShareOneDefaultWithoutOrphans() {
        var harness = PolySurfaceHarness.New();
        using var start = new ManualResetEventSlim(false);

        var define = Task.Run(() => {
            start.Wait(TimeSpan.FromSeconds(10));
            return harness.DefineImplicit(name: "Race", poly: Valid);
        });
        var check = Task.Run(() => {
            start.Wait(TimeSpan.FromSeconds(10));
            return harness.CheckImplicit();
        });
        start.Set();
        var results = await Task.WhenAll(define, check);

        var defined = results[0];
        await Assert.That(defined.Success).IsTrue().Because(defined.Summary);
        await Assert.That(harness.Store.DefaultSessionId).IsEqualTo(defined.Workspace);
        await Assert.That(harness.Store.ListSessions()).Contains(defined.Workspace!);
        await Assert.That(harness.Store.ListSessions().Count).IsEqualTo(1)
            .Because("no losing candidate session or orphan default may remain");
    }

    [Test]
    public async Task ConcurrentFirstNamedDefines_OneWinsAndNoOrphanDefaultRemains() {
        var harness = PolySurfaceHarness.New();
        using var start = new ManualResetEventSlim(false);

        var first = Task.Run(() => {
            start.Wait(TimeSpan.FromSeconds(10));
            return harness.DefineImplicit(name: "First", poly: Valid);
        });
        var second = Task.Run(() => {
            start.Wait(TimeSpan.FromSeconds(10));
            return harness.DefineImplicit(name: "Second", poly: Valid);
        });
        start.Set();
        var results = await Task.WhenAll(first, second);

        var winners = results.Where(result => result.Success).ToList();
        await Assert.That(winners.Count).IsEqualTo(1)
            .Because(string.Join("; ", results.Select(result => $"{result.Code}:{result.Summary}")));
        var winner = winners[0];
        await Assert.That(harness.Store.DefaultSessionId).IsEqualTo(winner.Workspace);
        await Assert.That(harness.Store.ListSessions()).IsEquivalentTo(new[] { winner.Workspace! });
    }

    [Test]
    public async Task GuideText_DefaultIsShortAndTopicDelegates() {
        var quickstart = PolyGuide.Text(null);
        var section = PolyGuide.Text("3");

        await Assert.That(quickstart).IsNotNull();
        await Assert.That(quickstart!.Length).IsLessThan(2000);
        await Assert.That(quickstart).Contains("poly_define");
        await Assert.That(section).IsNotNull();
        await Assert.That(PolyGuide.Text("analyze-codes")).Contains("CNV0001");
        await Assert.That(PolyGuide.Text("simulate")).Contains("sourceInstanceId");
    }

    [Test]
    [Arguments("14")]
    [Arguments("Stability in this release")]
    public async Task GuideText_StabilitySection_IsFoundByNumberAndByTitle(string topic) {
        var guide = PolyGuide.Text(topic);

        await Assert.That(guide).IsNotNull();
        await Assert.That(guide!).Contains("Known wrong");
    }

    [Test]
    public async Task Define_ValidDocumentAppliesAndBumpsRevision() {
        var surface = Surface();
        var workspace = Open(surface);

        var response = surface.Define(workspace, poly: Valid);

        await Assert.That(response.Ok).IsTrue();
        await Assert.That(response.State!.Revision).IsEqualTo(1);
        await Assert.That(response.State.Entities).IsEqualTo(1);
        await Assert.That(response.Next.Any(n => n.StartsWith("poly_check", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Define_RejectedDocumentLeavesRevisionAndReportsFindings() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();
        var revision = surface.Inspect(workspace).State!.Revision;

        var response = surface.Define(workspace, poly: Invalid);

        await Assert.That(response.Ok).IsFalse();
        await Assert.That(response.State!.Revision).IsEqualTo(revision);
        await Assert.That(response.Findings.Any(f => f.Code == "DMEFF008")).IsTrue();
        await Assert.That(response.Next.Any(n => n.StartsWith("poly_define", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Define_DryRunDoesNotApply() {
        var surface = Surface();
        var workspace = Open(surface);

        var dry = surface.Define(workspace, poly: Valid, apply: false);
        var overview = surface.Inspect(workspace);

        await Assert.That(dry.Ok).IsTrue();
        await Assert.That(dry.Summary).StartsWith("Dry run");
        await Assert.That(dry.State!.Revision).IsEqualTo(0);
        await Assert.That(JsonSerializer.SerializeToNode(overview.Data)!["entityCount"]!.GetValue<int>())
            .IsEqualTo(0);
    }

    [Test]
    public async Task Check_ProvenForAValidModel() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();

        var response = surface.Check(workspace);

        await Assert.That(response.Ok).IsTrue();
        var data = JsonSerializer.SerializeToNode(response.Data)!;
        await Assert.That(data["verdict"]!.GetValue<string>()).IsEqualTo("proven");
        await Assert.That(data["errorCount"]!.GetValue<int>()).IsEqualTo(0);
    }

    [Test]
    public async Task PolyCheck_UnverifiedWrite_IsUnknown() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: """
            domain V2
            Box: entity {
              S: Text length(1, 3)
              T: Text length(1, 5)
              Go: action { assign S to T }
            }
            """).Ok).IsTrue();

        var whole = surface.Check(workspace);
        var selected = surface.Check(workspace, select: "Box");

        foreach (var response in new[] { whole, selected }) {
            await Assert.That(response.Ok).IsTrue();
            var data = JsonSerializer.SerializeToNode(response.Data)!;
            await Assert.That(data["verdict"]!.GetValue<string>()).IsEqualTo("unknown");
            await Assert.That(data["unverifiedFindings"]?.GetValue<int>()).IsEqualTo(1);
        }
    }

    [Test]
    public async Task PolyCheck_SelectOnCleanAction_IsProvenWhileTheWholeModelIsUnknown() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: """
            domain V2
            Box: entity {
              S: Text length(1, 3)
              T: Text length(1, 5)
              N: Number range(0, 10)
              Bad: action { assign S to T }
              Good: action { assign N to 5 }
            }
            """).Ok).IsTrue();

        var whole = JsonSerializer.SerializeToNode(surface.Check(workspace).Data)!;
        var clean = JsonSerializer.SerializeToNode(surface.Check(workspace, select: "Box.Good").Data)!;
        var bad = JsonSerializer.SerializeToNode(surface.Check(workspace, select: "Box.Bad").Data)!;

        await Assert.That(whole["verdict"]!.GetValue<string>()).IsEqualTo("unknown");
        await Assert.That(clean["verdict"]!.GetValue<string>()).IsEqualTo("proven");
        await Assert.That(bad["verdict"]!.GetValue<string>()).IsEqualTo("unknown");
    }

    /// <summary>
    /// #481: an action selected by its unqualified name keeps the findings it carries inside a
    /// stage ("Entity.Stage.Action"), so the select reports the same warning as the whole model.
    /// </summary>
    [Test]
    public async Task PolyCheck_SelectStageActionByUnqualifiedName_KeepsItsOwnFinding() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: """
            domain V2
            A: entity {
              N: Number range(0, 10) default(0)
              Open: stage {
                Inc: action { assign N to N + 1 }
              }
              Done: stage { }
            }
            """).Ok).IsTrue();

        var whole = surface.Check(workspace);
        var action = surface.Check(workspace, select: "A.Inc");
        var staged = surface.Check(workspace, select: "A.Open.Inc");

        await Assert.That(whole.Findings.Select(f => f.Code)).Contains("DMEFF008");
        await Assert.That(action.Findings.Select(f => f.Code)).Contains("DMEFF008");
        await Assert.That(action.Findings.Single(f => f.Code == "DMEFF008").Path).IsEqualTo("V2/A/Open/Inc");
        await Assert.That(staged.Findings.Select(f => f.Code)).Contains("DMEFF008");

        var data = JsonSerializer.SerializeToNode(action.Data)!;
        await Assert.That(data["warningCount"]!.GetValue<int>()).IsEqualTo(1);
    }

    [Test]
    public async Task PolyCheck_PatternWrite_IsUnknown() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: """
            domain V2
            Box: entity {
              A: Text pattern("^a+$")
              B: Text
              Go: action { assign A to B }
            }
            """).Ok).IsTrue();

        var data = JsonSerializer.SerializeToNode(surface.Check(workspace).Data)!;

        await Assert.That(data["verdict"]!.GetValue<string>()).IsEqualTo("unknown");
    }

    [Test]
    public async Task Check_ViolatedWhenTheModelHasErrors() {
        var (sessionId, state) = McpTestTools.Store.Create("Broken");
        var broken = new Domain("Broken", [
            new Entity(
                "Item",
                [new Property("Missing", new DomainTypeReference("NoSuchType"), [])],
                [], [], [])
        ]);
        var analysis = TestCatalogs.Analyze(broken);
        await Assert.That(analysis.HasErrors).IsTrue();
        McpTestTools.Store.Replace(sessionId, broken, analysis, state.Modeling.WithDomain(broken));

        var response = Surface().Check(sessionId);

        await Assert.That(response.Ok).IsTrue();
        var data = JsonSerializer.SerializeToNode(response.Data)!;
        await Assert.That(data["verdict"]!.GetValue<string>()).IsEqualTo("violated");
        await Assert.That(response.Findings.Any(f => f.Severity == "Error")).IsTrue();
    }

    [Test]
    public async Task CheckSchema_HasNoArgsParameterAndSelectStillProves() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();

        var response = surface.Check(workspace, select: "Product.Submit");
        var data = JsonSerializer.SerializeToNode(response.Data)!;
        await Assert.That(data["verdict"]!.GetValue<string>()).IsEqualTo("proven");
    }

    [Test]
    public async Task Inspect_OverviewEntityAndMember() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();

        var overview = surface.Inspect(workspace);
        var entity = surface.Inspect(workspace, "Product", detail: "full");
        var action = surface.Inspect(workspace, "Product.Submit", detail: "full");

        await Assert.That(JsonSerializer.SerializeToNode(overview.Data)!["entityNames"]!
            .AsArray().Select(n => n!.GetValue<string>())).Contains("Product");
        await Assert.That(entity.Ok).IsTrue();
        await Assert.That(action.Ok).IsTrue();
        await Assert.That(action.Summary).Contains("Submit");
    }

    [Test]
    public async Task Export_InlineJsonSchemaAndLargeFilePath() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();

        var schema = surface.Export("json-schema", workspace);
        var schemaData = JsonSerializer.SerializeToNode(schema.Data)!;
        await Assert.That(schema.Ok).IsTrue();
        await Assert.That(schemaData["content"]!.GetValue<string>()).Contains("\"$schema\"");

        var csharp = surface.Export("csharp", workspace);
        var csharpData = JsonSerializer.SerializeToNode(csharp.Data)!;
        await Assert.That(csharp.Ok).IsTrue();
        var hasContent = csharpData["content"] is JsonValue content && !string.IsNullOrWhiteSpace(content.GetValue<string>());
        var hasPath = csharpData["path"] is JsonValue filePath && !string.IsNullOrWhiteSpace(filePath.GetValue<string>());
        await Assert.That(hasContent ^ hasPath).IsTrue()
            .Because("an export is either inline content or a file path, never neither and never both");
        if (csharpData["path"] is JsonValue path)
            await Assert.That(File.Exists(path.GetValue<string>())).IsTrue();
    }

    [Test]
    public async Task Simulate_CreateInvokeAndGetWithAlias() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();

        var steps = """
            [
              {"op":"create","entity":"Product","properties":{"Total":42},"as":"p1"},
              {"op":"invoke","instanceId":"p1","action":"Submit"},
              {"op":"get","instanceId":"p1"}
            ]
            """;
        var response = surface.Simulate(JsonSerializer.SerializeToElement(steps), workspace);

        var data = JsonSerializer.SerializeToNode(response.Data)!;
        await Assert.That(response.Ok).IsTrue();
        await Assert.That(data["trace"]!.AsArray().Count).IsEqualTo(3);
        await Assert.That(data["failedAt"]).IsNull();
        await Assert.That(response.State!.Instances).IsEqualTo(1);
        await Assert.That(data["trace"]!.AsArray()[2]!["data"]!.ToJsonString()).Contains("Active");
    }

    [Test]
    public async Task Simulate_SnapshotKeepsUserPropertyNamedPaidSubscribers() {
        var surface = Surface();
        var workspace = Open(surface, "SubscriberSnapshot");
        await Assert.That(surface.Define(workspace, poly: """
            domain SubscriberSnapshot
            Newsletter: entity {
              paidSubscribers: Number default(0)
            }
            """).Ok).IsTrue();

        var steps = """
            [
              {"op":"create","entity":"Newsletter","properties":{"paidSubscribers":7},"as":"n1"},
              {"op":"get","instanceId":"n1"}
            ]
            """;
        var response = surface.Simulate(JsonSerializer.SerializeToElement(steps), workspace);

        var data = JsonSerializer.SerializeToNode(response.Data)!;
        await Assert.That(response.Ok).IsTrue();
        await Assert.That(data["failedAt"]).IsNull().Because(response.Summary);
        var snapshot = data["trace"]!.AsArray()[1]!["data"]!["instance"]!;
        var property = snapshot["properties"]!.AsArray()
            .Single(entry => entry!["name"]!.GetValue<string>() == "paidSubscribers");
        await Assert.That(property!["value"]!.GetValue<string>()).IsEqualTo("7");
    }

    [Test]
    public async Task Check_SelectMemberPath_IsNotProvenOnAViolatedModel() {
        var (sessionId, state) = McpTestTools.Store.Create("Broken");
        var broken = new Domain("Broken", [
            new Entity(
                "Item",
                [new Property("Missing", new DomainTypeReference("NoSuchType"), [])],
                [], [], [])
        ]);
        var analysis = TestCatalogs.Analyze(broken);
        await Assert.That(analysis.HasErrors).IsTrue();
        McpTestTools.Store.Replace(sessionId, broken, analysis, state.Modeling.WithDomain(broken));

        var surface = Surface();
        var selected = surface.Check(sessionId, select: "Item.Missing");
        var entity = surface.Check(sessionId, select: "Item");
        var missing = surface.Check(sessionId, select: "Item.Nope");

        var selectedData = JsonSerializer.SerializeToNode(selected.Data)!;
        var entityData = JsonSerializer.SerializeToNode(entity.Data)!;
        var missingData = JsonSerializer.SerializeToNode(missing.Data)!;
        await Assert.That(selectedData["verdict"]!.GetValue<string>()).IsEqualTo("violated");
        await Assert.That(entityData["verdict"]!.GetValue<string>()).IsEqualTo("violated")
            .Because("selecting an entity must include its members' findings");
        // #534 moved this assertion: a select that names no element is an error, so the old
        // pinned "unknown" verdict can no longer stand — the answer is ELEMENT_NOT_FOUND.
        await Assert.That(missing.Ok).IsFalse();
        await Assert.That(missing.ErrorCode).IsEqualTo("ELEMENT_NOT_FOUND");
        await Assert.That(missingData["reason"]!.GetValue<string>()).IsEqualTo("unknown");
    }

    [Test]
    public async Task Simulate_RejectedInputDoesNotResetInstances() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();
        var created = surface.Simulate(
            JsonSerializer.SerializeToElement("""[{"op":"create","entity":"Product","properties":{"Total":1}}]"""), workspace);
        await Assert.That(created.State!.Instances).IsEqualTo(1);
        var revision = created.State.Revision;

        var rejected = surface.Simulate(JsonSerializer.SerializeToElement("not json"), workspace, reset: true);

        await Assert.That(rejected.Ok).IsFalse();
        await Assert.That(rejected.State!.Instances).IsEqualTo(1);
        await Assert.That(rejected.State.Revision).IsEqualTo(revision);
    }

    [Test]
    public async Task Simulate_NonObjectStepKeepsTheEnvelope() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();

        var response = surface.Simulate(JsonSerializer.SerializeToElement("""["create"]"""), workspace);

        await Assert.That(response.Ok).IsTrue();
        var data = JsonSerializer.SerializeToNode(response.Data)!;
        await Assert.That(data["failedAt"]!.GetValue<int>()).IsEqualTo(0);
    }

    [Test]
    public async Task Export_EveryFormatReturnsNonEmptyContent() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();

        foreach (var format in new[] { "dsl", "json-schema", "csharp", "markdown", "html", "json-ld", "shacl" }) {
            var response = surface.Export(format, workspace);
            var data = JsonSerializer.SerializeToNode(response.Data)!;
            await Assert.That(response.Ok).IsTrue();
            var content = data["content"]?.GetValue<string>();
            var path = data["path"]?.GetValue<string>();
            var hasContent = !string.IsNullOrWhiteSpace(content);
            var hasPath = !string.IsNullOrWhiteSpace(path);
            await Assert.That(hasContent ^ hasPath).IsTrue()
                .Because($"{format}: an export is either inline content or a file path, never neither and never both");
            if (hasPath)
                await Assert.That(File.Exists(path!)).IsTrue();
        }
    }

    [Test]
    public async Task Simulate_LinkEvaluateUnlinkAndList() {
        var surface = Surface();
        var workspace = Open(surface);
        var defined = surface.Define(workspace, poly: """
            domain Sim
            Line: entity { Sku: Text }
            Order: entity {
              Total: Number
              CanShip: policy { Total > 0 }
              lines: many Line
            }
            """);
        await Assert.That(defined.Ok).IsTrue();

        var response = surface.Simulate(JsonSerializer.SerializeToElement("""
            [
              {"op":"create","entity":"Order","properties":{"Total":10},"as":"o"},
              {"op":"create","entity":"Line","properties":{"Sku":"A"},"as":"l"},
              {"op":"link","sourceInstanceId":"o","relationship":"lines","targetInstanceId":"l"},
              {"op":"evaluate","entity":"Order","policy":"CanShip","instanceId":"o"},
              {"op":"get","instanceId":"o"},
              {"op":"list","entity":"Line"},
              {"op":"unlink","sourceInstanceId":"o","relationship":"lines","targetInstanceId":"l"},
              {"op":"list","entity":"Line"}
            ]
            """), workspace);

        var data = JsonSerializer.SerializeToNode(response.Data)!;
        await Assert.That(response.Ok).IsTrue();
        await Assert.That(data["failedAt"]).IsNull();
        await Assert.That(data["trace"]!.AsArray().Count).IsEqualTo(8);
        await Assert.That(data["trace"]![3]!["data"]!["result"]!.GetValue<bool>()).IsTrue()
            .Because("the CanShip policy evaluates on the linked Order instance");
        await Assert.That(data["trace"]![4]!["data"]!["instance"]!["navigationLinks"]!.AsArray().Count)
            .IsGreaterThan(0);
        await Assert.That(data["trace"]![5]!["data"]!["count"]!.GetValue<int>()).IsEqualTo(1);
    }

    [Test]
    public async Task Simulate_WorkspaceGetAndList_CyclicNavigationsReturnSafeSnapshots() {
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "mcp.poly"), """
            domain Mcp
            Tenant: entity {
              Id: Text
              quotaMeters: many QuotaMeter
              AddMeter: action (limit: Number) {
                create in quotaMeters { Id: "q1" limit: limit }
              }
            }
            QuotaMeter: entity {
              Id: Text
              limit: Number range(0, )
              tenant: Tenant via quotaMeters
            }
            """);
        var harness = PolySurfaceHarness.New();
        var opened = harness.DefineImplicit(path: dir);
        await Assert.That(opened.Success).IsTrue().Because(opened.Summary);
        var workspace = opened.Workspace!;

        var created = harness.Simulate(workspace, """
            [
              {"op":"create","domain":"mcp","entity":"Tenant","properties":{"Id":"mt1"},"as":"t"},
              {"op":"invoke","domain":"mcp","instanceId":"t","action":"AddMeter","args":{"limit":10}},
              {"op":"list","domain":"mcp","entity":"Tenant"},
              {"op":"list","domain":"mcp","entity":"QuotaMeter"}
            ]
            """);

        await Assert.That(created.Success).IsTrue().Because(created.Summary);
        await Assert.That(created.Steps.Count).IsEqualTo(4);
        await Assert.That(created.Steps.All(step => step.Ok)).IsTrue()
            .Because(string.Join("; ", created.Steps.Select(step => step.Summary)));
        var tenantId = created.Step(0).Data?["instanceId"]?.GetValue<string>();
        await Assert.That(tenantId).IsNotNull();
        var tenant = created.Step(2).Data!["instances"]!.AsArray().Single()!;
        await Assert.That(tenant["Properties"]!["Id"]!.GetValue<string>()).IsEqualTo("mt1");
        var meterId = tenant["RelatedInstanceIds"]!["quotaMeters"]!.AsArray().Single()!.GetValue<string>();
        var listedMeter = created.Step(3).Data!["instances"]!.AsArray().Single()!;
        await Assert.That(listedMeter["Id"]!.GetValue<string>()).IsEqualTo(meterId);
        await Assert.That(listedMeter["Properties"]!["limit"]!.GetValue<long>()).IsEqualTo(10L);
        await Assert.That(listedMeter["Properties"]!["tenant"]).IsNull();
        await Assert.That(listedMeter["RelatedInstanceIds"]!["tenant"]!.AsArray().Select(id => id!.GetValue<string>()).ToList())
            .Contains(tenantId!);

        var fetched = harness.Simulate(workspace, $$"""
            [
              {"op":"get","domain":"mcp","instanceId":"{{meterId}}"},
              {"op":"get","domain":"mcp","instanceId":"{{tenantId}}"}
            ]
            """);

        await Assert.That(fetched.Success).IsTrue().Because(fetched.Summary);
        await Assert.That(fetched.Steps.Count).IsEqualTo(2);
        var meter = fetched.Step(0).Data!;
        await Assert.That(meter["Properties"]!["limit"]!.GetValue<long>()).IsEqualTo(10L);
        await Assert.That(meter["RelatedInstanceIds"]!["tenant"]!.AsArray().Select(id => id!.GetValue<string>()).ToList())
            .Contains(tenantId!);
        var tenantAgain = fetched.Step(1).Data!;
        await Assert.That(tenantAgain["Properties"]!["Id"]!.GetValue<string>()).IsEqualTo("mt1");
        await Assert.That(tenantAgain["RelatedInstanceIds"]!["quotaMeters"]!.AsArray().Select(id => id!.GetValue<string>()).ToList())
            .Contains(meterId);
    }

    [Test]
    public async Task Simulate_GuardBlockedStepAndReset() {
        var surface = Surface();
        var workspace = Open(surface);
        var defined = surface.Define(workspace, poly: """
            domain Guard
            Task: entity {
              Locked: Boolean
              Attempts: Number
              CanRun: policy { Locked == false }
              Run: action require CanRun { assign Attempts to Attempts + 1 }
            }
            """);
        await Assert.That(defined.Ok).IsTrue();

        var stopped = surface.Simulate(JsonSerializer.SerializeToElement("""
            [
              {"op":"create","entity":"Task","properties":{"Locked":true,"Attempts":0},"as":"t"},
              {"op":"invoke","instanceId":"t","action":"Run"},
              {"op":"get","instanceId":"t"}
            ]
            """), workspace);
        var stoppedData = JsonSerializer.SerializeToNode(stopped.Data)!;
        await Assert.That(stopped.Ok).IsTrue();
        await Assert.That(stoppedData["trace"]!.AsArray().Count).IsEqualTo(2)
            .Because("the guard-blocked invoke is a failed step and stopOnError defaults true");
        await Assert.That(stoppedData["failedAt"]!.GetValue<int>()).IsEqualTo(1);

        var reset = surface.Simulate(JsonSerializer.SerializeToElement("""[{"op":"list","entity":"Task"}]"""), workspace, reset: true);
        var resetData = JsonSerializer.SerializeToNode(reset.Data)!;
        await Assert.That(resetData["trace"]![0]!["data"]!["count"]!.GetValue<int>()).IsEqualTo(0)
            .Because("reset clears instances before the steps run");

        var continued = surface.Simulate(JsonSerializer.SerializeToElement("""
            [
              {"op":"create","entity":"Task","properties":{"Locked":false,"Attempts":0},"as":"t"},
              {"op":"invoke","instanceId":"t","action":"Run"},
              {"op":"get","instanceId":"t"}
            ]
            """), workspace, stopOnError: false);
        var continuedData = JsonSerializer.SerializeToNode(continued.Data)!;
        await Assert.That(continuedData["trace"]!.AsArray().Count).IsEqualTo(3);
        await Assert.That(continuedData["failedAt"]).IsNull();
    }

    [Test]
    public async Task Check_ExpressionReturnsAVerdict() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();

        var truthy = surface.Check(workspace, expression: "Total > 100", bindings: """{"Total":150}""");
        var falsy = surface.Check(workspace, expression: "Total > 100", bindings: """{"Total":50}""");

        await Assert.That(JsonSerializer.SerializeToNode(truthy.Data)!["verdict"]!.GetValue<string>())
            .IsEqualTo("proven");
        await Assert.That(JsonSerializer.SerializeToNode(falsy.Data)!["verdict"]!.GetValue<string>())
            .IsEqualTo("violated");
    }

    [Test]
    public async Task Check_ExpressionCallsAFunctionDeclaredInTheModel() {
        // #496: the probe's model was a synthetic domain with no functions, so any call to a
        // declared function was DMFUN001, and a pure expression needed a dummy binding.
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: """
            domain Probe
            F: entity { N: Number default(0) }
            Within: function (x: Number, lo: Number, hi: Number) -> Boolean = x >= lo and x <= hi
            """).Ok).IsTrue();

        var proven = surface.Check(workspace, expression: "Within(5, 1, 10)");
        var violated = surface.Check(workspace, expression: "Within(50, 1, 10)");

        var provenData = JsonSerializer.SerializeToNode(proven.Data)!;
        await Assert.That(provenData["verdict"]!.GetValue<string>()).IsEqualTo("proven").Because(proven.Summary);
        await Assert.That(provenData["result"]!.GetValue<bool>()).IsTrue();
        var violatedData = JsonSerializer.SerializeToNode(violated.Data)!;
        await Assert.That(violatedData["verdict"]!.GetValue<string>()).IsEqualTo("violated").Because(violated.Summary);
        await Assert.That(violatedData["result"]!.GetValue<bool>()).IsFalse();
    }

    [Test]
    public async Task Check_ExpressionReadsABareEnumMember() {
        // #497: `Level is Senior` read `Senior` as a missing property, because the probe's
        // synthetic domain carried none of the model's enums.
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: """
            domain Probe
            Grade: enum { Junior, Senior }
            Emp: entity { Level: Grade default(Junior) }
            """).Ok).IsTrue();

        var proven = surface.Check(workspace, expression: "Level is Senior", bindings: """{"Level":"Senior"}""");
        var violated = surface.Check(workspace, expression: "Level is Senior", bindings: """{"Level":"Junior"}""");

        var provenData = JsonSerializer.SerializeToNode(proven.Data)!;
        await Assert.That(provenData["verdict"]!.GetValue<string>()).IsEqualTo("proven").Because(proven.Summary);
        var violatedData = JsonSerializer.SerializeToNode(violated.Data)!;
        await Assert.That(violatedData["verdict"]!.GetValue<string>()).IsEqualTo("violated").Because(violated.Summary);
    }

    [Test]
    public async Task Check_ExpressionUnknownProperty_NamesTheBindingsArgument() {
        // #497: the message pointed at a `propertiesJson` parameter the tool does not have.
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();

        var check = surface.Check(workspace, expression: "NonExistent == 1", bindings: """{"Total":5}""");

        await Assert.That(JsonSerializer.SerializeToNode(check.Data)!["verdict"]!.GetValue<string>())
            .IsEqualTo("unknown");
        await Assert.That(check.Summary).Contains("bindings").Because(check.Summary);
        await Assert.That(check.Summary).DoesNotContain("propertiesJson");
        await Assert.That(check.Findings.Any(f => f.Message.Contains("bindings", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Check_ExpressionUnknownFunction_FailsClosed() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();

        var check = surface.Check(workspace, expression: "Nope(1)");

        await Assert.That(JsonSerializer.SerializeToNode(check.Data)!["verdict"]!.GetValue<string>())
            .IsEqualTo("unknown");
        await Assert.That(check.Summary).Contains("unknown function").Because(check.Summary);
    }

    [Test]
    public async Task Define_DryRunInvalid_LeavesRevision() {
        var surface = Surface();
        var workspace = Open(surface);
        await Assert.That(surface.Define(workspace, poly: Valid).Ok).IsTrue();
        var revision = surface.Inspect(workspace).State!.Revision;

        var dry = surface.Define(workspace, poly: Invalid, apply: false);

        await Assert.That(dry.Ok).IsFalse();
        await Assert.That(dry.State!.Revision).IsEqualTo(revision);
    }

    /// <summary>
    /// The invariant the deleted allow-list used to hold: every tool method's parameters are
    /// exactly the properties of the inputSchema the server publishes, and every property maps
    /// to a JSON type. The schema is the source now, so the two cannot drift.
    /// </summary>
    [Test]
    public async Task ToolSignatures_HaveAJsonKindMappingForEveryParameter() {
        var tools = typeof(PolySurfaceTools).GetMethods()
            .Select(method => (Method: method, Attribute: method.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(pair => pair.Attribute?.Name is not null)
            .ToList();
        await Assert.That(tools.Count).IsEqualTo(5);

        foreach (var (method, attribute) in tools) {
            var tool = PolySurfaceTools.McpTools().Single(candidate => candidate.ProtocolTool.Name == attribute!.Name);
            var spec = ArgumentSpecCatalog.Map(attribute!.Name!, tool.ProtocolTool.InputSchema);
            var parameters = method.GetParameters()
                .Select(parameter => parameter.Name!)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
            var derived = spec.Select(argument => argument.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
            await Assert.That(string.Join(",", derived)).IsEqualTo(string.Join(",", parameters))
                .Because($"{attribute.Name} and its published inputSchema must not drift");

            foreach (var argument in spec) {
                await Assert.That(argument.JsonTypes.Count).IsGreaterThan(0)
                    .Because($"{attribute.Name}.{argument.Name} must map to at least one JSON type");
            }

            if (spec.SingleOrDefault(argument => argument.Name == "workspace") is { } workspace) {
                var parameter = method.GetParameters().Single(parameter => parameter.Name == "workspace");
                await Assert.That(workspace.Required).IsEqualTo(!parameter.HasDefaultValue)
                    .Because($"{attribute.Name}.workspace required-ness follows its signature");
            }
        }
    }

    /// <summary>
    /// #488: `steps` publishes the array an agent writes beside the JSON text the binder takes,
    /// and that union is what makes the pre-binder validator accept one. The transform must not
    /// drop the description or the required-ness the signature carries.
    /// </summary>
    [Test]
    public async Task Simulate_StepsArgument_PublishesTheArrayAndTheTextForm() {
        var tool = PolySurfaceTools.McpTools().Single(candidate => candidate.ProtocolTool.Name == "poly_simulate");
        var steps = ArgumentSpecCatalog.Map("poly_simulate", tool.ProtocolTool.InputSchema)
            .Single(argument => argument.Name == "steps");

        await Assert.That(steps.Required).IsTrue();
        await Assert.That(string.Join(",", steps.JsonTypes.OrderBy(type => type, StringComparer.Ordinal)))
            .IsEqualTo("array,string");

        var published = tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("steps");
        await Assert.That(published.GetProperty("description").GetString()).Contains("both run the same scenario");
    }

    [Test]
    public async Task UnknownWorkspace_ReturnsWorkspaceNotFoundWithNextSketch() {
        var response = Surface().Define("missing", poly: Valid);

        await Assert.That(response.Ok).IsFalse();
        await Assert.That(response.ErrorCode).IsEqualTo("WORKSPACE_NOT_FOUND");
        await Assert.That(response.Next.Any(n => n.StartsWith("poly_define(poly:", StringComparison.Ordinal))).IsTrue();
    }
}