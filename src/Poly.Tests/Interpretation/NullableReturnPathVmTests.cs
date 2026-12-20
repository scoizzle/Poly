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
public class NullableReturnPathVmTests {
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

    private static async Task AssertBothSidesDouble(string source, double expected) {
        await Assert.That(Convert.ToDouble(RunVm(source))).IsEqualTo(expected).Because("VM");
        await Assert.That(Convert.ToDouble(RunPrinted(source))).IsEqualTo(expected).Because("printed C#");
    }

    private static IReadOnlyList<Diagnostic> Errors(string source) {
        var unit = CSharpLanguage.Read(source);
        return [.. CSharpInterpreter.Analyze(unit).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)];
    }


    private const string Padding = """
                var x0 = (int?)100; var x1 = (int?)101; var x2 = (int?)102;
                var x3 = (int?)103; var x4 = (int?)104; var x5 = (int?)105;
                var x6 = (int?)106; var x7 = (int?)107; var x8 = (int?)108;
        """;

    [Test]
    public async Task NullableComputedProperty_ReadThroughLocal_MatchesCSharp() {
        var source = """
            public class P
            {
                public P() { }
                public int? Prop => 7;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    var n = new P();
                    var p = n.Prop;
                    return p ?? 0;
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task NullableInterfaceMethod_ResultThroughLocal_MatchesCSharp() {
        var source = """
            public interface IG
            {
                int? Get();
            }

            public class G : IG
            {
                public G() { }
                public int? Get() { return 7; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    IG g = new G();
                    var p = g.Get();
                    return p ?? 0;
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task NullableMethod_InterfaceCallBeforeDirectCall_DirectResultMatchesCSharp() {
        var source = """
            public interface IG
            {
                int? Get();
            }

            public class G : IG
            {
                public G() { }
                public int? Get() { return 7; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    IG g = new G();
                    var a = g.Get();
                    var d = new G();
                    var b = d.Get();
                    return b ?? 0;
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task NullableComputedProperty_PlusOneInLocal_MatchesCSharp() {
        var source = """
            public class P
            {
                public P() { }
                public int? Prop => 7;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    var n = new P();
                    var p = n.Prop + 1;
                    return p ?? 0;
                }
            }
            """;
        await AssertBothSides(source, 8);
    }

    [Test]
    public async Task NonGenericNullablePropertyInGenericClass_MatchesCSharp() {
        var source = """
            public class GB<T>
            {
                public GB() { }
                public int? Count => 7;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    var b = new GB<string>();
                    var c = b.Count;
                    return c ?? 0;
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task NullableMethod_DirectCallBeforeInterfaceCall_BothMatchCSharp() {
        var source = """
            public interface IG
            {
                int? Get();
            }

            public class G : IG
            {
                public G() { }
                public int? Get() { return 7; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    IG g = new G();
                    var d = new G();
                    var b = d.Get();
                    var a = g.Get();
                    return (b ?? 0) + (a ?? 0);
                }
            }
            """;
        await AssertBothSides(source, 14);
    }


    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericImplementerLiteral_MatchesCSharp() {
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

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    IGet<int?> g = new GI();
                    var v = g.Get();
                    return v ?? 0;
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task GenericInterfaceOverNullableDouble_NonGenericImplementerLiteral_MatchesCSharp() {
        var source = """
            public interface IGet<T>
            {
                T Get();
            }

            public class GD : IGet<double?>
            {
                public GD() { }
                public double? Get() { return 3.5; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    IGet<double?> g = new GD();
                    var v = g.Get();
                    return (int)((v ?? 0.0) * 2);
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericImplementer_PlusOneMatchesCSharp() {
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

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    IGet<int?> g = new GI();
                    var v = g.Get();
                    return (v ?? 0) + 1;
                }
            }
            """;
        await AssertBothSides(source, 8);
    }


    private static string Wrap(string types, string body, string ret = "int") =>
        types
        + "\npublic class Ops\n{\n    public Ops() { }\n    public static " + ret + " Run()\n    {\n"
        + Padding + "\n" + body + "\n    }\n}\n";

    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericImplementerReturnsNull_EqualsNull() =>
        await AssertBothSides(Wrap(
            "public interface IGet<T> { T Get(); }\n"
            + "public class GN : IGet<int?> { public GN() { } public int? Get() { return null; } }",
            "IGet<int?> g = new GN(); return g.Get() == null ? 4 : 1;"), 4);

    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericImplementerUnsetField_EqualsNull() =>
        await AssertBothSides(Wrap(
            "public interface IGet<T> { T Get(); }\n"
            + "public class GF : IGet<int?> { public int? F; public GF() { } public int? Get() { return this.F; } }",
            "IGet<int?> g = new GF(); return g.Get() == null ? 4 : 1;"), 4);

    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericImplementerField_ReturnedDirectly() =>
        await AssertBothSides(Wrap(
            "public interface IGet<T> { T Get(); }\n"
            + "public class GF : IGet<int?> { public int? F; public GF() { this.F = 7; } public int? Get() { return this.F; } }",
            "IGet<int?> g = new GF(); return g.Get();", "int?"), 7);

    [Test]
    public async Task NonGenericNullableMethod_NullReturn_CoalescesToFallback() =>
        await AssertBothSides(Wrap(
            "public class P { public P() { } public int? N() { return null; } }",
            "var p = new P(); var v = p.N(); return v ?? 4;"), 4);

    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericImplementerNull_CoalescesToFallback() =>
        await AssertBothSides(Wrap(
            "public interface IGet<T> { T Get(); }\n"
            + "public class GN : IGet<int?> { public GN() { } public int? Get() { return null; } }",
            "IGet<int?> g = new GN(); var v = g.Get(); return v ?? 4;"), 4);

    [Test]
    public async Task NonGenericNullableMethod_ReturnedDirectlyFromRun() =>
        await AssertBothSides(Wrap(
            "public class P { public P() { } public int? M() { return 7; } }",
            "var p = new P(); return p.M();", "int?"), 7);

    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericImplementerField_ValueThroughLocal() =>
        await AssertBothSides(Wrap(
            "public interface IGet<T> { T Get(); }\n"
            + "public class GF : IGet<int?> { public int? F; public GF() { this.F = 7; } public int? Get() { return this.F; } }",
            "IGet<int?> g = new GF(); var v = g.Get(); return v ?? 0;"), 7);

    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericImplementerUnsetField_CoalescesToFallback() =>
        await AssertBothSides(Wrap(
            "public interface IGet<T> { T Get(); }\n"
            + "public class GF : IGet<int?> { public int? F; public GF() { } public int? Get() { return this.F; } }",
            "IGet<int?> g = new GF(); var v = g.Get(); return v ?? 4;"), 4);

    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericImplementerAutoProperty_MatchesCSharp() =>
        await AssertBothSides(Wrap(
            "public interface IGet<T> { T Get(); }\n"
            + "public class GP : IGet<int?> { public int? Auto { get; set; } public GP() { } public int? Get() { return this.Auto; } }",
            "IGet<int?> g = new GP(); var p = new GP(); p.Auto = 7; g = p; var v = g.Get(); return v ?? 0;"), 7);

    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericImplementerParameterEcho_MatchesCSharp() =>
        await AssertBothSides(Wrap(
            "public interface IGet<T> { T Get(T x); }\n"
            + "public class GE : IGet<int?> { public GE() { } public int? Get(int? x) { return x; } }",
            "IGet<int?> g = new GE(); var v = g.Get(7); return v ?? 0;"), 7);

    [Test]
    public async Task GenericInterfaceOverNullable_BoolNonGenericImplementerNull_MatchesCSharp() =>
        await AssertBothSides(Wrap(
            "public interface IGet<T> { T Get(); }\n"
            + "public class GQ : IGet<bool?> { public GQ() { } public bool? Get() { return null; } }",
            "IGet<bool?> g = new GQ(); var v = g.Get(); return v.HasValue ? 7 : 3;"), 3);


    private const string ConditionalTypes = """
        public class P
        {
            public P() { }
            public int? M() { return 7; }
            public int? N() { return null; }
            public int I() { return 7; }
            public int? Def() { return default; }
            public int? DefE() => default;
            public int? Z(int n) { return n == 0 ? null : this.M(); }
        }
        """;

    private static string ConditionalProgram(string body) => ConditionalTypes + """

        public class Ops
        {
            public Ops() { }
            public static int Run()
            {
                var s0 = "a";
        """ + "\n" + body + """

            }
        }
        """;

    [Test]
    public async Task Conditional_NullableCallArms_TrueArm_ReturnsSeven() =>
        await AssertBothSides(ConditionalProgram(
            "var p = new P(); int? v = s0 == \"a\" ? p.M() : p.N(); return v ?? 0;"), 7);

    [Test]
    public async Task Conditional_NullableCallAndIntCallArms_ReturnsSeven() =>
        await AssertBothSides(ConditionalProgram(
            "var p = new P(); int? v = s0 == \"a\" ? p.M() : p.I(); return v ?? 0;"), 7);

    [Test]
    public async Task Conditional_NullableCallAndNullArms_ReturnsSeven() =>
        await AssertBothSides(ConditionalProgram(
            "var p = new P(); int? v = s0 == \"a\" ? p.M() : null; return v ?? 0;"), 7);

    [Test]
    public async Task ReturnDefault_NullableMethod_IsNull() =>
        await AssertBothSides(ConditionalProgram("var p = new P(); return p.Def() ?? 4;"), 4);

    [Test]
    public async Task ExpressionBodiedDefault_NullableMethod_IsNull() =>
        await AssertBothSides(ConditionalProgram("var p = new P(); return p.DefE() ?? 4;"), 4);

    [Test]
    public async Task ReturnConditional_NullArmTaken_IsNull() =>
        await AssertBothSides(ConditionalProgram("var p = new P(); return p.Z(0) ?? 4;"), 4);


    private const string R5Types = """
        public class P5
        {
            public System.Collections.Generic.List<int?> L;
            public int? F;
            public P5()
            {
                this.L = new System.Collections.Generic.List<int?>();
                this.L.Add(null);
                this.L.Add(6);
                this.F = 7;
            }
            public int? M() { return 7; }
            public int? Idx(int i) { return this.L[i]; }
            public int? NarrowNull() { long? l = null; return (int?)l; }
            public double? Widen() { return this.M(); }
        }
        """;

    private static string R5Program(string body) =>
        R5Types + "\npublic class Ops\n{\n    public Ops() { }\n    public static int Run()\n    {\n        "
        + body + "\n    }\n}\n";

    [Test]
    public async Task ReturnListIndexer_NullElement_IsNull() =>
        await AssertBothSides(R5Program("var p = new P5(); return p.Idx(0) ?? 4;"), 4);

    [Test]
    public async Task ReturnListIndexer_NullThenPresent_Is46() =>
        await AssertBothSides(R5Program("var p = new P5(); return (p.Idx(0) ?? 4) * 10 + (p.Idx(1) ?? 0);"), 46);

    [Test]
    public async Task ReturnLiftedNarrowingCast_NullLong_IsNull() =>
        await AssertBothSides(R5Program("var p = new P5(); return p.NarrowNull() ?? 4;"), 4);

    [Test]
    public async Task ReturnDoubleNullableFromIntNullableCall_IsSeven() =>
        await AssertBothSides(R5Program("var p = new P5(); return (int)(p.Widen() ?? 0);"), 7);

    [Test]
    public async Task NullableFieldAndLocalRead_ReturnHandles() =>
        await AssertBothSides(Wrap(
            "public class P { public int? F; public P() { this.F = 7; } }",
            "var p = new P(); int? local = 7; var a = p.F; var b = local; return (a ?? 0) * 10 + (b ?? 0);"), 77);

    [Test]
    public async Task LiftedArithmeticReturn_IsNullableValue() =>
        await AssertBothSides(Wrap(
            "public class P { public P() { } }",
            "int? a = 7; var v = a + 1; int? n = null; var w = n + 1; return (v ?? 0) * 10 + (w ?? 4);"), 84);

    [Test]
    public async Task SafeNavigation_NullableResult_MatchesCSharp() =>
        await AssertBothSides(Wrap(
            "public class P { public P() { } public int? Len(string s) { return s?.Length; } }",
            "var p = new P(); var v = p.Len(\"abc\"); return v ?? 4;"), 3);


    // Review 8: call-boundary decoded nullable IEEE coalesce and conditional arms.
    private const string R8Types = """
        public class P
        {
            public P() { }
            public int? M() { return 7; }
            public int? N() { return null; }
            public long? LN() { return null; }
            public double? D() { return 2.5; }
            public double? DN() { return null; }
            public double? WidenNull() { return this.LN(); }
            public double? Take(double? d) { return d; }
        }
        """;

    private static string R8Program(string body) =>
        R8Types + "\npublic class Ops\n{\n    public Ops() { }\n    public static double Run()\n    {\n        var s0 = \"a\"; var t = s0 == \"a\"; var f = s0 == \"z\";\n        " + body + "\n    }\n}\n";

    // R8-1: an absent long? widened to double? at a return stays absent.
    [Test]
    public async Task AbsentLongNullableReturnedAsDoubleNullable_StaysAbsent() =>
        await AssertBothSidesDouble(R8Program("var p = new P(); return p.WidenNull() ?? -1;"), -1);

    // R8-2: a long? argument widened to a double? parameter keeps its value.
    [Test]
    public async Task LongNullableArgumentToDoubleNullableParameter_KeepsValue() =>
        await AssertBothSidesDouble(R8Program("var p = new P(); long? l = 7; return p.Take(l) ?? -1;"), 7);

    // R8-3: a conditional of double? and int? call arms, the int? arm taken.
    [Test]
    public async Task ConditionalDoubleAndIntNullableCallArms_IntArm_KeepsValue() =>
        await AssertBothSidesDouble(R8Program("var p = new P(); double? v = f ? p.D() : p.M(); return v ?? -1;"), 7);

    [Test]
    public async Task ConditionalAbsentDoubleAndIntNullableCallArms_IntArm_KeepsValue() =>
        await AssertBothSidesDouble(R8Program("var p = new P(); double? v = f ? p.DN() : p.M(); return v ?? -1;"), 7);

    // R8-4: a conditional of an int literal and a double? call arm, the literal arm taken.
    [Test]
    public async Task ConditionalIntLiteralAndDoubleNullableCallArms_LiteralArm_KeepsValue() =>
        await AssertBothSidesDouble(R8Program("var p = new P(); double? v = t ? 5 : p.D(); return v ?? -1;"), 5);

    // R8-5: a conditional of a double literal and an int? call arm reads the arm value, not a heap handle.
    [Test]
    public async Task ConditionalDoubleLiteralAndIntNullableCallArms_LiteralArm_KeepsValue() =>
        await AssertBothSidesDouble(R8Program("var p = new P(); double? v = t ? 2.25 : p.M(); return v ?? -1.0;"), 2.25);

    [Test]
    public async Task ConditionalDoubleLiteralAndIntNullableCallArms_CallArm_KeepsValue() =>
        await AssertBothSidesDouble(R8Program("var p = new P(); double? v = f ? 2.25 : p.M(); return v ?? -1.0;"), 7);

    [Test]
    public async Task ConditionalLongLiteralAndAbsentIntNullableCallArms_LiteralArm_KeepsValue() =>
        await AssertBothSidesDouble(R8Program("var p = new P(); double? v = t ? 5L : p.N(); return v ?? -1.0;"), 5);

    // Review 9: a coalesce of two nullable operands takes the left type when the right
    // converts implicitly to it (C# §12.15), so the left value is never narrowed.
    private const string R9Types = """
        public class P
        {
            public P() { }
            public int? M() { return 1; }
            public long? Big() { return 5000000000L; }
            public double? D() { return 2.5; }
        }
        """;

    private static string R9Program(string body, string ret = "double") =>
        R9Types + "\npublic class Ops\n{\n    public Ops() { }\n    public static " + ret + " Run()\n    {\n        var p = new P();\n        " + body + "\n    }\n}\n";

    [Test]
    public async Task CoalesceWiderNullableLeftAndNarrowerNullableRight_Returned_KeepsLeftValue() =>
        await AssertBothSides(R9Program("long? a = 5000000000L; int? b = 1; return a ?? b;", "long?"), 5000000000L);

    [Test]
    public async Task CoalesceWiderNullableCallAndNarrowerNullableCall_KeepsLeftValue() =>
        await AssertBothSidesDouble(R9Program("long? v = p.Big() ?? p.M(); return (double)(v ?? -1);"), 5000000000d);

    [Test]
    public async Task CoalesceDoubleNullableCallAndIntNullableCall_KeepsFraction() =>
        await AssertBothSidesDouble(R9Program("double? v = p.D() ?? p.M(); return v ?? -1;"), 2.5);

    [Test]
    public async Task CoalesceDoubleNullableLocalAndIntNullableLocal_KeepsFraction() =>
        await AssertBothSidesDouble(R9Program("double? a = 2.5; int? b = 1; return (double)((a ?? b) ?? -1);"), 2.5);
}
