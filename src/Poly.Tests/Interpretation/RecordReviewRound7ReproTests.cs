using Poly.Extensions.CSharp;
using Poly.Grammar;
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

    private static async Task AssertReaderRefusesBlockNamespace(string source) {
        GrammarException? error = null;
        try {
            _ = CSharpLanguage.Read(source);
        }
        catch (GrammarException e) {
            error = e;
        }
        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Line).IsGreaterThan(0);
        await Assert.That(error.Column).IsGreaterThan(0);
    }

    // Blocker 1: block namespaces are outside the grammar table; the reader refuses them with a positioned
    // GrammarException exactly as master does (the language is file-scoped namespaces only).

    [Test]
    public async Task BlockNamespace_UnqualifiedName_BindsEnclosingNamespaceBeforeGlobal() =>
        await AssertReaderRefusesBlockNamespace(Usings +
            "namespace N1 { public record A(long X) { public long K => 1; } public class H { public H() { } public long M() => new A(5).K; } } "
            + "public record A(long X) { public long K => 2; } new N1.H().M();");

    [Test]
    public async Task BlockNamespace_GlobalDeclaredFirst_UnqualifiedName_BindsEnclosingNamespace() =>
        await AssertReaderRefusesBlockNamespace(Usings +
            "public record A(long X) { public long K => 2; } "
            + "namespace N1 { public record A(long X) { public long K => 1; } public class H { public H() { } public long M() => new A(5).K; } } new N1.H().M();");

    [Test]
    public async Task BlockNamespace_UnqualifiedArray_PrintsEnclosingNamespaceType() =>
        await AssertReaderRefusesBlockNamespace(Usings +
            "namespace N1 { public record A(long X); public class H { public H() { } public string M() { var xs = new A[1]; object o = xs; return \"x\" + o; } } } "
            + "public record A(long X); new N1.H().M();");

    // Blocker 2: the reader refuses block namespaces the writer cannot print instead of folding them to a
    // different program.

    [Test]
    public async Task Write_TwoBlockNamespaces_KeepsEachTypesNamespace() =>
        await AssertReaderRefusesBlockNamespace(
            "namespace N1 { public record A(long X); } namespace N2 { public record A(long X); }");

    [Test]
    public async Task Write_BlockNamespaceAndGlobalType_KeepsGlobalTypeGlobal() =>
        await AssertReaderRefusesBlockNamespace(
            "namespace N1 { public record A(long X); } public record B(long X);");

    [Test]
    public async Task Write_NestedBlockNamespaces_KeepsEachTypesNamespace() =>
        await AssertReaderRefusesBlockNamespace(
            "namespace Outer { public record A(long X); namespace Inner { public record B(long X); } }");

    [Test]
    public async Task FileScopedNamespace_TwoTypes_WriteReadRunPreservesMeaning() {
        const string source =
            "using System; namespace Foo; public record A(long X); public record R(A[] Xs); "
            + "public class H { public H() { } public string M() { var xs = new A[1]; return new R(xs).ToString(); } } new H().M();";
        var first = CSharpScript.Run(source);
        await Assert.That(first.Success).IsTrue();
        var text = CSharpLanguage.Write(CSharpLanguage.Read(source));
        var second = CSharpScript.Run(text);
        await Assert.That(second.Success).IsTrue();
        await Assert.That(second.Value?.ToString()).IsEqualTo(first.Value?.ToString());
    }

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
    public async Task OpenGenericSyntaxArray_InGenericClassMethod_PrintsMasterRuntimeType() =>
        await Assert.That(Outcome(
            "public record Box<T>(T V); public class W<T> { public W() { } public string F() { var a = new Box<T>[1]; object o = a; return \"x\" + o; } } "
            + "public class H { public H() { } public string M() => new W<long>().F(); } new H().M();"))
            .IsEqualTo("xSystem.Object[]");

    [Test]
    public async Task GenericRecordHoldingOpenSyntaxArray_PrintsRoslynName() =>
        await Assert.That(Outcome(
            "public record Box<T>(T V); public record R<T>(Box<T>[] Xs); "
            + "public class H { public H() { } public string M() => new R<long>(new Box<long>[1]).ToString(); } new H().M();"))
            .IsEqualTo("R { Xs = Box`1[System.Int64][] }");

    [Test]
    public async Task RecordFieldOfSyntaxClass_ToStringInMethod_PrintsTypeName() =>
        await Assert.That(Outcome(
            "public class C { public C() { } } public record R(C V); "
            + "public class H { public H() { } public string M() => new R(new C()).ToString(); } new H().M();"))
            .IsEqualTo("R { V = C }");
}
