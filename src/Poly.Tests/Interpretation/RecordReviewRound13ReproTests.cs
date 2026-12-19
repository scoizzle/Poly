using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-13 review repros for slice 16b2, held to the coordinator's round-12 rulings and the standing rules:
/// a program master refuses may only start running with Roslyn's value; a program C# rejects stays refused with a
/// position.</summary>
public class RecordReviewRound13ReproTests {
    private const string Refused = "REFUSED";
    private const string Unpositioned = "UNPOSITIONED-REFUSAL";
    private const string Usings = "using System; using System.Text; using System.Collections.Generic; ";

    private static string Outcome(string source) {
        VmProgram program;
        try {
            var unit = CSharpScript.ReadUnit(Usings + source);
            var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
            if (CSharpScript.Errors(analysis).Count > 0)
                return Refused;
            program = Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
        }
        catch (VmCompileRejectedException e) {
            return e.At is null ? Unpositioned : Refused;
        }
        try {
            using var exec = Interpreter.Execute(program, _ => { });
            return exec.Result.Value?.ToString() ?? "<null>";
        }
        catch (VmCompileRejectedException e) {
            return e.At is null ? Unpositioned : Refused;
        }
        catch (Exception e) {
            return "EXEC-THROW " + e.GetType().Name;
        }
    }

    private static string Program(string types, string body) =>
        types + " public class H { public H() { } " + body + " } new H().M();";

    // Blocker 1 (ruling 1 scope; T-22b interim rule): IsStringConcatenationOperand (SyntaxTypeCompatibilityAnalyzer.cs:958-968)
    // turns `text + <operand with no definition>` into string.Concat, not only `text + null`. `"a" + default` is CS8310
    // in C#; master refused it (KnownInterimRules Add.TextWithUnresolved was compile=backstop) and HEAD now runs it
    // (the cell was rewritten to compile=ok, csharp=differs).

    [Test]
    public async Task TextPlusDefaultLiteral_StaysRefused() =>
        await Assert.That(Outcome(Program("", "public string M() => \"a\" + default;"))).IsEqualTo(Refused);

    [Test]
    public async Task TextPlusDefaultLiteralChain_StaysRefused() =>
        await Assert.That(Outcome(Program("", "public string M() => \"a\" + default + \"b\";"))).IsEqualTo(Refused);

    // Blocker 2 (closed-owner correctness): a static field of a generic class is one slot for every closed type; C#
    // keeps one per closed type. Master refused these programs; HEAD runs them to 3.

    [Test]
    public async Task GenericClassStaticField_IsPerClosedType_StaticMethod() =>
        await Assert.That(Outcome(Program(
                "public class Box<T> { public Box() { } public static long C; public static long Inc() { Box<T>.C = Box<T>.C + 1; return Box<T>.C; } }",
                "public long M() { Box<long>.Inc(); Box<string>.Inc(); return Box<long>.Inc(); }")))
            .IsEqualTo("2").Or.IsEqualTo(Refused);

    [Test]
    public async Task GenericClassStaticField_IsPerClosedType_InstanceMethod() =>
        await Assert.That(Outcome(Program(
                "public class Box<T> { public Box() { } public static long C; public long Inc() { Box<T>.C = Box<T>.C + 1; return Box<T>.C; } }",
                "public long M() { new Box<long>().Inc(); new Box<string>().Inc(); return new Box<long>().Inc(); }")))
            .IsEqualTo("2").Or.IsEqualTo(Refused);

    // Blocker 3 (round-11 ruling 1 / Roslyn): a `ToString()` declared without `override` hides object.ToString (CS0114
    // warning); only a direct call on the static type reaches it. The helper (FindUserToString, AbiEmitter.Records.cs)
    // takes any parameterless ToString, so string conversion and object.ToString() print the hiding method. Master
    // refused the program.

    [Test]
    public async Task HidingToString_IsNotUsedForStringConversion() =>
        await Assert.That(Outcome(Program(
                "public class C { public C() { } public string ToString() => \"K\"; }",
                "public string M() { var c = new C(); object o = c; return c.ToString() + \"|\" + \"a\" + c + \"|\" + o.ToString(); }")))
            .IsEqualTo("K|aC|C").Or.IsEqualTo(Refused);
}
