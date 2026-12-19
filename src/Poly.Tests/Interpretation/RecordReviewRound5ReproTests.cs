using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-5 review repros for slice 16b2. Each case accepts Roslyn's value or the owner-ruled
/// fail-closed outcome (compile refusal, or a typed <see cref="RecordClrBoundaryException"/>), never another value.</summary>
public class RecordReviewRound5ReproTests {
    private const string A1 = "public record A(long X);";
    private const string Refused = "REFUSED";
    private const string Boundary = "BOUNDARY";

    private static string Source(string types, string body) =>
        $"using System; using System.Text; using System.Collections.Generic; {types} public class H {{ public H() {{ }} {body} }} new H().M();";

    private static string Outcome(string types, string body) {
        var unit = CSharpScript.ReadUnit(Source(types, body));
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        if (analysis.Diagnostics.Any(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error))
            return Refused;
        VmProgram program;
        try {
            program = Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
        }
        catch (VmCompileRejectedException) {
            return Refused;
        }
        try {
            using var exec = Interpreter.Execute(program, _ => { });
            return exec.Result.Value?.ToString() ?? "<null>";
        }
        catch (RecordClrBoundaryException) {
            return Boundary;
        }
    }

    // Control: the helper reports a value for an allowed program and the typed boundary where the guard fires.
    [Test]
    public async Task Control_AllowedAndGuardedOutcomes() {
        await Assert.That(Outcome(A1, "public string M() { object o = new A(1); return \"x\" + o; }")).IsEqualTo("xA { X = 1 }");
        await Assert.That(Outcome(A1, "public string M() { var a = new object[1]; a[0] = new A(1); return string.Join(\",\", a); }")).IsEqualTo(Boundary);
    }

    // string.Concat is allow-listed as a string conversion, but its params object[] overload hands the CLR the
    // record element unconverted: the bag's CLR ToString is printed.
    [Test]
    public async Task Record_InObjectArray_StringConcat() =>
        await Assert.That(Outcome(A1, "public string M() { var a = new object[1]; a[0] = new A(1); return string.Concat(a); }"))
            .IsEqualTo("A { X = 1 }").Or.IsEqualTo(Boundary).Or.IsEqualTo(Refused);

    // A record member holding a Syntax-element collection prints the erased CLR type.
    [Test]
    public async Task Record_HoldingSyntaxArray_ToString() =>
        await Assert.That(Outcome("public record R(A[] Xs); " + A1, "public string M() { var xs = new A[1]; return new R(xs).ToString(); }"))
            .IsEqualTo("R { Xs = Sample.A[] }").Or.IsEqualTo(Refused);

    [Test]
    public async Task Record_HoldingSyntaxList_ToString() =>
        await Assert.That(Outcome("public record R(List<A> Xs); " + A1, "public string M() => new R(new List<A>()).ToString();"))
            .IsEqualTo("R { Xs = System.Collections.Generic.List`1[Sample.A] }").Or.IsEqualTo(Refused);
}
