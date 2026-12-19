using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-16 review repros for slice 16b2 at 7b373265, held to the standing rule that no program that runs on
/// master is newly refused and a changed result must be Roslyn's, and to the round-15 rulings (closed owners at every site that knows
/// one; a generic class implementing a generic interface dispatches as Roslyn does).</summary>
public class RecordReviewRound16ReproTests {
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

    // Blocker 1: the lazy ToString helper sets ClosedOwnerType on its caller context (AbiEmitter.Records.cs:911) but
    // calls TryCompileAstCallable without closedOwner (:913), and the callee frame takes its owner only from that
    // argument (AbiEmitter.Invoke.cs:669). A ToString override that touches its generic type's statics is refused
    // inside the helper and every site, the direct call included, falls back to bag text.

    private const string StaticBox =
        "public class Box<T> { public static long C; public Box() { } public override string ToString() => \"B\" + Box<T>.C; }";

    [Test]
    public async Task GenericToStringOverrideReadingOwnStatic_DirectCall_IsRoslynsOrRefused() =>
        await Assert.That(Outcome(Program(StaticBox, "public string M() { Box<long>.C = 1; return new Box<long>().ToString(); }")))
            .IsEqualTo("B1").Or.IsEqualTo(Refused);

    [Test]
    public async Task GenericToStringOverrideReadingOwnStatic_IsPerClosedTypeAtEverySite() =>
        await Assert.That(Outcome(Program(StaticBox,
                "public string M() { Box<long>.C = 1; Box<string>.C = 2; var a = new Box<long>(); var b = new Box<string>(); return a.ToString() + b.ToString() + a + b + $\"{a}{b}\"; }")))
            .IsEqualTo("B1B2B1B2B1B2").Or.IsEqualTo(Refused);

    // Master ran this program (to "11"); HEAD changes the result to bag text, not Roslyn's "R1R2R1".
    [Test]
    public async Task GenericRecordToStringOverrideReadingOwnStatic_ChangedResultIsRoslyns() =>
        await Assert.That(Outcome(Program(
                "public record R<T>(long X) { public static long C; public override string ToString() => \"R\" + R<T>.C; }",
                "public string M() { R<long>.C = 1; R<string>.C = 2; var a = new R<long>(0); var b = new R<string>(0); return a.ToString() + b + $\"{a}\"; }")))
            .IsEqualTo("R1R2R1");

    // Blocker 2: interface property dispatch still matches candidates with SyntaxRuntime.IsAssignable only
    // (AbiEmitter.Expressions.cs:640); ClosedInterfaceCandidate is used for methods alone. `Box<T> : I<T>` read through
    // `I<long>` finds no branch and throws an unpositioned InvalidOperationException at run time.

    [Test]
    public async Task GenericImplementationOfGenericInterface_ComputedProperty_DispatchesOrIsRefused() =>
        await Assert.That(Outcome(Program(
                "public interface I<T> { long P { get; } } public class Box<T> : I<T> { public Box() { } public long P => 5; }",
                "public long M() { I<long> i = new Box<long>(); return i.P; }")))
            .IsEqualTo("5").Or.IsEqualTo(Refused);

    [Test]
    public async Task GenericImplementationOfGenericInterface_AutoProperty_DispatchesOrIsRefused() =>
        await Assert.That(Outcome(Program(
                "public interface I<T> { long P { get; } } public class Box<T> : I<T> { public Box() { } public long P { get; set; } }",
                "public long M() { var b = new Box<long>(); b.P = 4; I<long> i = b; return i.P; }")))
            .IsEqualTo("4").Or.IsEqualTo(Refused);

    [Test]
    public async Task GenericImplementationOfGenericInterface_DefaultProperty_DispatchesOrIsRefused() =>
        await Assert.That(Outcome(Program(
                "public interface I<T> { long Seven(); long P => this.Seven(); } public class Box<T> : I<T> { public Box() { } public long Seven() => 7; }",
                "public long M() { I<long> i = new Box<long>(); return i.P; }")))
            .IsEqualTo("7").Or.IsEqualTo(Refused);

    // Blocker 3: ClosedInterfaceCandidate (AbiEmitter.Invoke.cs:1565) closes the candidate by copying the interface's
    // type arguments positionally, so `Box<T> : I<List<T>>` called through `I<List<long>>` tries Box<List<long>>, is
    // not assignable, finds no branch and throws an unpositioned InvalidOperationException at run time.

    [Test]
    public async Task GenericImplementationOfGenericInterfaceOverConstructedArgument_DispatchesOrIsRefused() =>
        await Assert.That(Outcome(Program(
                "public interface I<T> { long M(); } public class Box<T> : I<List<T>> { public Box() { } public long M() => 8; }",
                "public long M() { I<List<long>> i = new Box<long>(); return i.M(); }")))
            .IsEqualTo("8").Or.IsEqualTo(Refused);

    // Blocker 4: a generic record's user copy constructor is ignored by `with` (the non-generic record runs it, 92).
    // Master refused this program; HEAD runs it to 2.

    [Test]
    public async Task GenericRecordUserCopyConstructor_RunsForWithOrIsRefused() =>
        await Assert.That(Outcome(Program(
                "public record R<T>(long X) { public long Y { get; init; } protected R(R<T> o) { this.X = o.X; this.Y = 9; } }",
                "public long M() { var a = new R<long>(1); var b = a with { X = 2 }; return b.Y * 10 + b.X; }")))
            .IsEqualTo("92").Or.IsEqualTo(Refused);
}
