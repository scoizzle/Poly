using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #374 S2: seeded step scripts over the stage graph, run through <see cref="ParityScenario"/>. The
/// oracle is the interpreter against the Roslyn-compiled printed C#; the generator states no expectation.
/// A divergence names the script (seed + index) and the differing step and field.
/// </summary>
public class ScenarioFuzzTests {
    internal const string DeskDsl = """
        domain Desk
        Priority: enum { Low, High }
        Ticket: entity {
          Note: Text length(1, 12) default("open")
          Score: Number range(0, 10) default(5)
          Level: Priority default(Low)
          Flag: Boolean default(false)
          CanClose: policy { Flag is true }
          Open: stage {
            Bump: action {
              assign Score to Score + 1
            }
            Annotate: action (text: Text) {
              assign Note to text
            }
            Mark: action {
              assign Flag to true
            }
            Escalate: action (level: Priority) {
              assign Level to level
              transition to Review
            }
            Close: action
              require CanClose
            {
              assign Note to "closed"
              transition to Closed
            }
          }
          Review: stage {
            Approve: action {
              transition to Closed
            }
            Reject: action {
              transition to Open
            }
          }
          Closed: stage {
            Reopen: action {
              assign Flag to false
              transition to Open
            }
          }
        }
        """;

    // The lowered module is broken, not the interpreter's domain: the printed side loses the guard.
    static readonly string GuardDropped = DeskDsl.Replace("""
              require CanClose
        """, "");

    // ...or loses a transition.
    static readonly string TransitionDropped = DeskDsl.Replace("""
              assign Note to "closed"
              transition to Closed
        """, """
              assign Note to "closed"
        """);

    static readonly Lazy<ParityScenario> Clean = new(() => ParityScenario.FromDsl(DeskDsl, "ScenarioFuzzClean"));
    static readonly Lazy<ParityScenario> NoGuard = new(() => ParityScenario.FromDsls(DeskDsl, GuardDropped, "ScenarioFuzzNoGuard"));
    static readonly Lazy<ParityScenario> NoTransition = new(() => ParityScenario.FromDsls(DeskDsl, TransitionDropped, "ScenarioFuzzNoTransition"));
    static readonly Lazy<Domain> Facts = new(() => EvolvedDomain.FromDsl(DeskDsl).Domain);

    // One run of the default set on the clean scenario, shared by the tests that read it: the module a
    // domain lowers to is bound to that Domain once, so two tests must not drive one scenario at the same time.
    static readonly Lazy<IReadOnlyList<(ScenarioScript Script, IReadOnlyList<ParityOutcome> Simulate, IReadOnlyList<ParityOutcome> Printed)>> CleanRuns = new(() => [.. DefaultSet().Select(script => {
        var (simulate, printed) = Clean.Value.Run(side => ScenarioGenerator.Apply(side, script));
        return (script, simulate, printed);
    })]);

    internal static IReadOnlyList<ScenarioScript> DefaultSet() => ScenarioGenerator.Generate(Facts.Value, ScenarioGenerator.DefaultSeed);

    static List<string> Differences(ParityScenario scenario, ScenarioScript script) {
        var (simulate, printed) = scenario.Run(side => ScenarioGenerator.Apply(side, script));
        return ParityScenario.Differences(simulate, printed);
    }

    [Test]
    public async Task Sanity_ThePremutatedDslsReallyDiffer() {
        await Assert.That(GuardDropped).IsNotEqualTo(DeskDsl);
        await Assert.That(TransitionDropped).IsNotEqualTo(DeskDsl);
    }

    [Test]
    public async Task Generate_SameSeedTwice_ProducesIdenticalScripts() {
        var first = ScenarioGenerator.Render(DefaultSet());
        var second = ScenarioGenerator.Render(DefaultSet());
        await Assert.That(second).IsEqualTo(first);
    }

    [Test]
    public async Task Generate_DifferentSeeds_ProduceDifferentScripts() {
        var a = ScenarioGenerator.Render(ScenarioGenerator.Generate(Facts.Value, 1));
        var b = ScenarioGenerator.Render(ScenarioGenerator.Generate(Facts.Value, 2));
        await Assert.That(a).IsNotEqualTo(b);
    }

    [Test]
    public async Task Generate_IsBounded() {
        var set = DefaultSet();
        await Assert.That(set.Count).IsEqualTo(ScenarioGenerator.DefaultScripts);
        // creates (3) + at most DefaultSteps steps
        await Assert.That(set.Max(s => s.Steps.Count)).IsLessThanOrEqualTo(3 + ScenarioGenerator.DefaultSteps);
        Assert.Throws<ArgumentOutOfRangeException>(() => ScenarioGenerator.Generate(Facts.Value, 1, ScenarioGenerator.MaxScripts + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScenarioGenerator.Generate(Facts.Value, 1, 1, ScenarioGenerator.MaxSteps + 1));
    }

    [Test]
    public async Task Generate_ReadsTheStageGraph_NotAFixedList() {
        var actions = DefaultSet().SelectMany(s => s.Steps).Where(s => s.Kind == "invoke").Select(s => s.Name).Distinct().Order().ToList();
        await Assert.That(actions).IsEquivalentTo(["Annotate", "Approve", "Bump", "Close", "Escalate", "Mark", "Reject", "Reopen"]);
    }

    /// <summary>
    /// The whole fuzz grid as one combined test: every default script runs clean (plain and traced),
    /// no-guard and no-transition rows are cases, and the summary case checks the generator's coverage.
    /// </summary>
    [Test, Timeout(600_000)]
    public async Task DefaultSeed_InterpreterAndPrintedCSharp_Agree(CancellationToken ct) {
        var cleanRuns = CleanRuns.Value;
        var cleanOutcomes = new List<ParityOutcome>();
        var guardDiverged = 0;
        var transitionDiverged = 0;
        var transitionSawStage = false;
        var cases = new List<TestCase>(cleanRuns.Count * 4 + 1);

        foreach (var run in cleanRuns) {
            var script = run.Script;
            cases.Add(new TestCase(
                $"fuzz/{StableId(script.Text)}/clean-plain",
                script.Text,
                "simulate and printed agree on every step",
                () => {
                    var diffs = ParityScenario.Differences(run.Simulate, run.Printed);
                    cleanOutcomes.AddRange(run.Simulate);
                    return diffs.Count == 0
                        ? CaseObservation.Pass("agreed")
                        : CaseObservation.Fail(string.Join("; ", diffs), diffs);
                }));

            cases.Add(new TestCase(
                $"fuzz/{StableId(script.Text)}/clean-traced",
                script.Text,
                "simulate and printed agree under VM trace capture",
                () => {
                    var (simulate, printed) = Clean.Value.RunTraced(side => ScenarioGenerator.Apply(side, script));
                    var diffs = ParityScenario.Differences(simulate, printed);
                    return diffs.Count == 0
                        ? CaseObservation.Pass("agreed")
                        : CaseObservation.Fail(string.Join("; ", diffs), diffs);
                }));

            cases.Add(new TestCase(
                $"fuzz/{StableId(script.Text)}/no-guard",
                script.Text,
                "a module without the CanClose guard diverges on Close",
                () => {
                    var diffs = Differences(NoGuard.Value, script);
                    if (diffs.Count == 0)
                        return CaseObservation.Pass("no divergence");
                    guardDiverged++;
                    return diffs.Any(d => d.StartsWith("invoke Close:", StringComparison.Ordinal))
                        ? CaseObservation.Pass("diverged on invoke Close")
                        : CaseObservation.Fail(string.Join("; ", diffs), diffs);
                }));

            cases.Add(new TestCase(
                $"fuzz/{StableId(script.Text)}/no-transition",
                script.Text,
                "a module without the Close transition diverges, and the summary sees a Stage difference",
                () => {
                    var diffs = Differences(NoTransition.Value, script);
                    if (diffs.Count == 0)
                        return CaseObservation.Pass("no divergence");
                    transitionDiverged++;
                    if (diffs.Any(d => d.Contains("'Stage' differs", StringComparison.Ordinal)))
                        transitionSawStage = true;
                    return CaseObservation.Pass($"diverged: {string.Join("; ", diffs)}");
                }));
        }

        cases.Add(new TestCase(
            "fuzz/coverage-summary",
            "default script set",
            "clean outcomes cover successes and failures and at least two stages; mutation controls diverge",
            () => {
                var succeeded = cleanOutcomes.Count(o => o.Success);
                var failed = cleanOutcomes.Count(o => !o.Success);
                var stages = cleanOutcomes.Select(o => o.State.TryGetValue("Stage", out var s) ? s : null)
                    .Where(s => s is not null).Distinct().Count();
                var problems = new List<string>();
                if (succeeded <= 30) problems.Add($"clean succeeded={succeeded} (need >30)");
                if (failed <= 10) problems.Add($"clean failed={failed} (need >10)");
                if (stages < 2) problems.Add($"stages={stages} (need >=2)");
                if (guardDiverged == 0) problems.Add("no-guard mutation never diverged");
                if (transitionDiverged == 0 || !transitionSawStage)
                    problems.Add($"no-transition mutation diverged={transitionDiverged}, saw Stage={transitionSawStage}");
                return problems.Count == 0
                    ? CaseObservation.Pass($"succeeded={succeeded} failed={failed} stages={stages}")
                    : CaseObservation.Fail(string.Join("; ", problems), problems);
            }));

        await CaseRunner.RunAsync("scenario-fuzz", cases, expectedCount: cleanRuns.Count * 4 + 1, cancellationToken: ct);
    }

    static string StableId(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..12];
}
