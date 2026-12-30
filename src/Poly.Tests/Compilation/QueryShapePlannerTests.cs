using Poly.Extensions.Product;

namespace Poly.Tests.Compilation;

/// <summary>
/// Adaptive single-versus-split query thresholds (#1717): one collection branch never splits,
/// two unbounded branches split, tiny bounded branches stay one statement, and a larger fan-out,
/// join depth or column width pushes the same branches to AsSplitQuery.
/// </summary>
public sealed class QueryShapePlannerTests {
    [Test]
    public async Task ZeroOrOneCollectionBranch_StaysSingleEvenWhenUnboundedAndWide() {
        await Assert.That(QueryShapePlanner.ShouldSplit(0, [], 10, 10_000)).IsFalse();
        await Assert.That(QueryShapePlanner.ShouldSplit(1, [null], 10, 10_000)).IsFalse();
        await Assert.That(QueryShapePlanner.ShouldSplit(1, [100], 10, 10_000)).IsFalse();
    }

    [Test]
    public async Task TwoUnboundedBranches_UseSplitQuery() {
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [null, null], 1, 1)).IsTrue();
        await Assert.That(QueryShapePlanner.ShouldSplit(3, [null, null, 1], 1, 1)).IsTrue();
    }

    [Test]
    public async Task TwoBoundedTinyBranches_StaySingle() {
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [1, 1], 1, 1)).IsFalse();
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [1, 1], 1, 16)).IsFalse();
        // Exactly at every threshold stays single: 4 * 4 = 16 fan-out, 16 rows, 16 * 32 = 512 column values.
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [4, 4], 1, 32)).IsFalse();
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [2, 8], 1, 8)).IsFalse();
    }

    [Test]
    public async Task LargerBoundWideOrDeepBranches_UseSplitQuery() {
        // Fan-out 20 > MaxSingleQueryFanOut (16).
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [4, 5], 1, 1)).IsTrue();
        // Join depth 2 with fan-out 64 gives 128 rows > MaxSingleQueryRows (64).
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [8, 8], 2, 8)).IsTrue();
        // Width 129 on 4 rows gives 516 column values > MaxSingleQueryColumnValues (512).
        await Assert.That(QueryShapePlanner.ShouldSplit(2, [2, 2], 1, 129)).IsTrue();
    }

}
