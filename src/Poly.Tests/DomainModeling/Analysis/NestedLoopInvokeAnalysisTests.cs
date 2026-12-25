using System.Diagnostics;
using System.Text;

using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #1491: a chain of actions that each invoke the next inside a loop must analyze in bounded time.
/// The action-walk cache is keyed by <c>EnvFingerprint</c>; #1490's semantic constraint equality lets
/// the outcome computed on a loop fixpoint round be replayed for the final walk (and further callers)
/// even when the constraint nodes are fresh instances. Without it the nested chain re-walks its suffix
/// exponentially. The violating-leaf case also pins that the cache never changes the sound result.
/// </summary>
public class NestedLoopInvokeAnalysisTests {
    private static string Chain(int depth, string leafBody) {
        var actions = new StringBuilder();
        for (var i = 0; i < depth; i++)
            actions.Append($"  A{i}: action {{ for l in lines {{ invoke A{i + 1} }} }}\n");
        actions.Append($"  A{depth}: action {{ {leafBody} }}\n");
        return $$"""
            domain N
            Line: entity { N: Number optional }
            Order: entity {
              Qty: Number range(0, 100)
              Seen: Number range(0, 10) optional
              lines: many Line
              Go: action { invoke A0 }
            {{actions}}
            }
            """;
    }

    private static (Domain Domain, AnalysisResult Analysis) Analyze(string dsl) {
        var changes = new PolyDslParser(dsl).Parse();
        var applied = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).Apply(changes);
        if (!applied.Succeeded)
            throw new InvalidOperationException("mutation failed: " + applied.FailureSummary);
        return (applied.Root, TestCatalogs.Analyze(applied.Root));
    }

    private static string RangeFindings(AnalysisResult analysis) {
        var findings = analysis.Diagnostics
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .Where(d => d.Code is DomainModelDiagnosticCodes.EffectConstraintViolation
                or DomainModelDiagnosticCodes.ConstraintUndecided
                or DomainModelDiagnosticCodes.ConstraintSatisfiability)
            .Select(d => d.Code + (d.Severity == DiagnosticSeverity.Error ? "!" : "?") + " " + d.Message)
            .ToList();
        return findings.Count == 0 ? "clean" : string.Join(" | ", findings);
    }

    private const string SeenFinding =
        "DMEFF008? Assigned expression value range [0, 100] can fall outside constraint range(0, 10) on property 'Seen'.";

    private static string ExpectedCallChainFindings(int depth) =>
        string.Join(" | ", [
            $"DMEFF008? Call-chain postcondition (Go → A{depth}): assigned value range [0, 100] can fall outside constraint range(0, 10) on property 'Seen'.",
            .. Enumerable.Range(0, depth).Select(i =>
                $"DMEFF008? Call-chain postcondition (A{i} → A{depth}): assigned value range [0, 100] can fall outside constraint range(0, 10) on property 'Seen'."),
            SeenFinding,
        ]);

    [Test]
    public async Task Depth8_NestedLoopInvoke_CleanChain_AnalyzesCleanWithinBoundedTime() {
        const int depth = 8;
        var stopwatch = Stopwatch.StartNew();
        var (_, analysis) = Analyze(Chain(depth, "assign Qty to 5"));
        stopwatch.Stop();
        await Assert.That(RangeFindings(analysis)).IsEqualTo("clean");
        await Assert.That(stopwatch.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Depth8_NestedLoopInvoke_ViolatingLeaf_IsStillFlaggedExactly() {
        const int depth = 8;
        var stopwatch = Stopwatch.StartNew();
        var (_, analysis) = Analyze(Chain(depth, "assign Seen to Qty"));
        stopwatch.Stop();
        await Assert.That(RangeFindings(analysis)).IsEqualTo(ExpectedCallChainFindings(depth));
        await Assert.That(stopwatch.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Depth18_NestedLoopInvoke_CachesAcrossRounds_AndCompletesInBoundedTime() {
        // At depth 18 an identity-keyed cache re-walks the suffix ~2^18 times (~17s before #1490);
        // semantic keying keeps the whole chain linear and well under a second.
        const int depth = 18;
        var stopwatch = Stopwatch.StartNew();
        var (_, analysis) = Analyze(Chain(depth, "assign Qty to 5"));
        stopwatch.Stop();
        await Assert.That(RangeFindings(analysis)).IsEqualTo("clean");
        await Assert.That(stopwatch.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));
    }
}
