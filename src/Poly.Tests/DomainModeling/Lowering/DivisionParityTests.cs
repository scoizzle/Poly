namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #502: numeric division and modulo by zero return the same typed
/// <c>FailureKind.Arithmetic</c> on the simulator and the printed C#, with the action's element
/// path and the action scope rolled back. A match arm's failure guard is lazy: an untaken arm
/// never fires it.
/// </summary>
public class DivisionParityTests {
    private const string Dsl = """
        domain DivZero
        Acct: entity {
          Q: Number
          Qty: Number
          Before: Number
          R: Number
          Dec: Decimal
          Part: Decimal
          Div: action {
            assign Before to 99
            assign R to 100 / Q
          }
          Mod: action {
            assign Before to 99
            assign R to 100 % Q
          }
          DecDiv: action {
            assign Before to 99
            assign Part to 10.5 / Dec
          }
          DecMod: action {
            assign Before to 99
            assign Part to 10.5 % Dec
          }
          MatchArm: action {
            assign Before to 99
            assign R to match { Qty == 0 -> 0, else -> 10 / Qty }
          }
          OverflowDiv: action {
            assign Before to 99
            assign R to Q / -1
          }
          OverflowMod: action {
            assign Before to 99
            assign R to Q % -1
          }
          Soft: action {
            assign R to 100 / Q
          }
        }
        """;

    private static void Create(ParitySide side, long q, long qty, decimal dec = 2.5m) =>
        side.Create("Acct", ("Q", q), ("Qty", qty), ("Before", 1L), ("R", 0L), ("Dec", dec), ("Part", 0m));

    [Test]
    [Arguments("Div")]
    [Arguments("Mod")]
    public async Task NumberZeroDivisor_FailsArithmeticWithPathAndRollback(string action) {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityDivZeroNumber" + action)
            .AssertAgree(side => {
                Create(side, q: 0, qty: 0);
                side.Invoke(action);
            });
        var outcome = outcomes[^1];
        await Assert.That(outcome.Success).IsFalse();
        await Assert.That(outcome.ExceptionType).IsNull();
        await Assert.That(outcome.FailureKind).IsEqualTo("Arithmetic");
        await Assert.That(outcome.FailurePath).IsEqualTo("Acct." + action);
        await Assert.That(outcome.State["Before"]).IsEqualTo("1");
        await Assert.That(outcome.State["R"]).IsEqualTo("0");
    }

    [Test]
    [Arguments("DecDiv")]
    [Arguments("DecMod")]
    public async Task DecimalZeroDivisor_FailsArithmeticWithPathAndRollback(string action) {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityDivZeroDecimal" + action)
            .AssertAgree(side => {
                Create(side, q: 1, qty: 0, dec: 0m);
                side.Invoke(action);
            });
        var outcome = outcomes[^1];
        await Assert.That(outcome.Success).IsFalse();
        await Assert.That(outcome.ExceptionType).IsNull();
        await Assert.That(outcome.FailureKind).IsEqualTo("Arithmetic");
        await Assert.That(outcome.FailurePath).IsEqualTo("Acct." + action);
        await Assert.That(outcome.State["Before"]).IsEqualTo("1");
        await Assert.That(outcome.State["Part"]).IsEqualTo("0");
    }

    [Test]
    [Arguments("OverflowDiv")]
    [Arguments("OverflowMod")]
    public async Task MinValueDividedByMinusOne_FailsArithmeticInsteadOfThrowing(string action) {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityDivOverflow" + action)
            .AssertAgree(side => {
                Create(side, q: long.MinValue, qty: 0);
                side.Invoke(action);
            });
        var outcome = outcomes[^1];
        await Assert.That(outcome.Success).IsFalse();
        await Assert.That(outcome.ExceptionType).IsNull();
        await Assert.That(outcome.FailureKind).IsEqualTo("Arithmetic");
        await Assert.That(outcome.FailurePath).IsEqualTo("Acct." + action);
        await Assert.That(outcome.State["Before"]).IsEqualTo("1");
    }

    [Test]
    public async Task NonzeroDivisor_StillSucceeds() {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityDivNonzero")
            .AssertAgree(side => {
                Create(side, q: 4, qty: 2);
                side.Invoke("Soft");
                side.Invoke("DecDiv");
            });
        await Assert.That(outcomes[1].Success).IsTrue();
        await Assert.That(outcomes[1].State["R"]).IsEqualTo("25");
        await Assert.That(outcomes[2].Success).IsTrue()
            .Because($"{outcomes[2].ExceptionType} {outcomes[2].Message}");
        await Assert.That(decimal.Parse(outcomes[2].State["Part"]!, System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(10.5m / 2.5m);
    }

    [Test]
    [Arguments(0L, "0")]
    [Arguments(2L, "5")]
    public async Task MatchArmGuard_RunsOnlyWhenTheArmIsTaken(long qty, string expected) {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityDivMatchArm" + qty)
            .AssertAgree(side => {
                Create(side, q: 1, qty: qty);
                side.Invoke("MatchArm");
            });
        var outcome = outcomes[^1];
        await Assert.That(outcome.Success).IsTrue()
            .Because($"{outcome.ExceptionType} {outcome.Message}");
        await Assert.That(outcome.State["R"]).IsEqualTo(expected);
        await Assert.That(outcome.State["Before"]).IsEqualTo("99");
    }

    /// <summary>#1549: a bool policy predicate has no result channel, so a guarded arithmetic failure
    /// (here division by zero) answers <c>false</c> on both hosts instead of throwing out of the method.</summary>
    [Test]
    public async Task PolicyPredicate_DivisionByZeroAnswersFalseOnBothHosts() {
        const string policyDsl = """
            domain DivPolicy
            Acct: entity {
              Q: Number
              Positive: policy { 100 / Q > 0 }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(policyDsl, "ParityDivPolicyZero")
            .AssertAgree(side => {
                side.Create("Acct", ("Q", 0L));
                side.EvaluatePolicy("Positive");
            });
        await Assert.That(outcomes[^1].Success).IsTrue();
        await Assert.That(outcomes[^1].ExceptionType).IsNull();
        await Assert.That(outcomes[^1].State["Positive"]).IsEqualTo("False");
    }

    [Test]
    public async Task ShortCircuitAndIfElse_GuardRunsOnlyOnTheTakenPath() {
        const string dsl = """
            domain DivPlacement
            Acct: entity {
              Q: Number
              R: Number
              ShortOr: action { if (Q == 0 or 100 / Q > 0) { assign R to 7 } }
              ShortAnd: action { if (Q != 0 and 100 / Q > 0) { assign R to 8 } }
              Branch: action { if (Q == 0) { assign R to 9 } else { assign R to 100 / Q } }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "ParityDivPlacementShortCircuit")
            .AssertAgree(side => {
                side.Create("Acct", ("Q", 0L), ("R", 0L));
                side.Invoke("ShortOr");
                side.Invoke("ShortAnd");
                side.Invoke("Branch");
                side.Create("Acct", ("Q", 2L), ("R", 0L));
                side.Invoke("ShortOr");
                side.Invoke("ShortAnd");
                side.Invoke("Branch");
            });
        await Assert.That(outcomes[1].Success).IsTrue().Because($"{outcomes[1].ExceptionType} {outcomes[1].Message}");
        await Assert.That(outcomes[1].State["R"]).IsEqualTo("7");
        await Assert.That(outcomes[2].Success).IsTrue().Because($"{outcomes[2].ExceptionType} {outcomes[2].Message}");
        await Assert.That(outcomes[2].State["R"]).IsEqualTo("7");
        await Assert.That(outcomes[3].Success).IsTrue().Because($"{outcomes[3].ExceptionType} {outcomes[3].Message}");
        await Assert.That(outcomes[3].State["R"]).IsEqualTo("9");
        await Assert.That(outcomes[5].Success).IsTrue().Because($"{outcomes[5].ExceptionType} {outcomes[5].Message}");
        await Assert.That(outcomes[5].State["R"]).IsEqualTo("7");
        await Assert.That(outcomes[6].Success).IsTrue().Because($"{outcomes[6].ExceptionType} {outcomes[6].Message}");
        await Assert.That(outcomes[6].State["R"]).IsEqualTo("8");
        await Assert.That(outcomes[7].Success).IsTrue().Because($"{outcomes[7].ExceptionType} {outcomes[7].Message}");
        await Assert.That(outcomes[7].State["R"]).IsEqualTo("50");
    }

    [Test]
    public async Task ForLoop_GuardInBodyRunsOnlyForAnIteration() {
        const string dsl = """
            domain DivLoop
            Kid: entity { N: Number }
            Acct: entity {
              Q: Number
              R: Number
              kids: many Kid
              Run: action { for k in kids { assign R to 100 / Q } }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "ParityDivLoopEmpty")
            .AssertAgree(side => {
                side.Create("Acct", ("Q", 0L), ("R", 0L));
                side.Invoke("Run");
            });
        await Assert.That(outcomes[^1].Success).IsTrue()
            .Because($"{outcomes[^1].ExceptionType} {outcomes[^1].Message}");
        await Assert.That(outcomes[^1].State["R"]).IsEqualTo("0");
    }

    const string DecimalOverflowDsl = """
        domain DecDivOverflow
        Acct: entity {
          Rate: Decimal
          Part: Decimal
          Before: Number
          Out: Decimal
          Div: action { assign Before to 99 assign Out to Rate / Part }
          ConstDiv: action { assign Before to 99 assign Out to 79228162514264337593543950335 / 0.5 }
          ConstSafe: action { assign Before to 99 assign Out to 10.5 / 1.5 }
        }
        """;

    /// <summary>
    /// Decimal division overflow fails closed with <c>FailureKind.Arithmetic</c>, the action's path
    /// and rollback on both hosts, never a raw <c>OverflowException</c>. A zero divisor still takes
    /// the zero guard first; a provably safe constant divisor needs no overflow guard.
    /// </summary>
    [Test]
    public async Task DecimalDivisionOverflow_FailsArithmeticWithPathAndRollback_OnBothHosts() {
        foreach (var action in new[] { "Div", "ConstDiv" }) {
            var outcomes = await ParityScenario.FromDsl(DecimalOverflowDsl, "ParityDecDivOverflow" + action)
                .AssertAgree(side => {
                    side.Create("Acct", ("Rate", decimal.MaxValue), ("Part", 0.5m),
                        ("Before", 1L), ("Out", 0m));
                    side.Invoke(action);
                });
            var outcome = outcomes[^1];
            await Assert.That(outcome.Success).IsFalse()
                .Because($"{action}: {outcome.ExceptionType} {outcome.Message}");
            await Assert.That(outcome.ExceptionType).IsNull();
            await Assert.That(outcome.FailureKind).IsEqualTo("Arithmetic");
            await Assert.That(outcome.FailurePath).IsEqualTo("Acct." + action);
            await Assert.That(outcome.State["Before"]).IsEqualTo("1");
            await Assert.That(decimal.Parse(outcome.State["Out"]!, System.Globalization.CultureInfo.InvariantCulture))
                .IsEqualTo(0m);
        }
    }

    [Test]
    public async Task DecimalDivisionNonzero_SafeTwin_Succeeds_OnBothHosts() {
        var outcomes = await ParityScenario.FromDsl(DecimalOverflowDsl, "ParityDecDivSafe")
            .AssertAgree(side => {
                side.Create("Acct", ("Rate", decimal.MaxValue), ("Part", 1.5m),
                    ("Before", 1L), ("Out", 0m));
                side.Invoke("Div");
                side.Create("Acct", ("Rate", 2m), ("Part", 1m), ("Before", 1L), ("Out", 0m));
                side.Invoke("ConstSafe");
            });
        var div = outcomes.First(o => o.Step == "invoke Div");
        await Assert.That(div.Success).IsTrue()
            .Because($"{div.ExceptionType} {div.Message}");
        await Assert.That(decimal.Parse(div.State["Out"]!, System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(decimal.MaxValue / 1.5m);
        var safe = outcomes.First(o => o.Step == "invoke ConstSafe");
        await Assert.That(safe.Success).IsTrue()
            .Because($"{safe.ExceptionType} {safe.Message}");
        await Assert.That(decimal.Parse(safe.State["Out"]!, System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(7m);
    }
}