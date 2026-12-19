using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-7 review repros for slice 16b2. Expected values are Roslyn's for the same C#. Each value case
/// also accepts the fail-closed compile refusal.</summary>
public class RecordReviewRound7ReproTests {
    private const string Refused = "REFUSED";
    private const string Usings = "using System; using System.Text; using System.Collections.Generic; ";

    private static VmProgram Compile(string source) {
        var unit = CSharpScript.ReadUnit(Usings + source);
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        if (CSharpScript.Errors(analysis).Count > 0)
            throw new VmCompileRejectedException("analysis error");
        return Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
    }

    private static string Outcome(string source) {
        VmProgram program;
        try {
            program = Compile(source);
        }
        catch (VmCompileRejectedException) {
            return Refused;
        }
        using var exec = Interpreter.Execute(program, _ => { });
        return exec.Result.Value?.ToString() ?? "<null>";
    }

    // Blocker 1: inside `namespace N1 { }` an unqualified `A` binds to the global `A`, not `N1.A` (C# §7.6.2
    // looks in the enclosing namespace first). Master refused this source at parse time.

    [Test]
    public async Task BlockNamespace_UnqualifiedName_BindsEnclosingNamespaceBeforeGlobal() =>
        await Assert.That(Outcome(
                "namespace N1 { public record A(long X) { public long K => 1; } public class H { public H() { } public long M() => new A(5).K; } } "
                + "public record A(long X) { public long K => 2; } new N1.H().M();"))
            .IsEqualTo("1").Or.IsEqualTo(Refused);

    [Test]
    public async Task BlockNamespace_GlobalDeclaredFirst_UnqualifiedName_BindsEnclosingNamespace() =>
        await Assert.That(Outcome(
                "public record A(long X) { public long K => 2; } "
                + "namespace N1 { public record A(long X) { public long K => 1; } public class H { public H() { } public long M() => new A(5).K; } } new N1.H().M();"))
            .IsEqualTo("1").Or.IsEqualTo(Refused);

    [Test]
    public async Task BlockNamespace_UnqualifiedArray_PrintsEnclosingNamespaceType() =>
        await Assert.That(Outcome(
                "namespace N1 { public record A(long X); public class H { public H() { } public string M() { var xs = new A[1]; object o = xs; return \"x\" + o; } } } "
                + "public record A(long X); new N1.H().M();"))
            .IsEqualTo("xN1.A[]").Or.IsEqualTo(Refused);

    // Blocker 2: the reader accepts block namespaces the writer cannot print. Write folds them to a different
    // program (namespaces dropped, or a global type moved into the namespace) instead of refusing.

    private static async Task AssertRoundTripKeepsNamespacesOrRefuses(string source) {
        var unit = CSharpLanguage.Read(source);
        string text;
        try {
            text = CSharpLanguage.Write(unit);
        }
        catch (InvalidOperationException) {
            return;
        }
        var before = unit.Types.Select(t => $"{t.Namespace ?? "-"}.{t.Name}").ToList();
        var after = CSharpLanguage.Read(text).Types.Select(t => $"{t.Namespace ?? "-"}.{t.Name}").ToList();
        await Assert.That(string.Join(",", after)).IsEqualTo(string.Join(",", before));
    }

    [Test]
    public async Task Write_TwoBlockNamespaces_KeepsEachTypesNamespace() =>
        await AssertRoundTripKeepsNamespacesOrRefuses(
            "namespace N1 { public record A(long X); } namespace N2 { public record A(long X); }");

    [Test]
    public async Task Write_BlockNamespaceAndGlobalType_KeepsGlobalTypeGlobal() =>
        await AssertRoundTripKeepsNamespacesOrRefuses(
            "namespace N1 { public record A(long X); } public record B(long X);");

    [Test]
    public async Task Write_NestedBlockNamespaces_KeepsEachTypesNamespace() =>
        await AssertRoundTripKeepsNamespacesOrRefuses(
            "namespace Outer { public record A(long X); namespace Inner { public record B(long X); } }");

    // Blocker 3: a refusal raised while compiling a method body reached through `new H().M()` loses its
    // position: AbiEmitter.Invoke.cs wraps it as "has no compilable body" without At.

    private static async Task AssertRefusalPositioned(string source) {
        VmCompileRejectedException? rejected = null;
        try {
            Compile(source);
        }
        catch (VmCompileRejectedException e) {
            rejected = e;
        }
        await Assert.That(rejected).IsNotNull();
        await Assert.That(rejected!.At).IsNotNull();
    }

    [Test]
    public async Task OpenGenericSyntaxArray_InGenericClassMethod_RefusalIsPositioned() =>
        await AssertRefusalPositioned(
            "public record Box<T>(T V); public class W<T> { public W() { } public string F() { var a = new Box<T>[1]; object o = a; return \"x\" + o; } } "
            + "public class H { public H() { } public string M() => new W<long>().F(); } new H().M();");

    [Test]
    public async Task GenericRecordHoldingOpenSyntaxArray_RefusalIsPositioned() =>
        await AssertRefusalPositioned(
            "public record Box<T>(T V); public record R<T>(Box<T>[] Xs); "
            + "public class H { public H() { } public string M() => new R<long>(new Box<long>[1]).ToString(); } new H().M();");

    [Test]
    public async Task RecordFieldOfSyntaxClass_ToStringInMethod_RefusalIsPositioned() =>
        await AssertRefusalPositioned(
            "public class C { public C() { } } public record R(C V); "
            + "public class H { public H() { } public string M() => new R(new C()).ToString(); } new H().M();");
}
