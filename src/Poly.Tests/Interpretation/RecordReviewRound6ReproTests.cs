using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-6 review repros for slice 16b2. Expected values are Roslyn's for the same C#: a snippet has no
/// namespace unless it declares one, so its types print unqualified. Each case also accepts the fail-closed
/// compile refusal.</summary>
public class RecordReviewRound6ReproTests {
    private const string A1 = "public record A(long X);";
    private const string Refused = "REFUSED";

    private static string Source(string types, string body) =>
        $"using System; using System.Text; using System.Collections.Generic; {types} public class H {{ public H() {{ }} {body} }} new H().M();";

    private static VmProgram Compile(string types, string body) {
        var unit = CSharpScript.ReadUnit(Source(types, body));
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        return Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
    }

    private static string Outcome(string types, string body) {
        VmProgram program;
        try {
            program = Compile(types, body);
        }
        catch (VmCompileRejectedException) {
            return Refused;
        }
        using var exec = Interpreter.Execute(program, _ => { });
        return exec.Result.Value?.ToString() ?? "<null>";
    }

    // RecordRuntime.ClrTypeDisplayName invents the namespace "Sample".

    [Test]
    public async Task Record_HoldingSyntaxArray_NoNamespace_PrintsUnqualified() =>
        await Assert.That(Outcome("public record R(A[] Xs); " + A1, "public string M() { var xs = new A[1]; return new R(xs).ToString(); }"))
            .IsEqualTo("R { Xs = A[] }").Or.IsEqualTo(Refused);

    [Test]
    public async Task Record_HoldingSyntaxList_NoNamespace_PrintsUnqualified() =>
        await Assert.That(Outcome("public record R(List<A> Xs); " + A1, "public string M() => new R(new List<A>()).ToString();"))
            .IsEqualTo("R { Xs = System.Collections.Generic.List`1[A] }").Or.IsEqualTo(Refused);

    [Test]
    public async Task Record_HoldingSyntaxArray_DeclaredNamespace_PrintsThatNamespace() =>
        await Assert.That(Outcome("namespace Foo; public record R(A[] Xs); " + A1, "public string M() { var xs = new A[1]; return new R(xs).ToString(); }"))
            .IsEqualTo("R { Xs = Foo.A[] }").Or.IsEqualTo(Refused);

    [Test]
    public async Task ObjectTyped_SyntaxArray_Concat_NoNamespace_PrintsUnqualified() =>
        await Assert.That(Outcome(A1, "public string M() { var xs = new A[1]; object o = xs; return \"x\" + o; }"))
            .IsEqualTo("xA[]").Or.IsEqualTo(Refused);

    // Concat(object, ...) / '+' with a collection-typed argument prints the collection's type name in C#.
    // Master 5a4e8ab4 answers the first three as Roslyn does.

    [Test]
    public async Task Concat_TwoClrArrays_PrintsTypeNames() =>
        await Assert.That(Outcome("", "public string M() { var a = new long[1]; a[0] = 1; var b = new long[1]; b[0] = 2; return string.Concat(a, b); }"))
            .IsEqualTo("System.Int64[]System.Int64[]");

    [Test]
    public async Task Plus_StringAndClrArray_PrintsTypeName() =>
        await Assert.That(Outcome("", "public string M() { var a = new long[1]; a[0] = 1; return \"x\" + a; }"))
            .IsEqualTo("xSystem.Int64[]");

    [Test]
    public async Task Concat_StringAndClrArray_PrintsTypeName() =>
        await Assert.That(Outcome("", "public string M() { var a = new long[1]; a[0] = 1; return string.Concat(\"x\", a); }"))
            .IsEqualTo("xSystem.Int64[]");

    [Test]
    public async Task Plus_StringAndClrList_PrintsTypeName() =>
        await Assert.That(Outcome("", "public string M() { var l = new List<long>(); l.Add(1); return \"x\" + l; }"))
            .IsEqualTo("xSystem.Collections.Generic.List`1[System.Int64]");

    [Test]
    public async Task Plus_StringAndRecordArray_PrintsTypeName() =>
        await Assert.That(Outcome(A1, "public string M() { var xs = new A[1]; xs[0] = new A(1); return \"x\" + xs; }"))
            .IsEqualTo("xA[]").Or.IsEqualTo(Refused);

    // The refused generic element shape must be a positioned compile refusal, not an execution-time throw.

    [Test]
    public async Task GenericSyntaxArray_ThroughObjectConcat_RefusedAtCompileWithPosition() {
        try {
            var program = Compile("public class Box<T> { public Box() { } }",
                "public string M() { var xs = new Box<long>[1]; object o = xs; return \"x\" + o; }");
            using var exec = Interpreter.Execute(program, _ => { });
            await Assert.That(exec.Result.Value?.ToString() ?? "<null>").IsEqualTo("xBox`1[System.Int64][]");
        }
        catch (VmCompileRejectedException e) {
            await Assert.That(e.At).IsNotNull();
        }
    }

    [Test]
    public async Task GenericSyntaxArrayRecordMember_RefusedWithPosition() {
        try {
            var program = Compile("public class Box<T> { public Box() { } } public record R(Box<long>[] Xs);",
                "public string M() { var xs = new Box<long>[1]; return new R(xs).ToString(); }");
            using var exec = Interpreter.Execute(program, _ => { });
            await Assert.That(exec.Result.Value?.ToString() ?? "<null>").IsEqualTo("R { Xs = Box`1[System.Int64][] }");
        }
        catch (VmCompileRejectedException e) {
            await Assert.That(e.At).IsNotNull();
        }
    }

    // Control: the compile step alone does not throw for the object-concat program; the throw happens at execution.
    [Test]
    public async Task Control_GenericSyntaxArrayObjectConcat_CompileStepSucceeds() =>
        await Assert.That(() => Compile("public class Box<T> { public Box() { } }",
            "public string M() { var xs = new Box<long>[1]; object o = xs; return \"x\" + o; }")).ThrowsNothing();
}
