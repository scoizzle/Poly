using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Language;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// #1115: a legal, acyclic invoke chain overflows the process when the simulator compiles its first
/// action (the ABI emitter inlines each callee's body, so compile depth grows with the chain). The
/// measurements run in-process: a stack overflow aborts the run instead of failing one test. The chain
/// must run on both hosts up to the emitter's counted limit, and a chain past it — through Invoke or
/// through an initial stage's entry — must be the typed refusal, never a throw.
/// </summary>
public class InvokeChainDepthTests {
    /// <summary>The chain length the issue reports dying at (#1115).</summary>
    private const int IssueChain = 34;

    /// <summary>A chain well past the issue's, still under the emitter's limit: the compile must not depend on its length.</summary>
    private const int LongChain = 200;

    /// <summary>Chains past the emitter's counted limit; every path must refuse, never abort.</summary>
    private const int RefusedChain = 400;
    private const int RefusedChain1000 = 1000;
    private const int RefusedChain3000 = 3000;

    /// <summary>A chain of distinct actions, each invoking the next; the last one assigns.</summary>
    private static string Chain(int links) {
        var actions = new List<string>(links);
        for (var i = 1; i < links; i++)
            actions.Add($"  A{i}: action {{ invoke A{i + 1} }}");
        actions.Add($"  A{links}: action {{ assign N to 1 }}");
        return "domain Chain\nA: entity {\n  N: Number default(0)\n" + string.Join("\n", actions) + "\n}\n";
    }

    /// <summary>The same chain reached from the initial stage's entry, so <c>Create</c> compiles it.</summary>
    private static string EntryChain(int links) {
        var actions = new List<string>(links);
        for (var i = 1; i < links; i++)
            actions.Add($"  A{i}: action {{ invoke A{i + 1} }}");
        actions.Add($"  A{links}: action {{ assign N to 1 }}");
        return "domain Chain\nA: entity {\n  N: Number default(0)\n" + string.Join("\n", actions)
            + "\n  Draft: stage {\n    entry { invoke A1 }\n  }\n}\n";
    }

    private static ModuleInstanceExecutor Executor(string dsl) {
        var changes = new PolyDslParser(dsl).Parse();
        // Apply, not ApplyAndAnalyze: the runtime refusal must be proved even when no analysis gate ran.
        var domain = new DomainEvolution(DomainTestFactory.Create("_", [], [])).Apply(changes).Root;
        return ModuleExec.For(domain);
    }

    private static void RunChain(int links) {
        var executor = Executor(Chain(links));

        var created = executor.Create("A", new Dictionary<string, object?>());
        if (!created.Succeeded)
            throw new InvalidOperationException("create A: " + created.Error);
        var outcome = executor.Invoke(created.Instance!, "A1");
        if (!outcome.Succeeded)
            throw new InvalidOperationException($"invoke A1 ({links} links): " + outcome.Error);
        if (Convert.ToInt64(created.Instance!.Bag["N"]) != 1L)
            throw new InvalidOperationException($"the last action did not assign; N = {created.Instance.Bag["N"]}");
    }

    /// <summary>A chain past the limit must be a failed <see cref="ModuleOutcome"/> naming the limit, not a throw.</summary>
    private static async Task AssertInvokeRefused(int links) {
        var executor = Executor(Chain(links));

        var created = executor.Create("A", new Dictionary<string, object?>());
        await Assert.That(created.Succeeded).IsTrue();
        var outcome = executor.Invoke(created.Instance!, "A1");

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Error).Contains("invoke chain is too deep");
        await Assert.That(outcome.Error).Contains("Shorten the chain");
    }

    /// <summary>The initial stage's entry invokes the chain, so the refusal must surface from <c>Create</c>.</summary>
    private static async Task AssertEntryInvokeRefused(int links) {
        var executor = Executor(EntryChain(links));

        var created = executor.Create("A", new Dictionary<string, object?>());

        await Assert.That(created.Succeeded).IsFalse();
        await Assert.That(created.Error).Contains("invoke chain is too deep");
        await Assert.That(created.Error).Contains("Shorten the chain");
    }

    [Test]
    public void InvokeChain_34Links_CompilesAndRuns() => RunChain(IssueChain);

    [Test]
    public void InvokeChain_200Links_CompilesAndRuns() => RunChain(LongChain);

    [Test]
    public async Task InvokeChain_400Links_NeverAbortsTheRun() =>
        await AssertInvokeRefused(RefusedChain);

    [Test]
    public async Task InvokeChain_1000Links_NeverAbortsTheRun() =>
        await AssertInvokeRefused(RefusedChain1000);

    /// <summary>A chain so long it spends far more than the counted limit: the emitter refuses the compile with the
    /// typed error instead of aborting. Observed on 47fb2f23: <c>Executor</c> and <c>Create</c> both succeed and
    /// <c>Invoke</c> reports the refusal.</summary>
    [Test]
    public async Task InvokeChain_3000Links_NeverAbortsTheRun() {
        var executor = Executor(Chain(RefusedChain3000));
        var created = executor.Create("A", new Dictionary<string, object?>());
        await Assert.That(created.Succeeded).IsTrue();
        var outcome = executor.Invoke(created.Instance!, "A1");
        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Error).Contains("invoke chain is too deep");
    }

    [Test]
    public async Task InvokeChain_FromInitialEntry_400Links_NeverAbortsTheRun() =>
        await AssertEntryInvokeRefused(RefusedChain);

    /// <summary>The same chain on both hosts: the simulator and the printed C# module lower the same bodies, so a
    /// legal chain must run on each and leave the same state (the interpreter sim and the C# print share the
    /// Syntax module body).</summary>
    [Test]
    public async Task InvokeChain_200Links_AgreesOnBothHosts() {
        var outcomes = await ParityScenario.FromDsl(Chain(LongChain), "InvokeChain200Links").AssertAgree(side => {
            side.Create("A", []);
            side.Invoke("A1");
        });

        await Assert.That(outcomes[1].Success).IsTrue();
        await Assert.That(outcomes[1].State["N"]).IsEqualTo("1");
    }
}