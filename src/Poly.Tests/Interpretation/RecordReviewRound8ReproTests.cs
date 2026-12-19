using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-8 review repros for slice 16b2. Expected values are Roslyn's for the same C#. Each value case
/// also accepts the fail-closed compile refusal.</summary>
public class RecordReviewRound8ReproTests {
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

    // Blocker 1: the new string.Concat params expansion (more than three arguments) accepts a non-record Syntax
    // class instance that master refused, and prints the bag's storage type
    // ("System.Collections.Generic.Dictionary`2[System.String,System.Object]") instead of the type name.
    // Interpolation of the same value is refused at compile.

    [Test]
    public async Task StringConcat_FourArguments_SyntaxClassInstance_PrintsTypeNameOrRefuses() =>
        await Assert.That(Outcome(
                "public class C { public C() { } } "
                + "public class H { public H() { } public string M() => string.Concat(\"a\", \"b\", \"c\", new C()); } new H().M();"))
            .IsEqualTo("abcC").Or.IsEqualTo(Refused);

    [Test]
    public async Task StringConcat_FourArguments_SyntaxClassWithToStringOverride_UsesOverrideOrRefuses() =>
        await Assert.That(Outcome(
                "public class C { public C() { } public override string ToString() => \"cc\"; } "
                + "public class H { public H() { } public string M() { var k = new C(); return string.Concat(\"a\", \"b\", \"c\", k); } } new H().M();"))
            .IsEqualTo("abccc").Or.IsEqualTo(Refused);

    [Test]
    public async Task StringConcat_FiveSyntaxClassInstances_PrintsTypeNamesOrRefuses() =>
        await Assert.That(Outcome(
                "public class C { public C() { } } "
                + "public class H { public H() { } public string M() => string.Concat(new C(), new C(), new C(), new C(), new C()); } new H().M();"))
            .IsEqualTo("CCCCC").Or.IsEqualTo(Refused);

    // Blocker 2: a record formatting refusal inside a method whose receiver is a parameter or a list element is not
    // refused at compile: the body falls back to name dispatch and execution throws an untyped
    // InvalidOperationException naming the storage type ("Type 'Dictionary`2' does not define method 'F'").

    private static async Task AssertRoslynOrPositionedRefusal(string source, string expected) {
        VmProgram program;
        try {
            program = Compile(source);
        }
        catch (VmCompileRejectedException rejected) {
            await Assert.That(rejected.At).IsNotNull();
            return;
        }
        try {
            using var exec = Interpreter.Execute(program, _ => { });
            await Assert.That(exec.Result.Value?.ToString() ?? "<null>").IsEqualTo(expected);
        }
        catch (VmCompileRejectedException rejected) {
            await Assert.That(rejected.At).IsNotNull();
            await Assert.That(rejected.InnerException).IsTypeOf<VmCompileRejectedException>();
        }
    }

    private static async Task AssertPositionedDispatchRefusal(string source, string expectedNode) {
        var program = Compile(source);
        VmCompileRejectedException? rejected = null;
        try {
            using var exec = Interpreter.Execute(program, _ => { });
        }
        catch (VmCompileRejectedException e) {
            rejected = e;
        }
        await Assert.That(rejected).IsNotNull();
        await Assert.That(rejected!.At).IsNotNull();
        await Assert.That(rejected.At is Poly.AbstractSyntax.Nodes.TypeDefinitionNode typeNode && typeNode.Name == expectedNode).IsTrue();
        await Assert.That(rejected.InnerException).IsTypeOf<VmCompileRejectedException>();
    }

    private const string RecordOfClass =
        "public class C { public C() { } } public record R(C V); "
        + "public class G { public G() { } public string F() => new R(new C()).ToString(); } ";

    [Test]
    public async Task RecordFieldOfSyntaxClass_ThroughParameterReceiver_RefusedAtCompileWithPosition() =>
        await AssertRoslynOrPositionedRefusal(RecordOfClass
            + "public class H { public H() { } public string M() => this.Call(new G()); public string Call(G g) => g.F(); } new H().M();",
            "R { V = C }");

    [Test]
    public async Task RecordFieldOfSyntaxClass_ThroughListElementReceiver_RefusedAtCompileWithPosition() =>
        await AssertRoslynOrPositionedRefusal(RecordOfClass
            + "public class H { public H() { } public string M() { var l = new List<G>(); l.Add(new G()); return l[0].F(); } } new H().M();",
            "R { V = C }");

    [Test]
    public async Task GenericRecordHoldingOpenSyntaxArray_ThroughParameterReceiver_RefusedAtCompileWithPosition() =>
        await AssertPositionedDispatchRefusal(
            "public record Box<T>(T V); public record R<T>(Box<T>[] Xs); "
            + "public class G { public G() { } public string F() => new R<long>(new Box<long>[1]).ToString(); } "
            + "public class H { public H() { } public string M() => this.Call(new G()); public string Call(G g) => g.F(); } new H().M();",
            "R");
}
