using System.Globalization;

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

    [Test]
    public async Task PolicyWithNoResultChannel_ThrowsOverflowExceptionOnBothHosts() {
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
        var outcomes = await ParityScenario.FromDsl(dsl, "ParityArithmeticOverflowPolicy",
                recordedExceptions: ["OverflowException"])
            .AssertAgree(side => {
                side.Create("Acc", ("Amt", long.MinValue), ("Rate", decimal.MaxValue), ("Second", 1m));
                side.EvaluatePolicy("PositiveNumber");
                side.EvaluatePolicy("PositiveDecimal");
            });
        await Assert.That(outcomes[1].Success).IsFalse();
        await Assert.That(outcomes[1].ExceptionType).IsEqualTo("OverflowException");
        await Assert.That(outcomes[2].Success).IsFalse();
        await Assert.That(outcomes[2].ExceptionType).IsEqualTo("OverflowException");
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
}
