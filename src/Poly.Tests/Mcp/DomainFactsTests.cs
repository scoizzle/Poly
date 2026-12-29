using System.Text.Json;

using Poly.Mcp.Tools;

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
              when run PublishDraft as r {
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
        await Assert.That(plan.ObservableKinds).Contains("Action");
        await Assert.That(plan.ObservableNames).Contains("PublishDraft");
        await Assert.That(plan.ProducerEntityNames).Contains("Run");
        await Assert.That(plan.CarriedFields).Contains("Title");
        await Assert.That(plan.CommitGroups).Contains("inline:Demo.Run.PublishDraft");
        await Assert.That(data.CommitGroups).IsNotNull();
        var group = data.CommitGroups!.Single(g => g.CommitGroup == "inline:Demo.Run.PublishDraft");
        await Assert.That(group.ObservableKind).IsEqualTo("Action");
        await Assert.That(group.ObservableName).IsEqualTo("PublishDraft");
        await Assert.That(group.SubscriberSteps.Single().ConsumerEntityName).IsEqualTo("Tracker");
        await Assert.That(group.SubscriberSteps.Single().CarriedFields).Contains("Title");

        var json = JsonSerializer.Serialize(response);
        await Assert.That(json).Contains("\"commitGroups\":[");
        await Assert.That(json).Contains("inline:Demo.Run.PublishDraft");
        await Assert.That(json).Contains("\"carriedFields\":[");
        await Assert.That(json).Contains("\"observableKind\":\"Action\"");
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
}