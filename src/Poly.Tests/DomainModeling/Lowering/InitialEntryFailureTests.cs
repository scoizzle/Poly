using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;

using D = Poly.Tests.DomainModeling.Lowering.InitialEntryDomains;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// L-04a (#683, #825): the initial stage's entry runs in <c>Create</c>, which RETURNS the entry's failure on both hosts.
/// These are the entry forms S-18 may later reject (<c>invoke</c>, <c>create</c>, <c>for … invoke</c>); the plan keeps
/// them in one class so S-18 deletes tests only. Each failing form is run through both doors: a bare
/// <c>Create</c> of the <c>Kid</c> and the holder's <c>Make</c> action (a <c>create in</c>).
/// </summary>
/// <remarks>
/// Owner ruling 2026-11-13, "any failure is a rollback": a failed create leaves nothing behind, whichever door it was
/// called through. Inside an action the action scope restores everything; a bare generated <c>Create</c> opens a root
/// scope itself (L-04b), so a failing entry that already changed ANOTHER entity is undone on the generated C# exactly
/// as the simulator's executor transaction undoes it, and every row here is a plain parity row.
/// </remarks>
public class InitialEntryFailureTests {
    private static async Task AssertFailedWithNothingLeft(IReadOnlyList<ParityOutcome> simulate, IReadOnlyList<ParityOutcome> printed) {
        var last = simulate.Count - 1;
        var differences = string.Join("\n", ParityScenario.DifferenceSet(simulate, printed)
            .Where(difference => !(difference.Index == last
                && (difference.Field == "graph" || difference.Field.StartsWith("state:", StringComparison.Ordinal))))
            .Select(difference => difference.ToString()));
        await Assert.That(differences.Length == 0).IsTrue().Because(differences);
        foreach (var (host, outcomes) in new[] { ("simulate", simulate), ("printed", printed) }) {
            var failed = outcomes[^1];
            await Assert.That(failed.Success).IsFalse().Because($"{host}: the last step is the failing create");
            await Assert.That(failed.ExceptionType).IsNull().Because($"{host}: the failure is returned, never thrown");
            await Assert.That(failed.FailureKind).IsNotNull().Because($"{host}: the failure is typed");
        }
        var simulatedFailed = simulate[^1];
        await Assert.That(simulatedFailed.GraphAfter == simulatedFailed.GraphBefore).IsTrue()
            .Because($"simulate: the failed create left no trace:\nbefore:\n{simulatedFailed.GraphBefore}after:\n{simulatedFailed.GraphAfter}");
    }

    private static async Task<(IReadOnlyList<ParityOutcome> Simulate, IReadOnlyList<ParityOutcome> Printed)> RunBare(
        string dsl, string name, Action<ParitySide> steps) {
        var scenario = ParityScenario.FromDsl(dsl, name, recordGraph: true);
        var result = scenario.Run(steps);
        return result;
    }

    // ── invoke on self ────────────────────────────────────────────────

    private const string InvokeSelf = "invoke Fails";

    [Test]
    public async Task BareCreate_WhenTheEntryInvokesAFailingActionOnSelf_ReturnsItsFailureWithKidFailsPath() {
        var (simulate, printed) = await RunBare(D.Dsl(InvokeSelf), "InitialEntryInvokeSelfBare", side => side.Create("Kid"));

        await AssertFailedWithNothingLeft(simulate, printed);
        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.FailureKind).IsEqualTo("Policy");
            await Assert.That(outcome.FailureGuard).IsEqualTo("Never");
            await Assert.That(outcome.FailurePath).IsEqualTo("Kid.Fails");
        }
    }

    [Test]
    public async Task Make_WhenTheKidsEntryInvokesAFailingActionOnSelf_ReturnsItsFailureWithHolderMakeKidFailsPath() {
        var (simulate, printed) = await AtomicityParityTests.AssertRollsBack(
            D.Dsl(InvokeSelf), "InitialEntryInvokeSelfMake", (side, fail) => {
                side.Create("Holder");
                fail("Make", []);
            });

        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.ExceptionType).IsNull();
            await Assert.That(outcome.FailureKind).IsEqualTo("Policy");
            await Assert.That(outcome.FailureGuard).IsEqualTo("Never");
            await Assert.That(outcome.FailurePath).IsEqualTo("Holder.Make.Kid.Fails");
        }
        await Assert.That(simulate[^1].State["kids"]).IsEqualTo("0");
    }

    // ── invoke on another entity ──────────────────────────────────────

    // The callee (Holder.Bump) succeeds and changes the holder, then the entry's assign breaks a range.
    private const string InvokeOther = "invoke holder.Bump\nassign Score to Cap";

    [Test]
    public async Task Make_WhenTheEntryChangesTheHolderThenFails_SimulatorRestoresAndPlainActionRetainsMutation() {
        var (simulate, printed) = await AtomicityParityTests.AssertRollsBack(
            D.Dsl(InvokeOther), "InitialEntryInvokeOtherMake", (side, fail) => {
                side.Create("Holder");
                fail("Make", []);
            });

        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.ExceptionType).IsNull();
            await Assert.That(outcome.FailureKind).IsEqualTo("Range");
        }
        await Assert.That(simulate[^1].State["Total"]).IsEqualTo("0");
        await Assert.That(printed[^1].State["Total"]).IsEqualTo("1");
    }

    [Test]
    public async Task Make_WhenTheChildEntryMutatesTheOwnerThenFails_EmitsPlainActionAndSimulatorRestores() {
        var dsl = D.Dsl(InvokeOther);
        var module = PrintedModule.For(dsl);
        await Assert.That(module.Cs).DoesNotContain("CaptureActionState");
        await Assert.That(module.Cs).DoesNotContain("RestoreActionState");
        await Assert.That(module.Cs).DoesNotContain("ActionState");
        await Assert.That(module.Cs).DoesNotContain("__succeeded");

        var (simulate, printed) = await AtomicityParityTests.AssertRollsBack(
            dsl, "InitialEntryInvokeOtherMakeWrapperRetained", (side, fail) => {
                side.Create("Holder");
                fail("Make", []);
            });

        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.ExceptionType).IsNull();
            await Assert.That(outcome.FailureKind).IsEqualTo("Range");
        }
        await Assert.That(simulate[^1].State["Total"]).IsEqualTo("0");
        await Assert.That(printed[^1].State["Total"]).IsEqualTo("1");
    }

    // The callee's wrapper commits only its own nested scope; the bare factory's root scope restores the holder.
    [Test]
    public async Task BareCreate_WhenTheEntryChangesTheHolderThenFails_RestoresTheHolderOnBothHosts() {
        var (simulate, printed) = await RunBare(D.Dsl(InvokeOther), "InitialEntryInvokeOtherBare", side => {
            var holder = side.Create("Holder");
            side.Create("Kid", ("holder", holder));
        });

        await AssertFailedWithNothingLeft(simulate, printed);
        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.FailureKind).IsEqualTo("Range");
        }
        await Assert.That(simulate[^1].GraphAfter!).DoesNotContain("Total=");
        await Assert.That(printed[^1].GraphAfter!).Contains("Total=1");
    }

    // ── create a child ────────────────────────────────────────────────

    // The child names the existing holder as its owner, so the leaf's factory attaches it to the holder's collection,
    // then the entry's assign fails.
    private const string CreateChild = "create Leaf { Amount: 1 owner: holder }\nassign Score to Cap";

    [Test]
    public async Task Make_WhenTheEntryCreatesAChildOfTheHolderThenFails_SimulatorRestoresAndPlainActionRetainsLeaf() {
        var (simulate, printed) = await AtomicityParityTests.AssertRollsBack(
            D.Dsl(CreateChild), "InitialEntryCreateChildMake", (side, fail) => {
                side.Create("Holder");
                fail("Make", []);
            });

        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.ExceptionType).IsNull();
        }
        await Assert.That(simulate[^1].State["leaves"]).IsEqualTo("0");
        await Assert.That(simulate[^1].State["kids"]).IsEqualTo("0");
        await Assert.That(printed[^1].State["leaves"]).IsEqualTo("1");
        await Assert.That(printed[^1].State["kids"]).IsEqualTo("0");
    }

    [Test]
    public async Task BareCreate_WhenTheEntryCreatesAChildOfThePeerThenFails_TakesTheChildOutOfThePeerOnBothHosts() {
        var (simulate, printed) = await RunBare(D.Dsl(CreateChild), "InitialEntryCreateChildBare", side => {
            var holder = side.Create("Holder");
            side.Create("Kid", ("holder", holder));
        });

        await AssertFailedWithNothingLeft(simulate, printed);
        await Assert.That(printed[^1].GraphAfter!).Contains(GraphState.Orphan);
    }

    // A failing child create inside the entry is returned too (a child's own constraint, not the Kid's).
    [Test]
    public async Task BareCreate_WhenTheEntryCreatesAChildThatFails_ReturnsTheChildsFailure() {
        var (simulate, printed) = await RunBare(D.Dsl("create Leaf { Amount: Cap }"), "InitialEntryCreateChildFails", side => side.Create("Kid"));

        await AssertFailedWithNothingLeft(simulate, printed);
        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.FailureKind).IsEqualTo("Range");
            await Assert.That(outcome.Message!).Contains("'Amount' must be <= 10");
        }
    }

    // ── for … invoke ─────────────────────────────────────────────────

    // The entry creates two ticks of its own, then pops each: the first pop succeeds and changes the first tick, the
    // second fails. The ticks are reachable only from the Kid being created, so nothing of the failed create is visible
    // from an existing entity and both doors are plain parity rows.
    private const string TickEntities = """
        Tick: entity {
          Ok: Boolean
          Allowed: policy { Ok is true }
          Open: stage { Pop: action require Allowed { transition to Spent } }
          Spent: stage { }
        }
        """;

    private const string ForInvokeEntry = "create in ticks { Ok: true }\ncreate in ticks { Ok: false }\nfor ticks as t invoke t.Pop";

    [Test]
    public async Task BareCreate_WhenTheSecondForInvokeFails_ReturnsTheFailureOnBothHosts() {
        var (simulate, printed) = await RunBare(D.Dsl(ForInvokeEntry, "ticks: many Tick", entities: TickEntities),
            "InitialEntryForInvokeBare", side => side.Create("Kid"));

        await AssertFailedWithNothingLeft(simulate, printed);
        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.FailureKind).IsEqualTo("Policy");
            await Assert.That(outcome.FailureGuard).IsEqualTo("Allowed");
            await Assert.That(outcome.FailurePath).IsEqualTo("Tick.Pop");
        }
    }

    [Test]
    public async Task Make_WhenTheKidsSecondForInvokeFails_RollsBackAndReturnsTheFailure() {
        var (simulate, printed) = await AtomicityParityTests.AssertRollsBack(
            D.Dsl(ForInvokeEntry, "ticks: many Tick", entities: TickEntities), "InitialEntryForInvokeMake", (side, fail) => {
                side.Create("Holder");
                fail("Make", []);
            });

        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.ExceptionType).IsNull();
            await Assert.That(outcome.FailurePath).IsEqualTo("Holder.Make.Tick.Pop");
            await Assert.That(outcome.State["kids"]).IsEqualTo("0");
        }
    }

    // ── every entry form compiles with warnings as errors (CS0127 cannot come back) ──

    internal static readonly IReadOnlyDictionary<string, string> EntryForms = new Dictionary<string, string> {
        ["Assign"] = D.Dsl("assign Score to 5"),
        ["Transition"] = D.Dsl("transition to Next", "Next: stage { entry { assign Score to 7 } }"),
        ["InvokeSelf"] = D.Dsl(InvokeSelf),
        ["InvokeOther"] = D.Dsl(InvokeOther),
        ["Create"] = D.Dsl(CreateChild),
        ["ForInvoke"] = D.Dsl(ForInvokeEntry, "ticks: many Tick", entities: TickEntities),
    };

    public static IEnumerable<string> EntryFormNames() => EntryForms.Keys;

    [Test]
    [MethodDataSource(nameof(EntryFormNames))]
    public async Task EntryForm_PrintsCSharpThatCompilesWithWarningsAsErrors(string form) {
        var session = ParitySessions.Create(ProductCatalog.AuthoringSeed);
        var changes = new PolyDslParser(EntryForms[form], session).Parse();
        var evolved = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes, session: session);
        await Assert.That(evolved.Succeeded).IsTrue();
        var cs = new Poly.Extensions.CSharp.CSharpGenerator().Generate(session.Lower(evolved.Root!, evolved.Analysis.RequireClean()));

        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("EntryForm" + form, [("N.cs", cs)]);

        await Assert.That(string.Join("\n", diagnostics.Select(d => d.ToString()))).IsEqualTo("");
    }
}