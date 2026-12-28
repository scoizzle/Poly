using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Wave 4: an action's explicit requires combine with the post-conditions its effects imply. A require the
/// earlier requires make vacuous is DMEFF022; a landing stage whose require the effects provably falsify is
/// DMEFF023; a transition into a stage whose require the requires and effects do not establish is DMEFF024.
/// </summary>
public class ImplicitPostconditionTests {
    private const string CoverageReport = """
        domain Coverage
        TraceState: enum { Mapped, Unmapped }
        Report: entity {
          isComplete: Boolean default(false)
          entries: many Entry
          problems: many Problem
          CompleteHasNoProblems: policy { not isComplete or count problems == 0 }
          CompleteHasNoUnaccounted: policy { not isComplete or count entries where state is Unmapped == 0 }
          AddEntry: action (stateValue: TraceState) -> Entry
            require not isComplete
          {
            create in entries { state: stateValue }
          }
          AddProblem: action (detailText: Text) -> Problem
            require not isComplete
            require CompleteHasNoProblems
          {
            create in problems { detail: detailText }
          }
          MarkComplete: action ()
            require not isComplete
            require count problems == 0
            require CompleteHasNoProblems
            require CompleteHasNoUnaccounted
          {
            assign isComplete to true
          }
        }
        Entry: entity {
          state: TraceState default(Unmapped)
          report: Report
        }
        Problem: entity {
          detail: Text
          report: Report
        }
        """;

    private const string ProjectionResult = """
        domain Projection
        Result: entity {
          success: Boolean default(false)
          catalogColumns: Number range(0,) default(0)
          rows: many Row
          ColumnAccounting: policy { not success or count rows where emitsColumn == true == catalogColumns }
          RecordResult: action (succeeded: Boolean, columnCount: Number)
            require columnCount >= 0
            require count rows where emitsColumn == true == columnCount
          {
            assign success to succeeded
            assign catalogColumns to columnCount
          }
          AddRow: action (emits: Boolean) -> Row
            require not success
            require ColumnAccounting
          {
            create in rows { emitsColumn: emits }
          }
        }
        Row: entity {
          emitsColumn: Boolean
          result: Result
        }
        """;

    private static (Domain Domain, AnalysisResult Analysis) Run(string poly) {
        var session = SessionBuilder.CreateEmpty().WithHostTargetTypeSystem(CSharpTypeSystem.Shared).LoadCore().LoadTemporal()
            .Build();
        var changes = new PolyDslParser(poly, session).Parse();
        var domain = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).Apply(changes, session: session).Root;
        return (domain, session.Analyze(domain));
    }

    private static List<Poly.AbstractSyntax.Analysis.Diagnostic> Of(AnalysisResult analysis, string code) =>
        [.. analysis.Diagnostics.Where(d => d.Code == code)];

    private static Action ActionOf(Domain domain, string entity, string action) =>
        domain.Types.OfType<Entity>().Single(e => e.Name == entity).Actions.Single(a => a.Name == action);

    [Test]
    public async Task MarkComplete_RequiresMadeVacuousByNotComplete_WarnDMEFF022() {
        var (domain, analysis) = Run(CoverageReport);
        await Assert.That(analysis.HasErrors).IsFalse();
        var vacuous = Of(analysis, "DMEFF022");
        var markComplete = ActionOf(domain, "Report", "MarkComplete");
        var flagged = vacuous.Select(d => d.Node).OfType<Policy>().Select(p => p.Name).ToList();
        await Assert.That(vacuous.All(d => d.Severity == DiagnosticSeverity.Warning)).IsTrue();
        await Assert.That(flagged.Count(n => n == "CompleteHasNoProblems")).IsEqualTo(2);
        await Assert.That(flagged.Count(n => n == "CompleteHasNoUnaccounted")).IsEqualTo(1);
        await Assert.That(vacuous.Count).IsEqualTo(3);
        await Assert.That(markComplete.Policies.Any(p => p.Name == "CompleteHasNoUnaccounted")).IsTrue();
    }

    [Test]
    public async Task MarkComplete_EffectsFalsifyVacuousRequire_PublishesHoistedPostcondition() {
        var (domain, analysis) = Run(CoverageReport);
        var meta = analysis.GetMetadata<ActionPostconditionMetadata>(ActionOf(domain, "Report", "MarkComplete"));
        await Assert.That(meta).IsNotNull();
        var unaccounted = meta!.Postconditions.Single(p => p.Require.Name == "CompleteHasNoUnaccounted");
        // isComplete := true substituted: `not true or count entries where ... == 0` folds to the count comparison.
        await Assert.That(unaccounted.Hoisted).IsTypeOf<Comparison>();
        // count problems == 0 is an explicit require, so CompleteHasNoProblems still holds after the assign.
        await Assert.That(meta.Postconditions.Any(p => p.Require.Name == "CompleteHasNoProblems")).IsFalse();
    }

    [Test]
    public async Task AddProblem_VacuousRequireTheEffectsCannotFalsify_HasNoPostcondition() {
        var (domain, analysis) = Run(CoverageReport);
        await Assert.That(analysis.GetMetadata<ActionPostconditionMetadata>(ActionOf(domain, "Report", "AddProblem"))).IsNull();
    }

    [Test]
    public async Task ProjectionAddRow_NotSuccessMakesAccountingVacuous_WarnsWithoutPostcondition() {
        var (domain, analysis) = Run(ProjectionResult);
        await Assert.That(analysis.HasErrors).IsFalse();
        var vacuous = Of(analysis, "DMEFF022");
        await Assert.That(vacuous.Count).IsEqualTo(1);
        await Assert.That(((Policy)vacuous[0].Node).Name).IsEqualTo("ColumnAccounting");
        await Assert.That(analysis.GetMetadata<ActionPostconditionMetadata>(ActionOf(domain, "Result", "AddRow"))).IsNull();
    }

    [Test]
    public async Task RealRequires_AreNotVacuous() {
        var (_, analysis) = Run(ProjectionResult.Replace("    require not success\n    require ColumnAccounting\n", "    require not success\n"));
        await Assert.That(Of(analysis, "DMEFF022").Count).IsEqualTo(0);
    }

    [Test]
    public async Task DuplicateRequire_IsVacuous() {
        var (_, analysis) = Run("""
            domain D
            Doc: entity {
              Total: Number default(0)
              Positive: policy { Total > 0 }
              Bump: action
                require Positive
                require Positive
              {
                assign Total to Total + 1
              }
            }
            """);
        await Assert.That(Of(analysis, "DMEFF022").Count).IsEqualTo(1);
    }

    private const string Lifecycle = """
        domain Flow
        Ticket: entity {
          Resolution: Text optional
          Closed: Boolean default(false)
          HasResolution: policy { Resolution is not null }
          IsClosed: policy { Closed }
          Open: stage {
            Resolve: action (text: Text) {
              assign Resolution to text
              assign Closed to true
              transition to Resolved
            }
            Abandon: action {
              assign Closed to false
              transition to Resolved
            }
            Skip: action {
              transition to Resolved
            }
            Maybe: action (close: Boolean) {
              if (close) { assign Closed to true }
              transition to Resolved
            }
            Decide: action (close: Boolean) {
              assign Closed to close
              transition to Resolved
            }
          }
          Resolved: stage require IsClosed { }
        }
        """;

    [Test]
    public async Task TransitionEstablishingDestinationRequire_HasNoFinding() {
        var (_, analysis) = Run(Lifecycle);
        var unguarded = Of(analysis, "DMEFF024");
        await Assert.That(unguarded.Any(d => ((Action)d.Node).Name == "Resolve")).IsFalse();
        await Assert.That(Of(analysis, "DMEFF023").Any(d => ((Action)d.Node).Name == "Resolve")).IsFalse();
    }

    [Test]
    public async Task TransitionFalsifyingDestinationRequire_IsDMEFF023() {
        var (_, analysis) = Run(Lifecycle);
        var violated = Of(analysis, "DMEFF023");
        await Assert.That(violated.Count).IsEqualTo(1);
        await Assert.That(violated[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(((Action)violated[0].Node).Name).IsEqualTo("Abandon");
    }

    [Test]
    public async Task UncertainTransitionIntoStage_IsDMEFF024Warning() {
        var (_, analysis) = Run(Lifecycle);
        var unguarded = Of(analysis, "DMEFF024");
        await Assert.That(unguarded.Count).IsEqualTo(1);
        await Assert.That(unguarded[0].Severity).IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(((Action)unguarded[0].Node).Name).IsEqualTo("Maybe");
    }

    [Test]
    public async Task TransitionNotRepeatingDestinationRequire_HasNoWarning() {
        // Skip leaves Closed as it was and Decide copies an argument: the destination require is each action's
        // implicit post-condition (re-checked after the effects), so neither must repeat it as a require.
        var (_, analysis) = Run(Lifecycle);
        var flagged = Of(analysis, "DMEFF024").Concat(Of(analysis, "DMEFF023"))
            .Select(d => ((Action)d.Node).Name).ToList();
        await Assert.That(flagged.Contains("Skip")).IsFalse();
        await Assert.That(flagged.Contains("Decide")).IsFalse();
    }

    [Test]
    public async Task EntityLevelActionFalsifyingOneStage_IsNotAnError() {
        // Reset can run in Active, so Draft refusing it at runtime does not make it wrong.
        var (_, analysis) = Run("""
            domain Gate
            Order: entity {
              Total: Number range(0, 500) default(0)
              Big: policy { Total > 100 }
              Draft: stage require Big { Go: action { transition to Active } }
              Active: stage { }
              Reset: action { assign Total to 0 }
            }
            """);
        await Assert.That(Of(analysis, "DMEFF023").Count).IsEqualTo(0);
    }

    [Test]
    public async Task RequireRepeatingAStageRequire_WarnsWithoutPostcondition() {
        var (domain, analysis) = Run("""
            domain Room
            Contract: entity {
              Items: many Item
              HasRoom: policy { count Items < 3 }
              Draft: stage require HasRoom {
                Claim: action require HasRoom { create in Items { } }
              }
            }
            Item: entity { contract: Contract }
            """);
        await Assert.That(Of(analysis, "DMEFF022").Count).IsEqualTo(1);
        var claim = domain.Types.OfType<Entity>().Single(e => e.Name == "Contract").Stages.Single().Actions.Single();
        await Assert.That(analysis.GetMetadata<ActionPostconditionMetadata>(claim)).IsNull();
    }

    [Test]
    public async Task TransitionIntoStageWithoutRequires_HasNoFinding() {
        var (_, analysis) = Run("""
            domain Flow
            Proposal: entity {
              Reason: Text optional
              Open: stage {
                Accept: action { transition to Accepted }
                Reject: action (why: Text) {
                  assign Reason to why
                  transition to Rejected
                }
              }
              Accepted: stage {}
              Rejected: stage {}
            }
            """);
        await Assert.That(Of(analysis, "DMEFF022").Count + Of(analysis, "DMEFF023").Count + Of(analysis, "DMEFF024").Count)
            .IsEqualTo(0);
    }
}
