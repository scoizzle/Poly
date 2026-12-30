using System.Text.Json;
using System.Text.Json.Nodes;

using Poly.Mcp.Tools;
using Poly.Tests.DomainModeling.Analysis;

namespace Poly.Tests.Mcp;

/// <summary>
/// #367 C-5: get_domain_analysis surfaces the facts the analysis already proves — per-action stage
/// invariants (narrowed ranges, merged constraints, postconditions) and guard-closed properties.
/// Read-only exposure: nothing here may move a verdict, diagnostic or the contract fingerprint.
/// </summary>
public class DomainFactsTests {
    private const string Source = """
        domain Demo

        Item: entity {
          Qty: Number range(0, 100) default(0)
          Floor: Number range(0, 100) default(0)
          Big: policy { Qty >= 10 }
          Ordered: policy { Floor < Qty }
          Run: action
            require Big
            require Ordered
          {
            assign Qty to 50
          }
        }
        """;

    private const string CrossAggregateSource = """
        domain Demo

        Root: entity key(Id) {
          Id: Text
          Name: Text default("")
          children: many Child
          other: Other optional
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

    private static AnalysisData Analyze(string name) {
        var (sessionId, _) = McpTestTools.Store.Create(name);
        var dsl = McpTestTools.Surface.Define(sessionId, Source);
        if (!dsl.Success)
            throw new InvalidOperationException(string.Join("; ", dsl.Findings.Select(f => f.Message).Concat([dsl.Summary])));
        var response = McpTestTools.Query.GetDomainAnalysis(sessionId);
        return (AnalysisData)response.Data!;
    }

    [Test]
    public async Task GetDomainAnalysis_Serialized_CarriesActionInvariantAndGuardClosedFacts() {
        var json = JsonSerializer.Serialize(Analyze("Facts"));

        await Assert.That(json).Contains("\"actionInvariants\":[");
        await Assert.That(json).Contains("\"guardClosedProperties\":[");
    }

    [Test]
    public async Task ActionInvariants_NameNarrowedRangeMergedConstraintsAndRelation() {
        var data = Analyze("Shape");

        await Assert.That(data.ActionInvariants).IsNotNull();
        var run = data.ActionInvariants!.Single(a => a.EntityName == "Item" && a.ActionName == "Run");
        await Assert.That(run.StageName).IsNull();
        await Assert.That(run.Preconditions).IsEquivalentTo(new[] { "Big", "Ordered" });

        var qty = run.Properties.Single(p => p.Name == "Qty");
        await Assert.That(qty.Min).IsEqualTo(10m);
        await Assert.That(qty.Max).IsEqualTo(100m);
        await Assert.That(run.Properties.Single(p => p.Name == "Floor").Constraints.Any(c => c.Contains("Qty"))).IsTrue();

        var post = run.Postconditions.Single(p => p.TargetProperty == "Qty");
        await Assert.That(post.DeclaringAction).IsEqualTo("Run");
        await Assert.That(post.Min).IsEqualTo(50m);
        await Assert.That(post.Max).IsEqualTo(50m);
    }

    [Test]
    public async Task GuardClosedProperties_ListsProvenClosedPropertiesPerEntity() {
        var data = Analyze("Closed");

        await Assert.That(data.GuardClosedProperties).IsNotNull();
        var item = data.GuardClosedProperties!.Single(g => g.EntityName == "Item");
        await Assert.That(item.PropertyNames).Contains("Qty");
        await Assert.That(item.PropertyNames.SequenceEqual(item.PropertyNames.Order(StringComparer.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Facts_AreDeterministic_AndDoNotMoveDiagnostics() {
        var first = Analyze("DetA");
        var second = Analyze("DetB");

        await Assert.That(JsonSerializer.Serialize(second)).IsEqualTo(JsonSerializer.Serialize(first));
        await Assert.That(JsonSerializer.Serialize(first.DiagnosticFacts)).IsEqualTo(JsonSerializer.Serialize(second.DiagnosticFacts));
    }

    [Test]
    public async Task ReadingFacts_LeavesAnalysisRevisionAndDiagnosticsByteIdentical() {
        var (sessionId, _) = McpTestTools.Store.Create("ReadOnly");
        await Assert.That(McpTestTools.Surface.Define(sessionId, Source).Success).IsTrue();
        McpTestTools.Store.TryGet(sessionId, out var before);
        var diagnosticsBefore = JsonSerializer.Serialize(before.LatestAnalysis!.Diagnostics.Select(d => new { d.Severity, d.Code, d.Message }));
        var analysisBefore = before.LatestAnalysis;

        _ = McpTestTools.Query.GetDomainAnalysis(sessionId);
        _ = McpTestTools.Query.GetDomainAnalysis(sessionId);

        McpTestTools.Store.TryGet(sessionId, out var after);
        await Assert.That(after.Revision).IsEqualTo(before.Revision);
        await Assert.That(ReferenceEquals(after.LatestAnalysis, analysisBefore)).IsTrue();
        await Assert.That(JsonSerializer.Serialize(after.LatestAnalysis!.Diagnostics.Select(d => new { d.Severity, d.Code, d.Message })))
            .IsEqualTo(diagnosticsBefore);
    }

    [Test]
    public async Task GetDomainAnalysis_SubscriptionCommitGroups_AreSerializedWithObservablesAndCarriedFields() {
        var (sessionId, _) = McpTestTools.Store.Create("SubPlan");
        var dsl = McpTestTools.Surface.Define(sessionId, """
            domain Demo

            Run: entity {
              Id: Text
              Title: Text
              Draft: stage {
                PublishDraft: action { transition to Published }
              }
              Published: stage { }
            }

            Tracker: entity {
              draftRecorded: Boolean default(false)
              titleCopy: Text default("")
              run: Run optional
              when run Published as r {
                assign draftRecorded to true
                assign titleCopy to r Title
              }
            }
            """);
        if (!dsl.Success)
            throw new InvalidOperationException(string.Join("; ", dsl.Findings.Select(f => f.Message).Concat([dsl.Summary])));
        var response = McpTestTools.Query.GetDomainAnalysis(sessionId);
        await Assert.That(response.Success).IsTrue();
        var data = (AnalysisData)response.Data!;
        await Assert.That(data.SubscriptionPlans).IsNotNull();
        var plan = data.SubscriptionPlans!.Single(p => p.RelationshipName == "run");
        await Assert.That(plan.ObservableKinds).Contains("Stage");
        await Assert.That(plan.ObservableNames).Contains("Published");
        await Assert.That(plan.ProducerEntityNames).Contains("Run");
        await Assert.That(plan.CarriedFields).Contains("Title");
        await Assert.That(plan.CommitGroups).Contains("inline:Demo.Run.Published");
        await Assert.That(data.CommitGroups).IsNotNull();
        var group = data.CommitGroups!.Single(g => g.CommitGroup == "inline:Demo.Run.Published");
        await Assert.That(group.ObservableKind).IsEqualTo("Stage");
        await Assert.That(group.ObservableName).IsEqualTo("Published");
        await Assert.That(group.SubscriberSteps.Single().ConsumerEntityName).IsEqualTo("Tracker");
        await Assert.That(group.SubscriberSteps.Single().CarriedFields).Contains("Title");

        var json = JsonSerializer.Serialize(response);
        await Assert.That(json).Contains("\"commitGroups\":[");
        await Assert.That(json).Contains("inline:Demo.Run.Published");
        await Assert.That(json).Contains("\"carriedFields\":[");
        await Assert.That(json).Contains("\"observableKind\":\"Stage\"");
    }

    [Test]
    public async Task GetDomainAnalysis_AndOverview_ExposeNonSqlGuardRefusals() {
        var (sessionId, _) = McpTestTools.Store.Create("GuardRefusals");
        var dsl = McpTestTools.Surface.Define(sessionId, GuardSqlPassTests.RefusalFixture);
        if (!dsl.Success)
            throw new InvalidOperationException(string.Join("; ", dsl.Findings.Select(f => f.Message).Concat([dsl.Summary])));

        var response = McpTestTools.Query.GetDomainAnalysis(sessionId);
        await Assert.That(response.Success).IsTrue();
        var data = (AnalysisData)response.Data!;
        await Assert.That(data.SqlGuardRefusals).IsNotNull();
        var reasons = data.SqlGuardRefusals!.Select(f => f.ReasonKind).ToHashSet();
        await Assert.That(reasons).Contains("DateTimeParameterComparison");
        await Assert.That(reasons).Contains("CompositeEquality");
        await Assert.That(reasons).Contains("StringCollation");
        await Assert.That(reasons).Contains("StringLength");
        await Assert.That(reasons).Contains("ArithmeticOverflow");

        var date = data.SqlGuardRefusals!.First(f =>
            f.ReasonKind == "DateTimeParameterComparison" && f.ActionName == "DateCompare");
        await Assert.That(date.EntityName).IsEqualTo("Ledger");
        await Assert.That(date.SiteKind).IsEqualTo("ActionPolicy");
        await Assert.That(date.ElementPath).Contains("DateCompare");
        await Assert.That(date.Message).Contains("DateTime comparison");
        await Assert.That(data.SqlGuardRefusals!.Any(f =>
            f.SiteKind == "AggregateFact" && f.ActionName == "DateCompare"
            && f.ReasonKind == "DateTimeParameterComparison")).IsTrue();

        var json = JsonSerializer.Serialize(response);
        await Assert.That(json).Contains("\"sqlGuardRefusals\":[");
        await Assert.That(json).Contains("\"reasonKind\":\"DateTimeParameterComparison\"");
        await Assert.That(json).Contains("\"reasonKind\":\"ArithmeticOverflow\"");

        var overview = (DomainOverviewData)McpTestTools.Query.GetDomainOverview(sessionId).Data!;
        await Assert.That(overview.SqlGuardRefusals).IsNotNull();
        await Assert.That(overview.SqlGuardRefusals!.Select(f => f.ReasonKind).ToHashSet()).Contains("CompositeEquality");
        await Assert.That(JsonSerializer.Serialize(McpTestTools.Query.GetDomainOverview(sessionId)))
            .Contains("\"sqlGuardRefusals\":[");
    }

    [Test]
    public async Task EntitiesWithoutActions_ProduceNoInvariantFacts() {
        var (sessionId, _) = McpTestTools.Store.Create("NoActions");
        var dsl = McpTestTools.Surface.Define(sessionId, """
            domain Plain

            Item: entity {
              Qty: Number range(0, 10)
            }
            """);
        await Assert.That(dsl.Success).IsTrue();

        var data = (AnalysisData)McpTestTools.Query.GetDomainAnalysis(sessionId).Data!;

        await Assert.That(data.ActionInvariants).IsNull();
    }
    [Test]
    public async Task GetDomainAnalysis_AndOverview_ExposeAggregateCommitGroupAndCrossAggregateWriteFacts() {
        var (sessionId, _) = McpTestTools.Store.Create("AggregateFacts");
        var dsl = McpTestTools.Surface.Define(sessionId, CrossAggregateSource);
        if (!dsl.Success)
            throw new InvalidOperationException(string.Join("; ", dsl.Findings.Select(f => f.Message).Concat([dsl.Summary])));

        var response = McpTestTools.Query.GetDomainAnalysis(sessionId);
        await Assert.That(response.Success).IsTrue();
        var data = (AnalysisData)response.Data!;
        var group = data.CommitGroups!.Single(g => g.CommitGroup == "inline:Demo.Root.Published");
        await Assert.That(group.ProducerEntityName).IsEqualTo("Child");
        await Assert.That(group.ProducerAggregateRoot).IsEqualTo("Root");
        await Assert.That(group.CrossesAggregateBoundary).IsTrue();
        await Assert.That(group.MemberObservables!.Single().ProducerEntityName).IsEqualTo("Child");
        await Assert.That(group.CrossAggregateWrites!.Single().TargetEntityName).IsEqualTo("Watcher");

        var writes = data.ActionWrites!;
        var rename = writes.Single(w => w.EntityName == "Root" && w.ActionName == "Rename");
        await Assert.That(rename.CrossesAggregateBoundary).IsFalse();
        await Assert.That(rename.Writes.Single().EntityName).IsEqualTo("Root");
        var touchOther = writes.Single(w => w.EntityName == "Root" && w.ActionName == "TouchOther");
        await Assert.That(touchOther.CrossesAggregateBoundary).IsTrue();
        await Assert.That(touchOther.Writes.Single().EntityName).IsEqualTo("Other");

        var overview = (DomainOverviewData)McpTestTools.Query.GetDomainOverview(sessionId).Data!;
        await Assert.That(overview.CommitGroups!.Single(g => g.CommitGroup == "inline:Demo.Root.Published")
            .CrossesAggregateBoundary).IsTrue();
        await Assert.That(overview.ActionWrites!.Any(w => w.ActionName == "TouchOther" && w.CrossesAggregateBoundary)).IsTrue();

        var json = JsonSerializer.Serialize(response);
        await Assert.That(json).Contains("\"producerAggregateRoot\":\"Root\"");
        await Assert.That(json).Contains("\"crossesAggregateBoundary\":true");
        await Assert.That(json).Contains("\"crossAggregateWrites\":[");
        await Assert.That(json).Contains("\"actionWrites\":[");
    }

    [Test]
    public async Task SurfaceInspect_ExposesNonSqlGuardRefusals_AndCheckStaysClean() {
        var surface = McpTestTools.Surface;
        var workspace = surface.Open("InspectRefusals");
        var defined = surface.Define(workspace, GuardSqlPassTests.RefusalFixture);
        await Assert.That(defined.Success).IsTrue().Because(defined.Summary);
        await Assert.That(McpTestTools.Store.TryGet(workspace, out var before)).IsTrue();
        var analysisBefore = before.LatestAnalysis;
        var diagnosticsBefore = JsonSerializer.Serialize(analysisBefore!.Diagnostics.Select(d => new { d.Severity, d.Code, d.Message }));

        var overview = surface.Inspect(workspace);
        await Assert.That(overview.Success).IsTrue().Because(overview.Summary);
        var overviewRefusals = overview.Data!["sqlGuardRefusals"]!.AsArray();
        await Assert.That(overviewRefusals.Any(n =>
            n!["reasonKind"]!.GetValue<string>() == "DateTimeParameterComparison"
            && n["siteKind"]!.GetValue<string>() == "ActionPolicy"
            && n["entityName"]!.GetValue<string>() == "Ledger"
            && n["actionName"]!.GetValue<string>() == "DateCompare"
            && !string.IsNullOrWhiteSpace(n["elementPath"]!.GetValue<string>())
            && !string.IsNullOrWhiteSpace(n["message"]!.GetValue<string>()))).IsTrue();

        var action = surface.Inspect(workspace, "Ledger.DateCompare", "full");
        await Assert.That(action.Success).IsTrue().Because(action.Summary);
        var actionRefusals = action.Data!["sqlGuardRefusals"]!.AsArray();
        await Assert.That(actionRefusals.Any(n =>
            n!["reasonKind"]!.GetValue<string>() == "DateTimeParameterComparison"
            && n["elementPath"]!.GetValue<string>().Contains("DateCompare")
            && n["message"]!.GetValue<string>().Contains("DateTime"))).IsTrue();
        await Assert.That(action.Data!["description"]!.GetValue<string>()).IsEqualTo(action.Summary);
        await Assert.That(action.Data!["detail"]!.GetValue<string>()).IsEqualTo(action.Summary);

        var entity = surface.Inspect(workspace, "Ledger", "full");
        await Assert.That(entity.Success).IsTrue().Because(entity.Summary);
        var entityRefusals = entity.Data!["sqlGuardRefusals"]!.AsArray();
        await Assert.That(entityRefusals.Any(n =>
            n!["reasonKind"]!.GetValue<string>() == "CompositeEquality"
            && n["entityName"]!.GetValue<string>() == "Ledger")).IsTrue();

        var brief = surface.Inspect(workspace, "Ledger.DateCompare");
        await Assert.That(brief.Success).IsTrue().Because(brief.Summary);
        var briefKeys = brief.Data!.AsObject().Select(kv => kv.Key).ToList();
        await Assert.That(briefKeys).IsEquivalentTo(new[] { "description" });
        await Assert.That(brief.Data!["description"]!.GetValue<string>()).IsEqualTo(brief.Summary);

        var check = surface.Check(workspace);
        await Assert.That(check.Success).IsTrue().Because(check.Summary);
        await Assert.That(check.Data!["errorCount"]!.GetValue<int>()).IsEqualTo(0);
        await Assert.That(check.Data!["warningCount"]!.GetValue<int>()).IsEqualTo(0);
        await Assert.That(check.Data!["verdict"]!.GetValue<string>()).IsNotEqualTo("violated");
        await Assert.That(check.Findings.Any(f => f.Severity is "Error" or "Warning")).IsFalse();

        await Assert.That(McpTestTools.Store.TryGet(workspace, out var after)).IsTrue();
        await Assert.That(ReferenceEquals(after.LatestAnalysis, analysisBefore)).IsTrue();
        await Assert.That(JsonSerializer.Serialize(after.LatestAnalysis!.Diagnostics.Select(d => new { d.Severity, d.Code, d.Message })))
            .IsEqualTo(diagnosticsBefore);
    }

    [Test]
    public async Task SurfaceInspect_ExposesCrossAggregateWriteFacts_AndCheckStaysClean() {
        var surface = McpTestTools.Surface;
        var workspace = surface.Open("InspectAggregate");
        var defined = surface.Define(workspace, CrossAggregateSource);
        await Assert.That(defined.Success).IsTrue().Because(defined.Summary);
        await Assert.That(McpTestTools.Store.TryGet(workspace, out var before)).IsTrue();
        var analysisBefore = before.LatestAnalysis;
        var diagnosticsBefore = JsonSerializer.Serialize(analysisBefore!.Diagnostics.Select(d => new { d.Severity, d.Code, d.Message }));

        var overview = surface.Inspect(workspace);
        await Assert.That(overview.Success).IsTrue().Because(overview.Summary);
        var groups = overview.Data!["commitGroups"]!.AsArray();
        var group = groups.Single(g => g!["commitGroup"]!.GetValue<string>() == "inline:Demo.Root.Published")!;
        await Assert.That(group["crossesAggregateBoundary"]!.GetValue<bool>()).IsTrue();
        await Assert.That(group["crossAggregateWrites"]!.AsArray()
            .Any(w => w!["targetEntityName"]!.GetValue<string>() == "Watcher")).IsTrue();
        var overviewWrites = overview.Data!["actionWrites"]!.AsArray();
        await Assert.That(overviewWrites.Any(w =>
            w!["actionName"]!.GetValue<string>() == "TouchOther"
            && w["crossesAggregateBoundary"]!.GetValue<bool>()
            && w["writes"]!.AsArray().Any(t => t!["entityName"]!.GetValue<string>() == "Other"))).IsTrue();

        var touchOther = surface.Inspect(workspace, "Root.TouchOther", "full");
        await Assert.That(touchOther.Success).IsTrue().Because(touchOther.Summary);
        var writes = touchOther.Data!["actionWrites"]!.AsArray();
        await Assert.That(writes.Count).IsEqualTo(1);
        await Assert.That(writes[0]!["actionName"]!.GetValue<string>()).IsEqualTo("TouchOther");
        await Assert.That(writes[0]!["crossesAggregateBoundary"]!.GetValue<bool>()).IsTrue();
        await Assert.That(writes[0]!["writes"]![0]!["entityName"]!.GetValue<string>()).IsEqualTo("Other");

        var publish = surface.Inspect(workspace, "Child.Draft.Publish", "full");
        await Assert.That(publish.Success).IsTrue().Because(publish.Summary);
        var publishGroups = publish.Data!["commitGroups"]!.AsArray();
        await Assert.That(publishGroups.Any(g =>
            g!["commitGroup"]!.GetValue<string>() == "inline:Demo.Root.Published"
            && g["crossAggregateWrites"]!.AsArray().Any(w => w!["targetEntityName"]!.GetValue<string>() == "Watcher"))).IsTrue();

        var root = surface.Inspect(workspace, "Root", "full");
        await Assert.That(root.Success).IsTrue().Because(root.Summary);
        await Assert.That(root.Data!["actionWrites"]!.AsArray().Any(w =>
            w!["actionName"]!.GetValue<string>() == "TouchOther")).IsTrue();
        await Assert.That(root.Data!["commitGroups"]!.AsArray().Any(g =>
            g!["commitGroup"]!.GetValue<string>() == "inline:Demo.Root.Published"
            && g["crossAggregateWrites"]!.AsArray().Any(w => w!["targetEntityName"]!.GetValue<string>() == "Watcher"))).IsTrue();

        var check = surface.Check(workspace);
        await Assert.That(check.Success).IsTrue().Because(check.Summary);
        await Assert.That(check.Data!["errorCount"]!.GetValue<int>()).IsEqualTo(0);
        await Assert.That(check.Data!["warningCount"]!.GetValue<int>()).IsEqualTo(0);
        await Assert.That(check.Data!["verdict"]!.GetValue<string>()).IsNotEqualTo("violated");
        await Assert.That(check.Findings.Any(f => f.Severity is "Error" or "Warning")).IsFalse();

        await Assert.That(McpTestTools.Store.TryGet(workspace, out var after)).IsTrue();
        await Assert.That(ReferenceEquals(after.LatestAnalysis, analysisBefore)).IsTrue();
        await Assert.That(JsonSerializer.Serialize(after.LatestAnalysis!.Diagnostics.Select(d => new { d.Severity, d.Code, d.Message })))
            .IsEqualTo(diagnosticsBefore);
    }
}
