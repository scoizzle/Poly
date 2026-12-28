using System.Globalization;

using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #624: domain Number (<c>long</c>) and Decimal <c>+ - *</c> and unary <c>-</c> fail closed on
/// overflow, returning the same typed <c>FailureKind.Arithmetic</c> on the simulator and the printed
/// C#, with the action's element path and the action scope rolled back. Decimal unary minus of
/// <c>decimal.MinValue</c> is representable and succeeds. A match arm's arithmetic guard is lazy:
/// an untaken arm never fires it.
/// </summary>
public class ArithmeticOverflowParityTests {
    private const string Dsl = """
        domain Overflow
        Acc: entity {
          Amt: Number
          Big: Number
          Rate: Decimal
          Second: Decimal
          Before: Number
          Out: Number
          OutDec: Decimal
          Inc: action {
            assign Before to 99
            assign Out to Amt + 1
          }
          Dbl: action {
            assign Before to 99
            assign Out to Big * 2
          }
          Mix: action {
            assign Before to 99
            assign OutDec to Rate * Big
          }
          AddBoth: action {
            assign Before to 99
            assign Out to Amt + Big
          }
          SubBoth: action {
            assign Before to 99
            assign Out to Amt - Big
          }
          MulBoth: action {
            assign Before to 99
            assign Out to Amt * Big
          }
          Neg: action {
            assign Before to 99
            assign Out to -Amt
          }
          DecAdd: action {
            assign Before to 99
            assign OutDec to Rate + Second
          }
          DecSub: action {
            assign Before to 99
            assign OutDec to Rate - Second
          }
          DecMul: action {
            assign Before to 99
            assign OutDec to Rate * Second
          }
          DecNeg: action {
            assign Before to 99
            assign OutDec to -Rate
          }
          MatchArm: action {
            assign Before to 99
            assign Out to match { Amt > 0 -> 5, else -> Big * 2 }
          }
          MatchDec: action {
            assign Before to 99
            assign OutDec to match { Amt > 0 -> 1.5, else -> Rate * Second }
          }
        }
        """;

    private const string ConstantDsl = """
        domain OverflowConst
        Acc: entity {
          Before: Number
          Out: Number
          OutDec: Decimal
          NumberOverflow: action {
            assign Before to 99
            assign Out to 9223372036854775807 + 1
          }
          DecimalOverflow: action {
            assign Before to 99
            assign OutDec to 79228162514264337593543950335 * 2
          }
          NumberSafe: action {
            assign Before to 99
            assign Out to 1 + 2
          }
          DecimalSafe: action {
            assign Before to 99
            assign OutDec to 1.5 * 2
          }
        }
        """;

    private static void Create(ParitySide side, long amt = 1, long big = 2,
        decimal rate = 2m, decimal second = 3m) =>
        side.Create("Acc",
            ("Amt", amt), ("Big", big), ("Rate", rate), ("Second", second),
            ("Before", 1L), ("Out", 0L), ("OutDec", 0m));

    private static async Task AssertRolledBack(ParityOutcome outcome) {
        await Assert.That(outcome.State["Before"]).IsEqualTo("1");
        await Assert.That(outcome.State["Out"]).IsEqualTo("0");
        await Assert.That(decimal.Parse(outcome.State["OutDec"]!, CultureInfo.InvariantCulture)).IsEqualTo(0m);
    }

    private static async Task AssertFailure(ParityOutcome outcome, string path) {
        await Assert.That(outcome.Success).IsFalse();
        await Assert.That(outcome.ExceptionType).IsNull();
        await Assert.That(outcome.FailureKind).IsEqualTo("Arithmetic");
        await Assert.That(outcome.FailurePath).IsEqualTo(path);
    }

    [Test]
    public async Task Issue624Repro_IncDblMix_FailArithmeticWithPathAndRollback() {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityArithmeticOverflow624").AssertAgree(side => {
            Create(side, amt: long.MaxValue, big: 4611686018427387905L,
                rate: decimal.MaxValue, second: 1m);
            side.Invoke("Inc");
            side.Invoke("Dbl");
            side.Invoke("Mix");
        });

        foreach (var (outcome, action) in outcomes.Skip(1).Zip(["Inc", "Dbl", "Mix"])) {
            await AssertFailure(outcome, "Acc." + action);
            await Assert.That(outcome.State["Before"]).IsEqualTo("1");
            await Assert.That(long.Parse(outcome.State["Amt"]!, CultureInfo.InvariantCulture)).IsEqualTo(long.MaxValue);
            await Assert.That(long.Parse(outcome.State["Big"]!, CultureInfo.InvariantCulture)).IsEqualTo(4611686018427387905L);
            await Assert.That(decimal.Parse(outcome.State["Rate"]!, CultureInfo.InvariantCulture)).IsEqualTo(decimal.MaxValue);
            await Assert.That(outcome.State["Out"]).IsEqualTo("0");
            await Assert.That(decimal.Parse(outcome.State["OutDec"]!, CultureInfo.InvariantCulture)).IsEqualTo(0m);
        }
    }

    [Test]
    [Arguments("AddBoth", long.MaxValue, 1L)]
    [Arguments("AddBoth", long.MinValue, -1L)]
    [Arguments("SubBoth", long.MinValue, 1L)]
    [Arguments("SubBoth", long.MaxValue, -1L)]
    [Arguments("MulBoth", long.MinValue, -1L)]
    [Arguments("MulBoth", long.MaxValue, 2L)]
    [Arguments("Neg", long.MinValue, 0L)]
    public async Task NumberEdges_FailArithmeticWithPathAndRollback(string action, long amt, long big) {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityArithmeticOverflowNumber" + action)
            .AssertAgree(side => {
                Create(side, amt: amt, big: big);
                side.Invoke(action);
            });
        var outcome = outcomes[^1];
        await AssertFailure(outcome, "Acc." + action);
        await AssertRolledBack(outcome);
    }

    [Test]
    [Arguments("DecAdd")]
    [Arguments("DecSub")]
    [Arguments("DecMul")]
    [Arguments("Mix")]
    public async Task DecimalEdges_FailArithmeticWithPathAndRollback(string action) {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityArithmeticOverflowDecimal" + action)
            .AssertAgree(side => {
                if (action == "DecAdd" || action == "DecMul")
                    Create(side, rate: decimal.MaxValue, second: action == "DecMul" ? 2m : 1m, big: long.MaxValue);
                else if (action == "DecSub")
                    Create(side, rate: decimal.MinValue, second: 1m);
                else
                    Create(side, rate: decimal.MaxValue, big: long.MaxValue);
                side.Invoke(action);
            });
        var outcome = outcomes[^1];
        await AssertFailure(outcome, "Acc." + action);
        await AssertRolledBack(outcome);
    }

    [Test]
    public async Task DecimalNegateOfMinValue_SucceedsWithMaxValueOnBothHosts() {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityArithmeticOverflowDecimalNegate")
            .AssertAgree(side => {
                Create(side, rate: decimal.MinValue);
                side.Invoke("DecNeg");
            });
        var outcome = outcomes[^1];
        await Assert.That(outcome.Success).IsTrue()
            .Because($"{outcome.ExceptionType} {outcome.Message}");
        await Assert.That(outcome.State["Before"]).IsEqualTo("99");
        await Assert.That(decimal.Parse(outcome.State["OutDec"]!, CultureInfo.InvariantCulture))
            .IsEqualTo(decimal.MaxValue);
    }

    [Test]
    public async Task NonOverflowingNumberAndDecimal_SucceedWithExpectedValuesOnBothHosts() {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityArithmeticOverflowSafe").AssertAgree(side => {
            Create(side, amt: 8, big: 3, rate: 2.5m, second: 4m);
            side.Invoke("AddBoth");
            side.Invoke("SubBoth");
            side.Invoke("MulBoth");
            side.Invoke("Neg");
            side.Invoke("DecAdd");
            side.Invoke("DecSub");
            side.Invoke("DecMul");
            side.Invoke("DecNeg");
            side.Invoke("Mix");
        });

        for (var i = 1; i < outcomes.Count; i++) {
            var outcome = outcomes[i];
            await Assert.That(outcome.Success).IsTrue()
                .Because($"{outcome.Step}: {outcome.ExceptionType} {outcome.Message}");
            await Assert.That(outcome.State["Before"]).IsEqualTo("99");
        }
        // AddBoth, SubBoth, MulBoth, Neg write Out.
        await Assert.That(outcomes[1].State["Out"]).IsEqualTo("11");
        await Assert.That(outcomes[2].State["Out"]).IsEqualTo("5");
        await Assert.That(outcomes[3].State["Out"]).IsEqualTo("24");
        await Assert.That(outcomes[4].State["Out"]).IsEqualTo("-8");
        // DecAdd, DecSub, DecMul, DecNeg, Mix write OutDec.
        await Assert.That(decimal.Parse(outcomes[5].State["OutDec"]!, CultureInfo.InvariantCulture)).IsEqualTo(6.5m);
        await Assert.That(decimal.Parse(outcomes[6].State["OutDec"]!, CultureInfo.InvariantCulture)).IsEqualTo(-1.5m);
        await Assert.That(decimal.Parse(outcomes[7].State["OutDec"]!, CultureInfo.InvariantCulture)).IsEqualTo(10m);
        await Assert.That(decimal.Parse(outcomes[8].State["OutDec"]!, CultureInfo.InvariantCulture)).IsEqualTo(-2.5m);
        await Assert.That(decimal.Parse(outcomes[9].State["OutDec"]!, CultureInfo.InvariantCulture)).IsEqualTo(7.5m);
    }

    [Test]
    public async Task MatchArm_ArithmeticGuardRunsOnlyWhenArmIsTaken() {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityArithmeticOverflowMatchArm").AssertAgree(side => {
            Create(side, amt: 1, big: long.MaxValue, rate: decimal.MaxValue, second: 2m);
            side.Invoke("MatchArm");
            side.Invoke("MatchDec");
            side.Create("Acc",
                ("Amt", 0L), ("Big", long.MaxValue), ("Rate", decimal.MaxValue), ("Second", 2m),
                ("Before", 1L), ("Out", 0L), ("OutDec", 0m));
            side.Invoke("MatchArm");
            side.Invoke("MatchDec");
        });

        await Assert.That(outcomes[1].Success).IsTrue()
            .Because($"{outcomes[1].ExceptionType} {outcomes[1].Message}");
        await Assert.That(outcomes[1].State["Out"]).IsEqualTo("5");
        await Assert.That(outcomes[1].State["Before"]).IsEqualTo("99");
        await Assert.That(outcomes[2].Success).IsTrue()
            .Because($"{outcomes[2].ExceptionType} {outcomes[2].Message}");
        await Assert.That(decimal.Parse(outcomes[2].State["OutDec"]!, CultureInfo.InvariantCulture)).IsEqualTo(1.5m);
        await Assert.That(outcomes[2].State["Before"]).IsEqualTo("99");
        await AssertFailure(outcomes[4], "Acc.MatchArm");
        await AssertRolledBack(outcomes[4]);
        await AssertFailure(outcomes[5], "Acc.MatchDec");
        await AssertRolledBack(outcomes[5]);
    }

    /// <summary>#1549: a public bool policy predicate has no result channel, so arithmetic overflow answers
    /// <c>false</c> (the predicate is not satisfied) on both hosts instead of throwing out of the method.</summary>
    [Test]
    public async Task PolicyPredicate_OverflowAnswersFalseOnBothHosts() {
        const string dsl = """
            domain OverflowPolicy
            Acc: entity {
              Amt: Number
              Rate: Decimal
              Second: Decimal
              PositiveNumber: policy { -Amt > 0 }
              PositiveDecimal: policy { Rate + Second > 0 }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "ParityArithmeticOverflowPolicy")
            .AssertAgree(side => {
                side.Create("Acc", ("Amt", long.MinValue), ("Rate", decimal.MaxValue), ("Second", 1m));
                side.EvaluatePolicy("PositiveNumber");
                side.EvaluatePolicy("PositiveDecimal");
            });
        await Assert.That(outcomes[1].Success).IsTrue();
        await Assert.That(outcomes[1].ExceptionType).IsNull();
        await Assert.That(outcomes[1].State["PositiveNumber"]).IsEqualTo("False");
        await Assert.That(outcomes[2].Success).IsTrue();
        await Assert.That(outcomes[2].ExceptionType).IsNull();
        await Assert.That(outcomes[2].State["PositiveDecimal"]).IsEqualTo("False");
    }

    /// <summary>#1549: arithmetic overflow inside an inline <c>require</c> guard uses the same result channel as
    /// an effect: <c>FailureKind.Arithmetic</c>, the action path, and the authored guard text in <c>Guard</c>,
    /// without throwing or applying the body. Both Number and Decimal overflow, and a guard division by zero
    /// follows the same channel.</summary>
    [Test]
    public async Task InlineGuardArithmeticOverflow_ReturnsArithmeticFailureWithGuardTextOnBothHosts() {
        const string dsl = """
            domain OverflowGuard
            Ledger: entity {
              Total: Number default(0)
              Limit: Number default(10)
              Rate: Decimal default(0)
              Extra: Decimal default(1)
              Before: Number default(0)
              Guarded: action (quantity: Number) require Total + quantity <= Limit {
                assign Before to 99
                assign Total to Total + quantity
              }
              DecimalGuarded: action (extra: Decimal) require Rate + extra > 0 {
                assign Before to 99
                assign Extra to extra
              }
              DivGuarded: action (divisor: Number) require 100 / divisor > 0 {
                assign Before to 99
              }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "ParityArithmeticOverflowGuard")
            .AssertAgree(side => {
                side.Create("Ledger",
                    ("Total", long.MaxValue - 1), ("Limit", 10L), ("Rate", decimal.MaxValue),
                    ("Extra", 1m), ("Before", 1L));
                side.Invoke("Guarded", ("quantity", 5L));
                side.Invoke("DecimalGuarded", ("extra", 1m));
                side.Invoke("DivGuarded", ("divisor", 0L));
            });
        var guard = outcomes[1];
        await Assert.That(guard.Success).IsFalse();
        await Assert.That(guard.ExceptionType).IsNull();
        await Assert.That(guard.FailureKind).IsEqualTo("Arithmetic");
        await Assert.That(guard.FailurePath).IsEqualTo("Ledger.Guarded");
        await Assert.That(guard.FailureGuard).Contains("Total + quantity");
        await Assert.That(guard.State["Before"]).IsEqualTo("1");

        var decimalGuard = outcomes[2];
        await Assert.That(decimalGuard.ExceptionType).IsNull();
        await Assert.That(decimalGuard.FailureKind).IsEqualTo("Arithmetic");
        await Assert.That(decimalGuard.FailurePath).IsEqualTo("Ledger.DecimalGuarded");
        await Assert.That(decimalGuard.FailureGuard).Contains("Rate + extra");
        await Assert.That(decimalGuard.State["Before"]).IsEqualTo("1");

        var divideGuard = outcomes[3];
        await Assert.That(divideGuard.ExceptionType).IsNull();
        await Assert.That(divideGuard.FailureKind).IsEqualTo("Arithmetic");
        await Assert.That(divideGuard.FailurePath).IsEqualTo("Ledger.DivGuarded");
        await Assert.That(divideGuard.FailureGuard).Contains("100 / divisor");
    }

    /// <summary>#1549: a named bool policy used as an action guard fails closed when its own arithmetic
    /// overflows: the action returns a <c>Policy</c> failure naming the policy, with no exception and no
    /// body effects applied, on both hosts.</summary>
    [Test]
    public async Task PolicyUsedAsGuard_OverflowRefusesActionWithoutThrowingOnBothHosts() {
        const string dsl = """
            domain OverflowPolicyGuard
            Ledger: entity {
              Limit: Number default(10)
              Before: Number default(0)
              HasHeadroom: policy { Limit + 1 > 0 }
              OverLimit: policy { Limit + 1 > 100 }
              Bump: action require HasHeadroom {
                assign Before to 99
              }
              BumpUnlessOver: action require not OverLimit {
                assign Before to 99
              }
              GuardExpression: action require Before == 0 or not OverLimit {
                assign Before to 99
              }
            }
            """;
        var outcomes = await ParityScenario.FromDsl(dsl, "ParityArithmeticOverflowPolicyGuard")
            .AssertAgree(side => {
                side.Create("Ledger", ("Limit", long.MaxValue), ("Before", 1L));
                side.Invoke("Bump");
                side.Invoke("BumpUnlessOver");
                side.Invoke("GuardExpression");
            });
        var outcome = outcomes[1];
        await Assert.That(outcome.Success).IsFalse();
        await Assert.That(outcome.ExceptionType).IsNull();
        await Assert.That(outcome.FailureKind).IsEqualTo("Arithmetic");
        await Assert.That(outcome.FailurePath).IsEqualTo("Ledger.Bump");
        await Assert.That(outcome.FailureGuard).IsEqualTo("HasHeadroom");
        await Assert.That(outcome.State["Before"]).IsEqualTo("1");

        var negated = outcomes[2];
        await Assert.That(negated.Success).IsFalse()
            .Because("an overflowing negated policy must fail closed, not turn into allowed");
        await Assert.That(negated.ExceptionType).IsNull();
        await Assert.That(negated.FailureKind).IsEqualTo("Arithmetic");
        await Assert.That(negated.FailurePath).IsEqualTo("Ledger.BumpUnlessOver");
        await Assert.That(negated.FailureGuard).IsEqualTo("OverLimit");
        await Assert.That(negated.State["Before"]).IsEqualTo("1");

        var expression = outcomes[3];
        await Assert.That(expression.Success).IsFalse();
        await Assert.That(expression.ExceptionType).IsNull();
        await Assert.That(expression.FailureKind).IsEqualTo("Arithmetic");
        await Assert.That(expression.FailurePath).IsEqualTo("Ledger.GuardExpression");
        await Assert.That(expression.FailureGuard).Contains("OverLimit");
        await Assert.That(expression.State["Before"]).IsEqualTo("1");
    }

    [Test]
    public async Task OverflowingConstantExpressions_FailArithmeticAtRuntime_AndSafeConstantsSucceed() {
        var outcomes = await ParityScenario.FromDsl(ConstantDsl, "ParityArithmeticOverflowConstant").AssertAgree(side => {
            side.Create("Acc", ("Before", 1L), ("Out", 0L), ("OutDec", 0m));
            side.Invoke("NumberOverflow");
            side.Invoke("DecimalOverflow");
            side.Invoke("NumberSafe");
            side.Invoke("DecimalSafe");
        });

        await AssertFailure(outcomes[1], "Acc.NumberOverflow");
        await AssertRolledBack(outcomes[1]);
        await AssertFailure(outcomes[2], "Acc.DecimalOverflow");
        await AssertRolledBack(outcomes[2]);
        await Assert.That(outcomes[3].Success).IsTrue()
            .Because($"{outcomes[3].ExceptionType} {outcomes[3].Message}");
        await Assert.That(outcomes[3].State["Out"]).IsEqualTo("3");
        await Assert.That(outcomes[4].Success).IsTrue()
            .Because($"{outcomes[4].ExceptionType} {outcomes[4].Message}");
        await Assert.That(decimal.Parse(outcomes[4].State["OutDec"]!, CultureInfo.InvariantCulture)).IsEqualTo(3m);
    }

    [Test]
    public async Task BoundedPropertyOperands_ElideUnreachableOverflowLadder_UnboundedKeepsGuard() {
        var (domain, analysis) = EvolvedDomain.FromDsl("""
            domain BoundedMath
            Box: entity {
              Width: Number range(0, 1000)
              Height: Number range(0, 1000)
              Area: Number
              Divisor: Number range(1, 10)
              Bounded: action { assign Width to Width + Height }
              Multiply: action { assign Area to Width * Height }
              Cut: action { assign Area to Width / Divisor }
              Unbounded: action (extra: Number) { assign Width to Width + extra }
            }
            """);
        var source = new CSharpGenerator().Generate(
            DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        var bounded = ExportedCSharp.ExtractMethod(source, "internal DomainResult Bounded(");
        var multiply = ExportedCSharp.ExtractMethod(source, "internal DomainResult Multiply(");
        var cut = ExportedCSharp.ExtractMethod(source, "internal DomainResult Cut(");
        var unbounded = ExportedCSharp.ExtractMethod(source, "internal DomainResult Unbounded(");

        await Assert.That(bounded).DoesNotContain("ArithmeticOverflow");
        await Assert.That(bounded).Contains("this.Width + this.Height");
        await Assert.That(multiply).DoesNotContain("ArithmeticOverflow");
        await Assert.That(multiply).Contains("this.Width * this.Height");
        await Assert.That(cut).DoesNotContain("ArithmeticOverflow");
        await Assert.That(cut).DoesNotContain("Failure");
        await Assert.That(cut).Contains("this.Width / this.Divisor");
        await Assert.That(unbounded).Contains("ArithmeticOverflow.AddOverflows(");
    }
}
