using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Pins the two soundness defects the cleared-callee walk cache had: the key must hold the callee's ACTUAL argument
/// values, and a replay must apply exactly the properties the callee's effects rewrote, not its whole post-state.
/// Each test publishes the callee before its callers, so the second caller is the one that would reuse a cached walk.
/// </summary>
public class EffectWalkCacheSoundnessTests {
    private static EvolutionResult Parse(string dsl) {
        var changes = new PolyDslParser(dsl).Parse();
        var empty = DomainTestFactory.Create("_", [], []);
        return new DomainEvolution(TestCatalogs.Core, empty).ApplyAndAnalyze(changes);
    }

    private static List<string> Messages(EvolutionResult result) =>
        result.Analysis.Diagnostics.Select(d => d.Message).ToList();

    [Test]
    public async Task InvokeArguments_DifferentValuesAtEqualEnvironments_AreNotShared() {
        // Small and Big call SetTotal from the same (empty) caller environment, so a key built from the caller's
        // parameters gives both the same entry and Big reuses Small's Total = 1. The callee's argument values are
        // part of its entry state: Big's 100 is outside Total's range and must be reported.
        var result = Parse("""
            domain Test
            Account: entity {
              Total: Number range(0, 50)
              SetTotal: action (v: Number) { assign Total to v }
              Small: action { invoke SetTotal(v: 1) }
              Big: action { invoke SetTotal(v: 100) }
            }
            """);

        var messages = Messages(result);
        await Assert.That(messages.Any(m => m.Contains("Big") && m.Contains("SetTotal") && m.Contains("50"))).IsTrue();
        await Assert.That(messages.Any(m => m.Contains("Small") && m.Contains("SetTotal"))).IsFalse();
    }

    [Test]
    public async Task Replay_DoesNotLeakCalleeGuardNarrowing_IdenticalCallersAgree() {
        // Check requires Balance >= 10 but only assigns Touched. The guard narrowing stays in Check: both callers
        // keep Balance's declared 0..100, so PayA and PayB both subtract 10 from a value that can be below 10. When
        // PayB replays PayA's cached walk, the callee's whole post-state would narrow the caller to 10..100 and hide
        // the identical violation.
        var result = Parse("""
            domain Test
            Account: entity {
              Balance: Number range(0, 100)
              Touched: Boolean
              HasTen: policy { Balance >= 10 }
              Check: action require HasTen { assign Touched to true }
              PayA: action {
                invoke Check
                assign Balance to Balance - 10
              }
              PayB: action {
                invoke Check
                assign Balance to Balance - 10
              }
            }
            """);

        var balanceWarnings = Messages(result)
            .Where(m => m.Contains("Balance") && m.Contains("range(0, 100)"))
            .ToList();
        await Assert.That(balanceWarnings.Count).IsEqualTo(2);
    }
}