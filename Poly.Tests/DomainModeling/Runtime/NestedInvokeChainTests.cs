using Poly.DomainModeling.Runtime;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// #1115 round 3: the counted invoke-chain limit bounds callables, not the stack a link spends. A chain under
/// that limit whose invoke sits inside nested branches is thousands of frames deep and used to abort the process
/// on the 16 MB compile stack. The measurements run in-process: a stack overflow aborts the run instead of
/// failing one test. Round 4: the test analyzes and lowers on the 16 MB parse stack
/// (<see cref="DslLimits.RunOnParseStack"/>) the way <c>poly_define</c> and the simulator do, so every row reaches
/// the ABI compile budget instead of stopping in analysis on the test thread.
/// </summary>
public class NestedInvokeChainTests {
    /// <summary>A chain of distinct actions, each invoking the next inside <paramref name="nest"/> nested ifs.</summary>
    private static string NestedChain(int links, int nest) {
        var actions = new List<string>(links);
        var open = string.Concat(Enumerable.Repeat("if (N >= 0) { ", nest));
        var close = string.Concat(Enumerable.Repeat(" }", nest));
        for (var i = 1; i < links; i++)
            actions.Add($"  A{i}: action {{ {open}invoke A{i + 1}{close} }}");
        actions.Add($"  A{links}: action {{ assign N to 1 }}");
        return "domain Chain\nA: entity {\n  N: Number default(0)\n" + string.Join("\n", actions) + "\n}\n";
    }

    /// <summary>
    /// Runs the define-accepted path (<see cref="EvolvedDomain.FromDsl"/> analyzes) and then the simulator's
    /// Create/Invoke. Analysis, lowering or compile may each be the typed stack refusal; a successful run is also
    /// legal. Returns which outcome the row produced.
    /// </summary>
    private static async Task<string> RunNested(int links, int nest) {
        // poly_define analyzes on the parse stack and the simulator lowers there (#1115 round 4). Doing the
        // same here means a row that gets past this point really reached the ABI compile budget rather than
        // stopping in analysis on this thread's default stack.
        var (domain, executor) = DslLimits.RunOnParseStack(() => {
            var (domain, _) = EvolvedDomain.FromDsl(NestedChain(links, nest));
            return (domain, ModuleExec.For(domain));
        });
        var created = executor.Create("A", new Dictionary<string, object?>());
        if (!created.Succeeded) {
            await Assert.That(created.Error).Contains("invoke chain");
            await Assert.That(created.Error).Contains("too deep");
            await Assert.That(created.Error).DoesNotContain("thread with a larger stack");
            return "refused";
        }
        var outcome = executor.Invoke(created.Instance!, "A1");
        if (!outcome.Succeeded) {
            await Assert.That(outcome.Error).Contains("invoke chain");
            await Assert.That(outcome.Error).Contains("too deep");
            await Assert.That(outcome.Error).DoesNotContain("thread with a larger stack");
            return "refused";
        }
        return "ran";
    }

    /// <summary>
    /// What each row produces on 47fb2f23: only 120 links at nesting 5 and the plain 256-link chain still run;
    /// every deeper or longer row is the counted limit's typed refusal, never an abort.
    /// </summary>
    private static string ExpectedOutcome(int links, int nest) =>
        (links, nest) is (120, 5) or (256, 0) ? "ran" : "refused";

    // A 256-link chain at every nesting depth the DSL's statement limit allows in the small.
    [Test]
    [Arguments(256, 1)]
    [Arguments(256, 2)]
    [Arguments(256, 3)]
    [Arguments(256, 4)]
    [Arguments(256, 5)]
    [Arguments(256, 6)]
    [Arguments(256, 7)]
    [Arguments(256, 8)]
    [Arguments(256, 9)]
    [Arguments(256, 10)]
    [Arguments(256, 11)]
    [Arguments(256, 12)]
    public async Task NestedInvokeChain_256Links_NeverAbortsTheRun(int links, int nest) =>
        await Assert.That(await RunNested(links, nest)).IsEqualTo(ExpectedOutcome(links, nest));

    // Around and past the counted limit at a nesting depth that aborted Release builds before the fix.
    [Test]
    [Arguments(120, 5)]
    [Arguments(150, 5)]
    [Arguments(250, 5)]
    [Arguments(256, 5)]
    [Arguments(257, 5)]
    [Arguments(300, 5)]
    public async Task NestedInvokeChain_LinkCounts_NeverAbortTheRun(int links, int nest) =>
        await Assert.That(await RunNested(links, nest)).IsEqualTo(ExpectedOutcome(links, nest));

    // A plain chain: the counted limit still refuses cheaply, and a long one must never abort. Round 4 makes the
    // test analyze and lower every link for real, so the lengths stay inside the run budget; a 10 000-link
    // row that used to stop in analysis now spends minutes in the passes and proves nothing the 1 000-link row does not.
    [Test]
    [Arguments(256)]
    [Arguments(257)]
    [Arguments(1000)]
    public async Task PlainInvokeChain_NeverAbortsTheRun(int links) =>
        await Assert.That(await RunNested(links, 0)).IsEqualTo(ExpectedOutcome(links, 0));
}