using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Review 6 of #1213: lifted integral casts the emitter now lowers instead of the analysis replacement.</summary>
public class NullableLiftedCastVmTests {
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
        var assembly = ExportedCSharp.CompileAndLoad(printed, "ReviewR6" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        try { return method.Invoke(null, null); }
        catch (TargetInvocationException e) { throw e.InnerException!; }
    }

    private static async Task AssertBothSides(string source, long expected) {
        await Assert.That(Convert.ToInt64(RunPrinted(source))).IsEqualTo(expected).Because("printed C#");
        await Assert.That(Convert.ToInt64(RunVm(source))).IsEqualTo(expected).Because("VM");
    }
    private const string Types = """
        public class P
        {
            public long? W;
            public P() { }
            public long? Echo(long? a) { return a; }
            public long? Widen(int? a) { long? w = (long?)a; return w; }
            public int? RoundTrip(int? a) { return (int?)(long?)a; }
        }
        """;

    private static string Program(string body) =>
        Types + "\npublic class Ops\n{\n    public Ops() { }\n    public static int Run()\n    {\n        " + body + "\n    }\n}\n";

    [Test]
    public async Task LiftedNarrowingCast_StoredInNullableLocal_KeepsValue() =>
        await AssertBothSides(Program("int? i = 5; short? s = (short?)i; return s ?? 0;"), 5);

    [Test]
    public async Task NestedLiftedWideningThenNarrowingCast_KeepsValue() =>
        await AssertBothSides(Program("int? i = 5; return ((int?)(long?)i) ?? 0;"), 5);

    [Test]
    public async Task NestedLiftedNarrowingThenWideningCast_KeepsValue() =>
        await AssertBothSides(Program("long? l = 5; return (int)(((long?)(int?)l) ?? 0);"), 5);

    [Test]
    public async Task LiftedWideningCast_StoredInLocalInsideNullableMethod_KeepsValue() =>
        await AssertBothSides(Program("var p = new P(); return (int)(p.Widen(5) ?? 0);"), 5);

    [Test]
    public async Task NestedLiftedCast_ReturnedFromNullableMethod_KeepsValue() =>
        await AssertBothSides(Program("var p = new P(); return p.RoundTrip(5) ?? 0;"), 5);

    [Test]
    public async Task LiftedWideningCast_StoredInNullableLocal_KeepsValue() =>
        await AssertBothSides(Program("int? i = 5; long? w = (long?)i; return (int)(w ?? 0);"), 5);

    [Test]
    public async Task LiftedWideningCast_StoredInNullableField_KeepsValue() =>
        await AssertBothSides(Program("int? i = 5; var p = new P(); p.W = (long?)i; return (int)(p.W ?? 0);"), 5);

    [Test]
    public async Task LiftedWideningCast_PassedAsNullableArgument_KeepsValue() =>
        await AssertBothSides(Program("int? i = 5; return (int)(new P().Echo((long?)i) ?? 0);"), 5);

    private const string R7Types = """
        public class P
        {
            public P() { }
            public int? M() { return 7; }
            public long? L() { return 7L; }
        }
        """;

    private static string R7Program(string body) =>
        R7Types + "\npublic class Ops\n{\n    public Ops() { }\n    public static int Run()\n    {\n        var s0 = \"a\"; var f = s0 == \"z\";\n        " + body + "\n    }\n}\n";

    // F1: nullable source, non-nullable sub-word (or uint) target.
    [Test]
    public async Task NullableIntCastToShort_StoredInLocal_KeepsValue() =>
        await AssertBothSides(R7Program("int? i = 7; short s = (short)i; return s;"), 7);

    [Test]
    public async Task NullableIntCastToChar_KeepsValue() =>
        await AssertBothSides(R7Program("int? i = 66; char c = (char)i; return (int)c;"), 66);

    [Test]
    public async Task NullableIntCastToUInt_KeepsValue() =>
        await AssertBothSides(R7Program("int? i = 7; uint u = (uint)i; return (int)u;"), 7);

    // F2: non-nullable enum source, nullable integral target.
    [Test]
    public async Task EnumCastToNullableInt_KeepsValue() =>
        await AssertBothSides(R7Program("var e = System.DayOfWeek.Friday; int? i = (int?)e; return i ?? -1;"), 5);

    [Test]
    public async Task EnumCastToNullableLong_KeepsValue() =>
        await AssertBothSides(R7Program("var e = System.DayOfWeek.Friday; long? l = (long?)e; return (int)(l ?? -1);"), 5);

    // F3: non-nullable long cast to double, stored in a double local.
    [Test]
    public async Task LongCastToDouble_StoredInLocal_KeepsValue() =>
        await AssertBothSides(R7Program("long l = 5; double d = (double)l; return (int)d;"), 5);

    [Test]
    public async Task CoalescedNullableIntCastToDouble_StoredInLocal_KeepsValue() =>
        await AssertBothSides(R7Program("int? i = 5; double d = (double)(i ?? 0); return (int)d;"), 5);

    // F4: conditional with int? and long? call arms.
    [Test]
    public async Task ConditionalNullableIntAndLongCallArms_KeepsValue() =>
        await AssertBothSides(R7Program("var p = new P(); long? v = f ? p.M() : p.L(); return (int)(v ?? 0);"), 7);

    // #1223: nullable numeric casts keep C#'s truncation toward zero and absence.
    [Test]
    public async Task NullableDoubleCastToNullableInt_TruncatesTowardZero() =>
        await AssertBothSides(Program("double? d = 2.7; int? i = (int?)d; return i ?? -1;"), 2);

    [Test]
    public async Task NullableDecimalCastToNullableInt_TruncatesTowardZero() =>
        await AssertBothSides(Program("decimal? d = 2.7m; int? i = (int?)d; return i ?? -1;"), 2);

    [Test]
    public async Task NullableFloatCastToNullableInt_TruncatesTowardZero() =>
        await AssertBothSides(Program("float? f = 2.7f; int? i = (int?)f; return i ?? -1;"), 2);

    [Test]
    public async Task DecimalCastToNullableInt_TruncatesTowardZero() =>
        await AssertBothSides(Program("decimal d = 2.9m; int? i = (int?)d; return i ?? -1;"), 2);

    [Test]
    public async Task NullableIntCastToNullableDouble_KeepsAbsence() =>
        await AssertBothSides(Program("int? i = null; double? d = (double?)i; return d.HasValue ? 1 : 0;"), 0);

    [Test]
    public async Task AbsentNullableDoubleCastToNullableInt_StaysAbsent() =>
        await AssertBothSides(Program("double? d = null; int? i = (int?)d; return i ?? -1;"), -1);

    // Nullable-to-nullable implicit conversion at the boundaries that hand the codec a frame word.
    [Test]
    public async Task NullableMemberWrite_WidensBoxedValue_KeepsValue() =>
        await AssertBothSides(Program("var p = new P(); int? a = 3; p.W = a; return (int)(p.W ?? 0);"), 3);

    [Test]
    public async Task HostMethodArgument_WidensNullableValue_KeepsValue() =>
        await AssertBothSides(Program("var list = new System.Collections.Generic.List<long?>(); int? a = 3; list.Add(a); return (int)(list[0] ?? 0);"), 3);

    [Test]
    public async Task ListIndexerWrite_WidensNullableValue_KeepsValue() =>
        await AssertBothSides(Program("var list = new System.Collections.Generic.List<long?>(); list.Add(0); int? a = 3; list[0] = a; return (int)(list[0] ?? 0);"), 3);

    [Test]
    public async Task HostConstructorArgument_WidensNullableValue_KeepsValue() =>
        await AssertBothSides(Program("int? a = 3; var t = new System.Tuple<long?>(a); return (int)(t.Item1 ?? 0);"), 3);

    [Test]
    public async Task NullablePropertyWrite_WidensBoxedValue_KeepsValue() {
        const string propertyTypes = """
            public class P2
            {
                public long? W { get; set; }
                public P2() { }
            }
            """;
        var source = propertyTypes + "\npublic class Ops\n{\n    public Ops() { }\n    public static int Run()\n    {\n"
            + "        var p = new P2(); int? a = 3; p.W = a; return (int)(p.W ?? 0);\n    }\n}\n";
        await AssertBothSides(source, 3);
    }

    [Test]
    public async Task NullableLocalAssignment_WidensBoxedValue_KeepsValue() =>
        await AssertBothSides(Program("int? a = 3; long? w = a; return (int)(w ?? 0);"), 3);

    [Test]
    public async Task InlineLambdaArgument_WidensNullableValue_KeepsValue() =>
        await AssertBothSides(Program("int? a = 3; return (int)(((long? x) => x)(a) ?? 0);"), 3);

    [Test]
    public async Task DeclaredOperator_ReferenceSourceToNullableTarget_KeepsValue() =>
        await AssertBothSides(Program("System.Text.Json.Nodes.JsonNode n = 5L; long? l = (long?)n; return (int)(l ?? 0);"), 5);

    [Test]
    public async Task DeclaredOperator_XElementToNullableTarget_KeepsValue() =>
        await AssertBothSides(Program("var x = new System.Xml.Linq.XElement(System.Xml.Linq.XName.Get(\"a\"), 3); int? i = (int?)x; return i ?? -1;"), 3);

    [Test]
    public async Task DeclaredOperator_LiftedToNullableTarget_KeepsValue() =>
        await AssertBothSides(Program("var b = new System.Numerics.BigInteger(5); long? l = (long?)b; return (int)(l ?? 0);"), 5);
}
