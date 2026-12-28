using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// Wave 4: the post-conditions an action's effects imply are enforced on the one lowered module, so the
/// simulator and the printed C# refuse alike. A require the earlier requires made vacuous, which the effects can
/// falsify (<c>MarkComplete</c>), is checked against the post-state — hoisted to entry for a straight-line body,
/// re-checked after the effects otherwise — and a transition's destination stage require is re-checked after the
/// effects (#518/#577), with the writes rolled back on a refusal.
/// </summary>
public sealed class ImplicitPostconditionParityTests {
    private const string Coverage = """
        domain Coverage
        Report: entity {
          isComplete: Boolean default(false)
          entries: many Entry
          problems: many Problem
          CompleteHasNoProblems: policy { not isComplete or count problems == 0 }
          CompleteHasNoUnaccounted: policy { not isComplete or count entries where mapped == false == 0 }
          AddEntry: action (mappedValue: Boolean) -> Entry
            require not isComplete
          {
            create in entries { mapped: mappedValue }
          }
          MarkComplete: action ()
            require not isComplete
            require count problems == 0
            require CompleteHasNoProblems
            require CompleteHasNoUnaccounted
          {
            assign isComplete to true
          }
          AddAndComplete: action (mappedValue: Boolean)
            require not isComplete
            require CompleteHasNoUnaccounted
          {
            create in entries { mapped: mappedValue }
            assign isComplete to true
          }
        }
        Entry: entity {
          mapped: Boolean default(false)
          report: Report
        }
        Problem: entity {
          detail: Text
          report: Report
        }
        """;

    private const string Ticket = """
        domain Tickets
        Ticket: entity {
          closed: Boolean default(false)
          IsClosed: policy { closed }
          Open: stage {
            Resolve: action (done: Boolean) {
              assign closed to done
              transition to Resolved
            }
          }
          Resolved: stage require IsClosed { }
        }
        """;

    [Test]
    public async Task MarkComplete_WithUnmappedEntry_IsRefusedOnBothHosts() {
        var outcomes = await ParityScenario.FromDsl(Coverage, "ImplicitPostconditionUnmapped").AssertAgree(side => {
            side.Create("Report");
            side.Invoke("AddEntry", ("mappedValue", false));
            side.Invoke("MarkComplete");
            side.EvaluatePolicy("CompleteHasNoUnaccounted");
        });

        var markComplete = outcomes[2];
        await Assert.That(markComplete.Success).IsFalse();
        await Assert.That(markComplete.FailureKind).IsEqualTo("Policy");
        await Assert.That(markComplete.FailurePath).IsEqualTo("Report.MarkComplete");
        await Assert.That(markComplete.FailureGuard).IsEqualTo("CompleteHasNoUnaccounted");
        await Assert.That(markComplete.State["isComplete"]).IsEqualTo("False");
        await Assert.That(outcomes[3].State["CompleteHasNoUnaccounted"]).IsEqualTo("True");
    }

    [Test]
    public async Task MarkComplete_WithOnlyMappedEntries_SucceedsAndLeavesThePolicyTrue() {
        var outcomes = await ParityScenario.FromDsl(Coverage, "ImplicitPostconditionMapped").AssertAgree(side => {
            side.Create("Report");
            side.Invoke("AddEntry", ("mappedValue", true));
            side.Invoke("MarkComplete");
            side.EvaluatePolicy("CompleteHasNoUnaccounted");
        });

        await Assert.That(outcomes[2].Success).IsTrue();
        await Assert.That(outcomes[2].State["isComplete"]).IsEqualTo("True");
        await Assert.That(outcomes[3].State["CompleteHasNoUnaccounted"]).IsEqualTo("True");
    }

    [Test]
    public async Task NonStraightLineBody_RechecksVacuousRequireAfterEffects_AndRollsBack() {
        var outcomes = await ParityScenario.FromDsl(Coverage, "ImplicitPostconditionPostCheck").AssertAgree(side => {
            // A refusal after the effects leaves the printed POCO's writes for the unit of work to discard
            // (ParityScenario.SemanticDifferenceSet), so each path gets its own record.
            side.Create("Report");
            side.Invoke("AddAndComplete", ("mappedValue", false));
            side.Create("Report");
            side.Invoke("AddAndComplete", ("mappedValue", true));
        });

        await Assert.That(outcomes[1].Success).IsFalse();
        await Assert.That(outcomes[1].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[1].FailureGuard).IsEqualTo("CompleteHasNoUnaccounted");
        // The simulator rolls its bag back.
        await Assert.That(outcomes[1].State["isComplete"]).IsEqualTo("False");
        await Assert.That(outcomes[3].Success).IsTrue();
        await Assert.That(outcomes[3].State["isComplete"]).IsEqualTo("True");
    }

    [Test]
    public async Task TransitionIntoStage_DestinationRequireIsCheckedAfterEffects_OnBothHosts() {
        var outcomes = await ParityScenario.FromDsl(Ticket, "ImplicitPostconditionDestination").AssertAgree(side => {
            side.Create("Ticket");
            side.Invoke("Resolve", ("done", false));
            side.Create("Ticket");
            side.Invoke("Resolve", ("done", true));
        });

        await Assert.That(outcomes[1].Success).IsFalse();
        await Assert.That(outcomes[1].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[1].FailureGuard).IsEqualTo("IsClosed");
        await Assert.That(outcomes[1].State["closed"]).IsEqualTo("False");
        await Assert.That(outcomes[3].Success).IsTrue();
        await Assert.That(outcomes[3].State["closed"]).IsEqualTo("True");
    }
}
