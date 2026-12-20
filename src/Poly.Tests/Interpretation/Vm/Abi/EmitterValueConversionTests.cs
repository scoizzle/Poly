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
/// The value layer's conversion invariants: kind is decided once from the type system and
/// the two forms, and raw word/typed-slot bridges stay inside the value handle/codec.
/// </summary>
public class EmitterValueConversionTests {
    private static ValueConversion Resolve<TFrom, TTo>(
        bool @explicit = false, bool @checked = false) =>
        ValueConversion.Resolve(
            LocalType.Of(typeof(TFrom)), LocalType.Of(typeof(TTo)),
            new ValueConversionRequest(@explicit, @checked), CSharpTypeSystem.Shared);

    [Test]
    public async Task Conversion_IntToLong_IsImplicitNumeric() {
        await Assert.That(Resolve<int, long>().Kind).IsEqualTo(ValueConversionKind.Numeric);
    }

    [Test]
    public async Task Conversion_LongToInt_IsExplicitNumericOnly() {
        await Assert.That(Resolve<long, int>().Kind).IsEqualTo(ValueConversionKind.Unsupported);
        var cast = Resolve<long, int>(@explicit: true);
        await Assert.That(cast.Kind).IsEqualTo(ValueConversionKind.Numeric);
        await Assert.That(cast.Request.Checked).IsFalse();
    }

    [Test]
    public async Task Conversion_CheckedCast_KeepsTheCheckedFlag() {
        var checkedCast = Resolve<long, int>(@explicit: true, @checked: true);
        await Assert.That(checkedCast.Kind).IsEqualTo(ValueConversionKind.Numeric);
        await Assert.That(checkedCast.Request.Checked).IsTrue();
    }

    [Test]
    public async Task Conversion_IntToNullableLong_LiftsTheInnerNumericConversion() {
        var conversion = Resolve<int, long?>();
        await Assert.That(conversion.Kind).IsEqualTo(ValueConversionKind.Lift);
        await Assert.That(conversion.Inner!.Kind).IsEqualTo(ValueConversionKind.Numeric);
    }

    [Test]
    public async Task Conversion_NullableIntToNullableLong_IsLiftedNumeric() {
        await Assert.That(Resolve<int?, long?>().Kind).IsEqualTo(ValueConversionKind.LiftedNumeric);
    }

    [Test]
    public async Task Conversion_IntToSameNullable_IsLiftNotBoxing() {
        var conversion = Resolve<int, int?>();
        await Assert.That(conversion.Kind).IsEqualTo(ValueConversionKind.Lift);
        await Assert.That(conversion.Inner!.Kind).IsEqualTo(ValueConversionKind.Identity);
        await Assert.That(Resolve<int?, int?>().Kind).IsEqualTo(ValueConversionKind.Identity);
    }

    [Test]
    public async Task Conversion_NullableToNonNullable_ExplicitUnwrap() {
        var conversion = Resolve<int?, int>(@explicit: true);
        await Assert.That(conversion.Kind).IsEqualTo(ValueConversionKind.Unwrap);
        await Assert.That(conversion.Inner!.Kind).IsEqualTo(ValueConversionKind.Identity);
    }

    [Test]
    public async Task Conversion_ValueToObject_IsBoxing() {
        await Assert.That(Resolve<int, object>().Kind).IsEqualTo(ValueConversionKind.Boxing);
    }

    [Test]
    public async Task Conversion_ReferenceUpcast_IsIdentity() {
        await Assert.That(Resolve<string, object>().Kind).IsEqualTo(ValueConversionKind.Identity);
    }

    [Test]
    public async Task Conversion_ReferenceCast_IsRuntimeCast() {
        await Assert.That(Resolve<object, string>(@explicit: true).Kind)
            .IsEqualTo(ValueConversionKind.RuntimeCast);
        await Assert.That(Resolve<object, int>(@explicit: true).Kind)
            .IsEqualTo(ValueConversionKind.RuntimeCast);
    }

    [Test]
    public async Task Conversion_IncompatibleImplicit_FailsClosed() {
        await Assert.That(Resolve<decimal, string>().Kind).IsEqualTo(ValueConversionKind.Unsupported);
        await Assert.That(Resolve<string, int>().Kind).IsEqualTo(ValueConversionKind.Unsupported);
        await Assert.That(Resolve<decimal, string>(@explicit: true).Kind)
            .IsEqualTo(ValueConversionKind.Unsupported);
    }

    [Test]
    public async Task Conversion_NativeIntegers_AreNumericThroughTheTypeSystem() {
        await Assert.That(Resolve<nint, long>().Kind).IsEqualTo(ValueConversionKind.Numeric);
        await Assert.That(Resolve<int, nint>().Kind).IsEqualTo(ValueConversionKind.Numeric);
        await Assert.That(Resolve<long, nint>(@explicit: true).Kind)
            .IsEqualTo(ValueConversionKind.Numeric);
        await Assert.That(Resolve<nint, int>(@explicit: true).Kind)
            .IsEqualTo(ValueConversionKind.Numeric);
        await Assert.That(Resolve<nuint, ulong>().Kind).IsEqualTo(ValueConversionKind.Numeric);
    }

    [Test]
    public async Task Conversion_DecimalUsesItsDeclaredConversionMethod() {
        var implicitToDecimal = Resolve<long, decimal>();
        await Assert.That(implicitToDecimal.Kind).IsEqualTo(ValueConversionKind.Method);
        await Assert.That(implicitToDecimal.Method).IsNotNull();
        var explicitFromDecimal = Resolve<decimal, long>(@explicit: true);
        await Assert.That(explicitFromDecimal.Kind).IsEqualTo(ValueConversionKind.Method);
        await Assert.That(Resolve<decimal, long>().Kind).IsEqualTo(ValueConversionKind.Unsupported);
    }

    private static TOut Cast<TIn, TOut>(TIn value, bool @checked = false) {
        var ctx = new AbiEmitter.Context();
        var input = Expression.Parameter(typeof(TIn), "value");
        var source = EmitterValue.Pure(LocalType.Of(typeof(TIn)), input);
        var conversion = ValueConversion.Resolve(
            LocalType.Of(typeof(TIn)), LocalType.Of(typeof(TOut)),
            new ValueConversionRequest(true, @checked), CSharpTypeSystem.Shared);
        if (conversion.Kind == ValueConversionKind.Unsupported)
            throw new InvalidOperationException($"{typeof(TIn)} -> {typeof(TOut)} did not convert.");
        var emitted = ValueConversionEmitter.ApplyCast(source, conversion, ctx);
        var result = Nullable.GetUnderlyingType(typeof(TOut)) is not null
            ? emitted
            : LocalType.ReadStorageAs(emitted, typeof(long), typeof(TOut), ctx.HeapLocal);
        var compiled = Expression.Lambda<Func<TIn, VmManagedObjectHeap?, TOut>>(
            result, input, ctx.HeapLocal).Compile();
        return compiled(value, null!);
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
    public async Task ValueLayer_WriteTo_EncodesIntoWordCell() {
        var cell = new long[1];
        var ctx = new AbiEmitter.Context();
        var destination = new SlotLocation.Cell(Expression.Constant(cell));
        var value = EmitterValue.Pure(LocalType.Of(typeof(int)), Expression.Constant(7, typeof(int)));
        var write = value.WriteTo(destination, LocalType.Of(typeof(int)), ctx);
        Expression.Lambda<Action<VmManagedObjectHeap>>(write, ctx.HeapLocal).Compile()(null!);
        await Assert.That(cell[0]).IsEqualTo(7L);
    }

    [Test]
    public async Task ValueLayer_WriteTo_EvaluatesProducingCodeOnce() {
        var sourceCell = new long[1];
        var destinationCell = new long[1];
        var sourceArray = Expression.ArrayAccess(Expression.Constant(sourceCell), Expression.Constant(0));
        var code = Expression.Assign(sourceArray, Expression.Add(sourceArray, Expression.Constant(1L)));
        var read = Expression.Add(sourceArray, Expression.Constant(41L));
        var source = new EmitterValue(LocalType.Of(typeof(long)), code, read, null);
        var ctx = new AbiEmitter.Context();
        var destination = new SlotLocation.Cell(Expression.Constant(destinationCell));
        var write = source.WriteTo(destination, LocalType.Of(typeof(long)), ctx);
        Expression.Lambda<Action<VmManagedObjectHeap>>(write, ctx.HeapLocal).Compile()(null!);
        await Assert.That(sourceCell[0]).IsEqualTo(1L).Because("the producing code runs once");
        await Assert.That(destinationCell[0]).IsEqualTo(42L).Because("the read runs after the code");
    }
}

/// <summary>VM + printed-C# cast probes for conversions owned by the value layer.</summary>
public class EmitterValueCastVmTests {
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
        var assembly = ExportedCSharp.CompileAndLoad(printed, "EmitterValueCast" + Guid.NewGuid().ToString("N"));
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
