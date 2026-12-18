using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>F22: VmHeapComparison DateTime/DateOnly/Guid ordering and mixed-type fail-loud.</summary>
public class VmHeapComparisonTests {
    [Test]
    public async Task LessThan_DateTime_UsesHeapComparison() {
        var node = new LessThan(
            new Constant(new DateTime(2020, 1, 1)),
            new Constant(new DateTime(2021, 1, 1)));
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));
        await Assert.That(exec.GetValue<long>()).IsEqualTo(1L);
    }

    [Test]
    public async Task Equal_Guid_UsesHeapComparison() {
        var g = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Equal(new Constant(g), new Constant(g))));
        await Assert.That(exec.GetValue<long>()).IsEqualTo(1L);
    }

    [Test]
    public async Task LessThan_DateOnly_UsesHeapComparison() {
        var node = new LessThan(
            new Constant(new DateOnly(2026, 1, 1)),
            new Constant(new DateOnly(2026, 6, 1)));
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));
        await Assert.That(exec.GetValue<long>()).IsEqualTo(1L);
    }

    [Test]
    public async Task LessThan_MixedRuntimeTypes_FailsLoud() {
        // When analysis allows, runtime VmHeapComparison throws; mixed DateOnly/string rejected at compile.
        await Assert.That(() => CSharpInterpreter.Compile(
            new LessThan(new Constant(new DateOnly(2026, 1, 1)), new Constant("x"))
        )).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Compare_BothNull_ReturnsZero() {
        await Assert.That(VmHeapComparison.Compare(null, null)).IsEqualTo(0);
    }

    [Test]
    public async Task Compare_LeftNull_OrdersBeforeNonNull() {
        await Assert.That(VmHeapComparison.Compare(null, "x")).IsEqualTo(-1);
    }

    [Test]
    public async Task Compare_RightNull_OrdersAfterNonNull() {
        await Assert.That(VmHeapComparison.Compare("x", null)).IsEqualTo(1);
    }

    [Test]
    public async Task Compare_MixedRuntimeTypes_Throws() {
        await Assert.That(() => VmHeapComparison.Compare("x", 1)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Compare_SameTypeWithoutOrdering_Throws() {
        await Assert.That(() => VmHeapComparison.Compare(new object(), new object())).Throws<InvalidOperationException>();
    }
}