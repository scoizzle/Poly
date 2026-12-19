using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Grammar;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Generic classes closed over nullable value types and reference types: the VM and
/// the printed C# must agree on field reads/writes, method results, and nullable
/// operations (#1209). Shapes the VM cannot run soundly fail closed with a position.
/// </summary>
public class NullableGenericVmTests {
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
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0)
            throw new InvalidOperationException(string.Join("; ", errors.Select(d => d.Message)));
        var printed = new CSharpWriter(analysis).Write(unit);
        var assembly = ExportedCSharp.CompileAndLoad(printed, "NullableGenericPrinted");
        var type = assembly.GetType("Ops") ?? throw new InvalidOperationException("Ops type is missing.");
        var method = type.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("Ops.Run is missing.");
        try {
            return method.Invoke(null, null);
        }
        catch (TargetInvocationException exception) {
            throw exception.InnerException!;
        }
    }

    private static object? NormalizeIntegral(object? value) => value switch {
        sbyte v => (long)v,
        byte v => (long)v,
        short v => (long)v,
        ushort v => (long)v,
        int v => (long)v,
        uint v => (long)v,
        long v => v,
        ulong v => (long)v,
        _ => value
    };

    private static async Task AssertBothSides(string source, object? expected) {
        var vm = NormalizeIntegral(RunVm(source));
        var printed = NormalizeIntegral(RunPrinted(source));
        var wanted = NormalizeIntegral(expected);
        await Assert.That(vm).IsEqualTo(wanted).Because("VM");
        await Assert.That(printed).IsEqualTo(wanted).Because("printed C#");
    }

    private static IReadOnlyList<Diagnostic> Errors(string source) {
        var unit = CSharpLanguage.Read(source);
        return [.. CSharpInterpreter.Analyze(unit).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)];
    }

    private const string NullableBox = """
        public class Box<T>
        {
            public T Value;
            public Box(T v) { this.Value = v; }
            public T Get() => this.Value;
            public void Set(T v) { this.Value = v; }
        }

        public class Ops
        {
            public Ops() { }
            public static int Run()
            {
                var warm = "warm";
                var b = new Box<int?>(4);
                var x = b.Get();
                return x.GetValueOrDefault();
            }
        }
        """;

    [Test]
    public async Task BoxOverNullableValueType_GetThroughLocal_ReturnsFieldValue() {
        await AssertBothSides(NullableBox, 4);
    }

    [Test]
    public async Task BoxOverNullableValueType_NullFieldCoalesce_ReturnsFallback() {
        const string source = """
            public class Box<T>
            {
                public T Value;
                public Box(T v) { this.Value = v; }
                public T Get() => this.Value;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var b = new Box<int?>(5);
                    b.Value = null;
                    return b.Get() ?? 4;
                }
            }
            """;
        await AssertBothSides(source, 4);
    }

    [Test]
    public async Task BoxOverNullableValueType_LiftedArithmeticOnGetResult_MatchesCSharp() {
        const string source = """
            public class Box<T>
            {
                public T Value;
                public Box(T v) { this.Value = v; }
                public T Get() => this.Value;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var b = new Box<int?>(5);
                    return (b.Get() + 1) ?? 4;
                }
            }
            """;
        await AssertBothSides(source, 6);
    }

    [Test]
    public async Task BoxOverNullableValueType_MemberAccessOnGetResult_MatchesCSharp() {
        const string source = """
            public class Box<T>
            {
                public T Value;
                public Box(T v) { this.Value = v; }
                public T Get() => this.Value;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var empty = new Box<int?>(null);
                    var present = new Box<int?>(7);
                    var a = empty.Get().HasValue ? 1 : 0;
                    var b = present.Get().HasValue ? present.Get().GetValueOrDefault() : 2;
                    return a + b;
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task BoxOverNullableValueType_ComparisonAndNullField_MatchCSharp() {
        const string source = """
            public class Box<T>
            {
                public T Value;
                public Box(T v) { this.Value = v; }
                public T Get() => this.Value;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var b = new Box<int?>(4);
                    b.Value = (b.Value ?? 0) + 1;
                    var eq = b.Get() == 5 ? 4 : 0;
                    var absent = new Box<int?>(null);
                    return eq + (absent.Get() == null ? 1 : 0);
                }
            }
            """;
        await AssertBothSides(source, 5);
    }

    [Test]
    public async Task BoxOverNullableValueType_ParameterOutAndEcho_MatchCSharp() {
        const string source = """
            public class Box<T>
            {
                public T Value;
                public Box(T v) { this.Value = v; }
                public T Get() => this.Value;
                public void Set(T v) { this.Value = v; }
                public T Echo(T v) => v;
                public bool TryGet(out T value) { value = this.Value; return true; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var b = new Box<int?>(4);
                    b.Set(b.Echo((b.Get() ?? 0) + 1));
                    int? v = 0;
                    if (b.TryGet(out v)) { return v ?? 0; }
                    return 0;
                }
            }
            """;
        await AssertBothSides(source, 5);
    }

    [Test]
    public async Task BoxOverNullableValueType_ComputedPropertyAndDefaultT_MatchCSharp() {
        const string source = """
            public class Box<T>
            {
                public T Value;
                public Box(T v) { this.Value = v; }
                public T Prop => this.Value;
                public T Def() => default(T);
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var b = new Box<int?>(5);
                    var x = b.Prop;
                    return (b.Def() ?? 4) + (x ?? 0);
                }
            }
            """;
        await AssertBothSides(source, 9);
    }

    [Test]
    public async Task BoxOverNullableValueType_AutoPropertyNull_MatchCSharp() {
        const string source = """
            public class Box<T>
            {
                public T Value { get; set; }
                public Box(T v) { this.Value = v; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var b = new Box<int?>(5);
                    b.Value = null;
                    return b.Value ?? 4;
                }
            }
            """;
        await AssertBothSides(source, 4);
    }

    [Test]
    public async Task BoxOverNullableValueType_StaticFieldAndMethod_MatchCSharp() {
        const string source = """
            public class Box<T>
            {
                public static T Value;
                public Box() { }
                public static T Get() => Box<T>.Value;
                public static void Set(T v) { Box<T>.Value = v; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    Box<int?>.Set(5);
                    Box<int?>.Set(null);
                    var x = Box<int?>.Get();
                    return x ?? 4;
                }
            }
            """;
        await AssertBothSides(source, 4);
    }

    [Test]
    public async Task BoxOverNullableValueType_StaticFieldDirectReadAndWrite_MatchCSharp() {
        const string source = """
            public class Box<T>
            {
                public static T Value;
                public Box() { }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    Box<int?>.Value = 5;
                    var x = Box<int?>.Value;
                    return x ?? 4;
                }
            }
            """;
        await AssertBothSides(source, 5);
    }

    [Test]
    public async Task BoxOverNullableValueType_InterfaceMethod_MatchCSharp() {
        const string source = """
            public interface IBox<T>
            {
                T Get();
            }

            public class Box<T> : IBox<T>
            {
                public T Value;
                public Box(T v) { this.Value = v; }
                public T Get() => this.Value;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    IBox<int?> box = new Box<int?>(5);
                    var x = box.Get();
                    return x ?? 4;
                }
            }
            """;
        await AssertBothSides(source, 5);
    }

    [Test]
    public async Task BoxOverReferenceType_StringFieldNullAndLocal_MatchCSharp() {
        const string source = """
            public class Box<T>
            {
                public T Value;
                public Box(T v) { this.Value = v; }
                public T Get() => this.Value;
                public void Set(T v) { this.Value = v; }
            }

            public class Ops
            {
                public Ops() { }
                public static string Run()
                {
                    var b = new Box<string>("hi");
                    var x = b.Get();
                    b.Set(null);
                    return x + ":" + (b.Get() ?? "fallback");
                }
            }
            """;
        await AssertBothSides(source, "hi:fallback");
    }

    [Test]
    public async Task BoxOverBothNullableValueAndReferenceType_SameClass_MatchCSharp() {
        const string source = """
            public class Box<T>
            {
                public T Value;
                public Box(T v) { this.Value = v; }
                public T Get() => this.Value;
                public void Set(T v) { this.Value = v; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var n = new Box<int?>(4);
                    var s = new Box<string>("hi");
                    n.Set(null);
                    s.Value = null;
                    return (n.Get() ?? 9) + ((s.Get() ?? "fallback") == "fallback" ? 4 : 10);
                }
            }
            """;
        await AssertBothSides(source, 13);
    }

    [Test]
    public async Task BoxOptionalT_ClosedOverValueType_StaysUnderlyingType() {
        const string source = """
            public class Box<T>
            {
                public T? Value;
                public Box(T v) { this.Value = v; }
                public T? Get() => this.Value;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var b = new Box<int>(4);
                    var x = b.Get();
                    return x + 1;
                }
            }
            """;
        await AssertBothSides(source, 5);
    }

    [Test]
    public async Task BoxOptionalT_ClosedOverNullableAndReferenceTypes_MatchCSharp() {
        const string source = """
            public class Box<T>
            {
                public T? Value;
                public Box(T v) { this.Value = v; }
                public T? Get() => this.Value;
            }

            public class Ops
            {
                public Ops() { }
                public static string Run()
                {
                    var n = new Box<int?>(5);
                    n.Value = null;
                    var s = new Box<string>("hi");
                    s.Value = null;
                    return ((n.Get() ?? 4).ToString()) + ":" + (s.Get() ?? "fallback");
                }
            }
            """;
        await AssertBothSides(source, "4:fallback");
    }

    /// <summary>A generic base constructor over T cannot run soundly when T is a
    /// nullable value type; the VM refuses at the call site instead of returning a wrong value.</summary>
    [Test]
    public async Task BoxWithGenericBase_OverNullableValueType_FailsClosedWithPosition() {
        const string source = """
            public class Base<T>
            {
                public T Value;
                public Base(T v) { this.Value = v; }
                public T Get() => this.Value;
            }

            public class Box<T> : Base<T>
            {
                public Box(T v) : base(v) { }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var b = new Box<int?>(5);
                    var x = b.Get();
                    return x ?? 4;
                }
            }
            """;
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        await Assert.That(errors).IsEmpty();
        var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
        var exception = Assert.Throws<VmCompileRejectedException>(
            () => CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal));
        await Assert.That(exception!.At).IsNotNull();
    }

    /// <summary>The computed-setter shape is outside the analyzed subset and is
    /// refused at analysis with a positioned diagnostic, never run wrong.</summary>
    [Test]
    public async Task BoxOverNullableValueType_ComputedSetter_FailsClosedAtAnalysis() {
        const string source = """
            public class Box<T>
            {
                public T Value;
                public Box(T v) { this.Value = v; }
                public T Prop
                {
                    get => this.Value;
                    set => this.Value = value;
                }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var b = new Box<int?>(5);
                    b.Prop = null;
                    return b.Prop ?? 4;
                }
            }
            """;
        var errors = Errors(source);
        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors.All(d => d.Node is not null)).IsTrue();
    }

    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericAndGenericImplementers_SumMatchesCSharp() {
        var source = """
            public interface IGet<T>
            {
                T Get();
            }

            public class GI : IGet<int?>
            {
                public GI() { }
                public int? Get() { return 7; }
            }

            public class GB<T> : IGet<T>
            {
                public T Value;
                public GB(T v) { this.Value = v; }
                public T Get() => this.Value;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var x0 = (int?)100; var x1 = (int?)101; var x2 = (int?)102;
                    var x3 = (int?)103; var x4 = (int?)104; var x5 = (int?)105;
                    var x6 = (int?)106; var x7 = (int?)107; var x8 = (int?)108;
                    IGet<int?> a = new GI();
                    IGet<int?> b = new GB<int?>(5);
                    var x = a.Get();
                    var y = b.Get();
                    return (x ?? 0) + (y ?? 0);
                }
            }
            """;
        await AssertBothSides(source, 12);
    }


}
