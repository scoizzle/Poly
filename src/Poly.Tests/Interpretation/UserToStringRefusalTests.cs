using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>A user ToString the VM refuses to compile is a positioned refusal at the declaring type,
/// never default record text, and repeated prints refuse the same way.</summary>
public class UserToStringRefusalTests {
    private const string Usings = "using System; using System.Text; using System.Collections.Generic; ";
    private const string RefusedOverride =
        "public override string ToString() { var f = (long x) => x + 1; return \"n\" + f(1); }";

    private static (VmCompileRejectedException First, VmCompileRejectedException Second, TypeDefinitionNode Syntax) PrintTwice(
        string types, string typeName, string body) {
        var unit = CSharpScript.ReadUnit(
            Usings + types + " public class H { public H() { } " + body + " } new H().M();");
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        if (CSharpScript.Errors(analysis).Count > 0)
            throw new VmCompileRejectedException("analysis error", at: unit);
        var program = Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
        var syntax = unit.Types.Single(type => type.Name == typeName);

        VmCompileRejectedException RunOnce() {
            try {
                using var exec = Interpreter.Execute(program, _ => { });
            }
            catch (VmCompileRejectedException rejected) {
                return rejected;
            }
            throw new InvalidOperationException("the refused ToString fell back instead of refusing.");
        }

        var first = RunOnce();
        var second = RunOnce();
        return (first, second, syntax);
    }

    [Test]
    public async Task Record_RefusedUserToString_PrintsTwiceSamePositionedRefusal() {
        var (first, second, syntax) = PrintTwice(
            "public record Z(long X) { " + RefusedOverride + " }",
            "Z",
            "public string M() { var z = new Z(1); return \"a\" + z; }");

        await Assert.That(first.At).IsSameReferenceAs(syntax);
        await Assert.That(second.At).IsSameReferenceAs(syntax);
        await Assert.That(first.Reason).IsEqualTo(second.Reason);
    }

    [Test]
    public async Task Class_RefusedUserToString_PrintsTwiceSamePositionedRefusal() {
        var (first, second, syntax) = PrintTwice(
            "public class Z { public Z() { } " + RefusedOverride + " }",
            "Z",
            "public string M() { var z = new Z(); return \"a\" + z; }");

        await Assert.That(first.At).IsSameReferenceAs(syntax);
        await Assert.That(second.At).IsSameReferenceAs(syntax);
        await Assert.That(first.Reason).IsEqualTo(second.Reason);
    }
}
