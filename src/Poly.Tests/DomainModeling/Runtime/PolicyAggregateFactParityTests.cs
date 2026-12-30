using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// Wave 4: a fallible named policy (checked count arithmetic) and an emptiness test an action requires are read as
/// aggregate facts and lowered inline in the action's facts method. The simulator and the printed C# run that one
/// body and refuse alike: <c>FailureKind.Arithmetic</c> with the policy as Guard at the action's path on overflow (the
/// failure the policy's result method propagates), <c>FailureKind.Policy</c> when the predicate is false.
/// </summary>
public sealed class PolicyAggregateFactParityTests {
    private const string Accounting = """
        domain Accounting
        ProjectionResult: entity {
          success: Boolean default(false)
          catalogColumns: Number default(0)
          adjustment: Number default(0)
          mappingRows: many MappingRow
          excludedRows: many ExcludedRow
          ColumnAccounting: policy {
            not success
            or (count mappingRows where emitsColumn == true) + (count excludedRows where factPresent == true) + adjustment == catalogColumns
          }
          NoSilentRows: policy { count mappingRows where emitsColumn == false == 0 }
          AddMappingRow: action (emitsColumnValue: Boolean) -> MappingRow {
            create in mappingRows { emitsColumn: emitsColumnValue }
          }
          Review: action ()
            require success
            require ColumnAccounting
            require NoSilentRows
            require count mappingRows where emitsColumn == false == 0
          {
            assign catalogColumns to catalogColumns
          }
        }
        MappingRow: entity {
          emitsColumn: Boolean default(false)
          result: ProjectionResult
        }
        ExcludedRow: entity {
          factPresent: Boolean default(false)
          result: ProjectionResult
        }
        """;

    [Test]
    public async Task Review_FactsMethod_InlinesTheFalliblePolicy_AndTakesEachDistinctAggregateOnce() {
        var source = PrintedModule.Source(Accounting);
        var start = source.IndexOf("__ReviewWithFacts(", StringComparison.Ordinal);
        await Assert.That(start).IsGreaterThanOrEqualTo(0);
        var wrapper = source[source.LastIndexOf('\n', start)..source.IndexOf('\n', start)];
        await Assert.That(wrapper).Contains("this.__CountMappingRows");
        var factsStart = source.IndexOf("DomainResult __ReviewWithFacts(", StringComparison.Ordinal);
        var facts = source[factsStart..source.IndexOf("\n    }\n", factsStart, StringComparison.Ordinal)];
        await Assert.That(facts).Contains("__ReviewWithFacts(ProjectionResultReviewFacts facts)");
        await Assert.That(facts).Contains("facts.MappingRowsEmitsColumnCount");
        await Assert.That(facts).Contains("facts.ExcludedRowsFactPresentCount");
        await Assert.That(facts).Contains("facts.NoMappingRowsEmitsColumn");
        await Assert.That(facts).DoesNotContain("__ResultOfColumnAccounting");
        await Assert.That(facts).DoesNotContain("this.MappingRows");
        await Assert.That(facts).Contains(
            "DomainFailure.Arithmetic(\"integer overflow in addition\", \"ProjectionResult.Review\", \"ColumnAccounting\", \"Accounting.ProjectionResult.Review.ColumnAccounting.Arithmetic\")");
    }

    [Test]
    public async Task Review_OverflowingAccountingPolicy_FailsAsArithmeticOnBothHosts() {
        var outcomes = await ParityScenario.FromDsl(Accounting, "PolicyFactsOverflow").AssertAgree(side => {
            side.Create("ProjectionResult", ("success", true), ("adjustment", long.MaxValue));
            side.Invoke("AddMappingRow", ("emitsColumnValue", true));
            side.Invoke("Review");
        });

        var review = outcomes[2];
        await Assert.That(review.Success).IsFalse();
        await Assert.That(review.FailureKind).IsEqualTo("Arithmetic");
        await Assert.That(review.FailurePath).IsEqualTo("ProjectionResult.Review");
        await Assert.That(review.FailureGuard).IsEqualTo("ColumnAccounting");
    }

    [Test]
    public async Task Review_UnaccountedRows_IsRefusedByThePolicyOnBothHosts() {
        var outcomes = await ParityScenario.FromDsl(Accounting, "PolicyFactsUnaccounted").AssertAgree(side => {
            side.Create("ProjectionResult", ("success", true), ("catalogColumns", 2L));
            side.Invoke("AddMappingRow", ("emitsColumnValue", true));
            side.Invoke("Review");
            side.EvaluatePolicy("ColumnAccounting");
        });

        await Assert.That(outcomes[2].Success).IsFalse();
        await Assert.That(outcomes[2].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[2].FailureGuard).IsEqualTo("ColumnAccounting");
        await Assert.That(outcomes[3].State["ColumnAccounting"]).IsEqualTo("False");
    }

    [Test]
    public async Task Review_SilentRow_IsRefusedByTheEmptinessPolicyOnBothHosts() {
        var outcomes = await ParityScenario.FromDsl(Accounting, "PolicyFactsSilentRow").AssertAgree(side => {
            side.Create("ProjectionResult", ("success", true), ("catalogColumns", 1L));
            side.Invoke("AddMappingRow", ("emitsColumnValue", true));
            side.Invoke("AddMappingRow", ("emitsColumnValue", false));
            side.Invoke("Review");
        });

        await Assert.That(outcomes[3].Success).IsFalse();
        await Assert.That(outcomes[3].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[3].FailureGuard).IsEqualTo("NoSilentRows");
    }

    [Test]
    public async Task Review_AccountedRows_SucceedsOnBothHosts() {
        var outcomes = await ParityScenario.FromDsl(Accounting, "PolicyFactsAccounted").AssertAgree(side => {
            side.Create("ProjectionResult", ("success", true), ("catalogColumns", 1L));
            side.Invoke("AddMappingRow", ("emitsColumnValue", true));
            side.Invoke("Review");
        });

        await Assert.That(outcomes[2].Success).IsTrue();
    }
}
