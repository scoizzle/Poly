using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;
using Poly.Interpretation.Vm.Abi;
using Poly.Introspection;

namespace Poly.Tests.Interpretation.Vm.Abi;

/// <summary>
/// The value layer's cast invariants: one cast path decides from the type system and the
/// two forms; raw word/typed-slot bridges stay inside the value handle and codec.
/// Codec mismatch checks test internals: the fail-closed contract has no public surface that reaches every mismatched pair.
/// </summary>
public class ValueCastTests {
    private static AbiEmitter.Context Context() =>
        new() { Analysis = CSharpInterpreter.Analyze(new Constant(0)) };

    private static TOut Cast<TIn, TOut>(TIn value, bool @checked = false) {
        var ctx = Context();
        var input = Expression.Parameter(typeof(TIn), "value");
        var source = Value.WithForm(LocalType.Of(typeof(TIn)), Expression.Empty(), input, null);
        var emitted = source.CastTo(LocalType.Of(typeof(TOut)), @checked, ctx);
        var result = Nullable.GetUnderlyingType(typeof(TOut)) is not null
            ? emitted
            : LocalType.ReadStorageAs(emitted, emitted.Type, typeof(TOut), ctx.HeapLocal);
        var compiled = Expression.Lambda<Func<TIn, VmManagedObjectHeap?, TOut>>(
            result, input, ctx.HeapLocal).Compile();
        return compiled(value, null!);
    }

    [Test]
    public async Task Conversion_IdentityWideningAndNarrowing_KeepValue() {
        await Assert.That(Cast<int, int>(7)).IsEqualTo(7);
        await Assert.That(Cast<int, long>(7)).IsEqualTo(7L);
        await Assert.That(Cast<long, int>(7L)).IsEqualTo(7);
        await Assert.That(Cast<short, int>((short)7)).IsEqualTo(7);
        await Assert.That(Cast<uint, long>(7u)).IsEqualTo(7L);
        await Assert.That(Cast<decimal, long>(7m)).IsEqualTo(7L);
    }

    [Test]
    public async Task Conversion_NullableLiftAndUnwrap_KeepPresence() {
        await Assert.That(Cast<int, int?>(7)).IsEqualTo(7);
        await Assert.That(Cast<int, long?>(7)).IsEqualTo(7L);
        await Assert.That(Cast<int?, long?>(7)).IsEqualTo(7L);
        await Assert.That(Cast<int?, long?>(null)).IsNull();
        await Assert.That(Cast<int?, int?>(7)).IsEqualTo(7);
        await Assert.That(Cast<int?, int>(7)).IsEqualTo(7);
        await Assert.That(() => Cast<int?, int>(null))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Conversion_Unsupported_FailsClosedWithPosition() {
        var ctx = Context();
        var operand = new Constant(1.5m);
        var source = Value.WithForm(
            LocalType.Of(typeof(decimal)), Expression.Empty(), Expression.Constant(1.5m), null);
        var at = new TypeCast(operand, TypeReference.To<string>());
        var thrown = Assert.Throws<VmCompileRejectedException>(
            () => source.CastTo(LocalType.Of(typeof(string)), false, ctx, at));
        await Assert.That(thrown.At is TypeCast).IsTrue();
    }

    [Test]
    public async Task Conversion_FloatingToInteger_TruncatesTowardZero() {
        await Assert.That(Cast<double, int>(2.7)).IsEqualTo(2);
        await Assert.That(Cast<double, int>(2.5)).IsEqualTo(2);
        await Assert.That(Cast<double, int>(3.5)).IsEqualTo(3);
        await Assert.That(Cast<double, int>(-2.7)).IsEqualTo(-2);
        await Assert.That(Cast<float, int>(2.7f)).IsEqualTo(2);
        await Assert.That(Cast<decimal, int>(2.7m)).IsEqualTo(2);
    }

    [Test]
    public async Task Conversion_CheckedNumeric_OverflowThrows() {
        await Assert.That(() => Cast<double, int>(1e20, @checked: true))
            .Throws<OverflowException>();
        await Assert.That(() => Cast<decimal, int>(decimal.MaxValue, @checked: true))
            .Throws<OverflowException>();
        await Assert.That(() => Cast<long, int>(5_000_000_000L, @checked: true))
            .Throws<OverflowException>();
        await Assert.That(Cast<long, int>(5_000_000_000L)).IsEqualTo(unchecked((int)5_000_000_000L));
    }

    [Test]
    public async Task Conversion_NullableNumeric_PreservesNullAndTruncates() {
        await Assert.That(Cast<double?, int?>(2.7)).IsEqualTo(2);
        await Assert.That(Cast<double?, int?>(null)).IsNull();
        await Assert.That(Cast<float?, int?>(2.7f)).IsEqualTo(2);
        await Assert.That(Cast<float?, int?>(null)).IsNull();
        await Assert.That(Cast<decimal?, int?>(2.7m)).IsEqualTo(2);
        await Assert.That(Cast<decimal?, int?>(null)).IsNull();
        await Assert.That(Cast<decimal?, int>(2.7m)).IsEqualTo(2);
        await Assert.That(() => Cast<decimal?, int>(null))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Conversion_NativeCast_CheckedAndUnchecked() {
        await Assert.That(Cast<nint, long>((nint)7)).IsEqualTo(7L);
        await Assert.That(Cast<long, nint>(7L)).IsEqualTo((nint)7);
        await Assert.That(Cast<long, int>(5_000_000_000L))
            .IsEqualTo(unchecked((int)5_000_000_000L));
        await Assert.That(() => Cast<long, int>(5_000_000_000L, @checked: true))
            .Throws<OverflowException>();
    }

    [Test]
    public async Task ValueLayer_WordBridge_ReadsTypedSlotsAndWords() {
        var heap = Expression.Parameter(typeof(VmManagedObjectHeap), "heap");
        int IntFromWord = Expression.Lambda<Func<VmManagedObjectHeap, int>>(
            LocalType.ReadStorageAs(Expression.Constant(42L), typeof(long), typeof(int), heap), heap)
            .Compile()(null!);
        long WordFromIntSlot = Expression.Lambda<Func<VmManagedObjectHeap, long>>(
            LocalType.ReadStorageAs(Expression.Constant(7, typeof(int)), typeof(int), typeof(long), heap), heap)
            .Compile()(null!);
        double DoubleFromBits = Expression.Lambda<Func<VmManagedObjectHeap, double>>(
            LocalType.ReadStorageAs(Expression.Constant(BitConverter.DoubleToInt64Bits(1.5)), typeof(long), typeof(double), heap), heap)
            .Compile()(null!);
        await Assert.That(IntFromWord).IsEqualTo(42);
        await Assert.That(WordFromIntSlot).IsEqualTo(7L);
        await Assert.That(DoubleFromBits).IsEqualTo(1.5);
    }

    [Test]
    public async Task LocalType_ReadStorageAs_MismatchedPair_IsRejected() {
        var heap = Expression.Parameter(typeof(VmManagedObjectHeap), "heap");
        await Assert.That(() => LocalType.ReadStorageAs(
                Expression.Constant(7, typeof(int)), typeof(int), typeof(string), heap))
            .Throws<VmCompileRejectedException>();
    }

    [Test]
    public async Task ValueCast_EncodeTarget_LongWordForNonLong_IsRejected() =>
        await Assert.That(() => ValueCast.EncodeTarget(
                Expression.Constant(7L), LocalType.Of(typeof(int)), Context()))
            .Throws<VmCompileRejectedException>();

    [Test]
    public async Task LocalType_Numeric_UnrecognizedTarget_IsRejected() =>
        await Assert.That(() => LocalType.Numeric(Expression.Constant(7), typeof(decimal)))
            .Throws<VmCompileRejectedException>();

    [Test]
    public async Task LocalType_FromWord_BoxedValueHandleAsLong_IsRejected() {
        var heap = Expression.Parameter(typeof(VmManagedObjectHeap), "heap");
        await Assert.That(() => LocalType.Of(typeof(decimal)).FromWord(
                Expression.Constant(7L), typeof(long), heap))
            .Throws<VmCompileRejectedException>();
    }

    [Test]
    public async Task RingCodec_ReadNullable_MismatchedBoxedType_IsRejected() {
        using var store = new VmManagedObjectHeap();
        var handle = store.Allocate(7);
        await Assert.That(() => RingCodec.ReadNullable(store, handle, typeof(string)))
            .Throws<InvalidCastException>();
    }

}

/// <summary>VM + printed-C# cast probes for conversions owned by the value layer.</summary>
public class ValueCastVmTests {
    private static object? RunVm(string source) {
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0)
            throw new InvalidOperationException(string.Join("; ", errors.Select(d => d.Message)));
        var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
        var program = CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal);
        using var execution = CSharpInterpreter.Execute(program);
        return execution.Result.Value;
    }

    private static object? RunPrinted(string source) {
        var unit = CSharpLanguage.Read(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var printed = new CSharpWriter(analysis).Write(unit);
        var assembly = ExportedCSharp.CompileAndLoad(printed, "ValueCast" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        try { return method.Invoke(null, null); }
        catch (TargetInvocationException exception) { throw exception.InnerException!; }
    }

    private static async Task AssertBothSides(string source, long expected) {
        await Assert.That(Convert.ToInt64(RunPrinted(source))).IsEqualTo(expected).Because("printed C#");
        await Assert.That(Convert.ToInt64(RunVm(source))).IsEqualTo(expected).Because("VM");
    }

    private const string Program = """
        public class Ops
        {
            public Ops() { }
            public static long Run()
            {
                BODY
            }
        }
        """;

    private static string With(string body) => Program.Replace("BODY", body);

    [Test]
    public async Task NativeInt_CastFromIntAndBack_KeepsValue() =>
        await AssertBothSides(With("""
            System.IntPtr n = (System.IntPtr)7;
            return (long)n;
            """), 7);

    [Test]
    public async Task NativeInt_ExplicitLongCast_KeepsValue() =>
        await AssertBothSides(With("""
            long v = 7;
            System.IntPtr n = (System.IntPtr)v;
            return (long)n;
            """), 7);

    [Test]
    public async Task Decimal_DeclaredConversion_KeepsValue() =>
        await AssertBothSides(With("""
            decimal d = (decimal)7L;
            return (long)d;
            """), 7);

    [Test]
    public async Task NativeInt_UncheckedNarrowing_MatchesCSharp() =>
        await AssertBothSides(With("""
            long v = 5000000000L;
            return (long)(int)(System.IntPtr)v;
            """), unchecked((int)5_000_000_000L));

    [Test]
    public async Task Enum_ExplicitIntegralCasts_KeepValue() {
        await AssertBothSides(With("""
            var e = System.DayOfWeek.Friday;
            return (long)(int)e;
            """), 5);
        await AssertBothSides(With("""
            var d = (System.DayOfWeek)5;
            return (long)(int)d;
            """), 5);
    }

    [Test]
    public async Task Enum_ExplicitNumericCasts_KeepValue() {
        await AssertBothSides(With("""
            var e = System.DayOfWeek.Tuesday;
            double d = (double)e;
            return (int)d;
            """), 2);
        await AssertBothSides(With("""
            double d = 2.9;
            var e = (System.DayOfWeek)d;
            return (int)e;
            """), 2);
        await AssertBothSides(With("""
            var e = System.DayOfWeek.Tuesday;
            decimal m = (decimal)e;
            return (int)m;
            """), 2);
        await AssertBothSides(With("""
            decimal m = 2.9m;
            var e = (System.DayOfWeek)m;
            return (int)e;
            """), 2);
        await AssertBothSides(With("""
            var e = System.DayOfWeek.Tuesday;
            float f = (float)e;
            return (int)f;
            """), 2);
    }

    [Test]
    public async Task Enum_ExplicitEnumCast_KeepValue() =>
        await AssertBothSides(With("""
            var e = (System.DateTimeKind)System.DayOfWeek.Monday;
            return (int)e;
            """), 1);

    private static object? RunVmNode(Node node, params object?[] args) {
        var analysis = CSharpInterpreter.Analyze(node);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0)
            throw new InvalidOperationException(string.Join("; ", errors.Select(d => d.Message)));
        var program = CSharpInterpreter.Compile(node, analysis, CompilationMode.Normal);
        using var execution = CSharpInterpreter.Execute(program, state => state.SetArgs(args));
        return execution.Result.Value;
    }

    private static object? RunRoslyn(string source) {
        var assembly = ExportedCSharp.CompileAndLoad(source, "ValueCastOracle" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        try { return method.Invoke(null, null); }
        catch (TargetInvocationException exception) { throw exception.InnerException!; }
    }

    [Test]
    public async Task CheckedCast_DoubleToInt_Overflows_MatchesCSharp() {
        var node = new TypeCast(new Parameter("d", TypeReference.To<double>()), TypeReference.To<int>(), isChecked: true);
        await Assert.That(() => RunVmNode(node, 1e20)).Throws<OverflowException>();
        await Assert.That(() => RunRoslyn(With("double d = 1e20; return checked((int)d);")))
            .Throws<OverflowException>();
    }

    [Test]
    public async Task CheckedCast_IntToByte_Overflows_MatchesCSharp() {
        var node = new TypeCast(new Parameter("i", TypeReference.To<int>()), TypeReference.To<byte>(), isChecked: true);
        await Assert.That(() => RunVmNode(node, 300)).Throws<OverflowException>();
        await Assert.That(() => RunRoslyn(With("int i = 300; return checked((byte)i);")))
            .Throws<OverflowException>();
    }

    [Test]
    public async Task ByteCast_Unchecked_Wraps_MatchesCSharp() =>
        await AssertBothSides(With("int v = 300; return (byte)v;"), 44);

    [Test]
    public async Task DoubleToInt_Unchecked_MaxValue_MatchesCSharp() {
        var source = With("double d = double.MaxValue; return (int)d;");
        await Assert.That(Convert.ToInt64(RunVm(source)))
            .IsEqualTo(Convert.ToInt64(RunRoslyn(source)));
    }

    [Test]
    public async Task NativeInt_CastToLong_MatchesCSharp() {
        await AssertBothSides(With("""
            System.UIntPtr n = System.UIntPtr.MaxValue;
            return (long)n;
            """), -1);
        await AssertBothSides(With("""
            long v = 7;
            System.IntPtr n = (System.IntPtr)v;
            return (long)n;
            """), 7);
    }

    [Test]
    public async Task BigInteger_DeclaredConversions_KeepValue() =>
        await AssertBothSides(With("""
            System.Numerics.BigInteger b = 5;
            return (long)(int)b;
            """), 5);

    [Test]
    public async Task CharToDouble_Cast_KeepsValue() =>
        await AssertBothSides(With("""
            char c = 'A';
            double d = (double)c;
            return (int)d;
            """), 65);

    [Test]
    public async Task Cast_SideEffectingOperand_EvaluatesOnce() =>
        await AssertBothSides("""
            public class P
            {
                public long n = 0;
                public P() { }
                public long Next() { this.n = this.n + 1; return this.n; }
            }
            public class Ops
            {
                public Ops() { }
                public static long Run()
                {
                    var p = new P();
                    double d = (double)p.Next();
                    return (long)d + (long)d;
                }
            }
            """, 2);

    [Test]
    public async Task UnsupportedCast_FailsClosedWithPosition() {
        var node = new TypeCast(new Constant(1.5m), TypeReference.To<string>());
        var analysis = CSharpInterpreter.Analyze(node);
        var thrown = Assert.Throws<VmCompileRejectedException>(
            () => AbiEmitter.Build(node, analysis, CompilationMode.NoDebug));
        await Assert.That(thrown.At is TypeCast).IsTrue();
    }
}
