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
}
