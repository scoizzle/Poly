using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-18 review repros for slice 16b2 at a4cb37f0, held to the standing rule that no program that runs on
/// master is newly refused and a changed result must be Roslyn's, and to the round-15/16 rulings (closed owners at every site that knows
/// one; a generic class implementing a generic interface dispatches as Roslyn does).</summary>
public class RecordReviewRound18ReproTests {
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

    // Blocker 1: ClosedMemberOwner (AbiEmitter.Static.cs:99) matches a base view by syntax alone. ClosedCallOwner
    // (AbiEmitter.Invoke.cs:1141) and ClosedOwnerForType (AbiEmitter.Static.cs:118) now try it first for any open
    // declaring reference, so a reference to a different closure of the same generic — `Box<List<T>>` inside a
    // Box<long> body, or `Bb<List<T>>` inside a D<long> body — is mapped to the owner's own view (Box<long>, Bb<long>)
    // instead of being closed by substitution (Box<List<long>>, Bb<List<long>>). Calls and getters then use the wrong
    // static slot.

    private const string Box =
        "public class Box<T> { public static long C; public Box() { } "
        + "public long Inc() { Box<T>.C = Box<T>.C + 1; return Box<T>.C; } public long P => Box<T>.C; "
        + "public long Go(Box<List<T>> x) => x.Inc(); public long Read(Box<List<T>> x) => x.P; }";

    [Test]
    public async Task CallOnOtherClosureOfOwnGeneric_UsesThatClosure() =>
        await Assert.That(Outcome(Program(Box,
                "public long M() { var a = new Box<long>(); a.Go(new Box<List<long>>()); a.Go(new Box<List<long>>()); return Box<List<long>>.C * 10 + Box<long>.C; }")))
            .IsEqualTo("20").Or.IsEqualTo(Refused);

    [Test]
    public async Task GetterOnOtherClosureOfOwnGeneric_UsesThatClosure() =>
        await Assert.That(Outcome(Program(Box,
                "public long M() { Box<List<long>>.C = 7; Box<long>.C = 1; return new Box<long>().Read(new Box<List<long>>()); }")))
            .IsEqualTo("7").Or.IsEqualTo(Refused);

    private const string Base =
        "public class Bb<T> { public static long C; public Bb() { } "
        + "public long Inc() { Bb<T>.C = Bb<T>.C + 1; return Bb<T>.C; } public long P => Bb<T>.C; } "
        + "public class D<T> : Bb<T> { public D() { } public long Go(Bb<List<T>> x) => x.Inc(); public long Read(Bb<List<T>> x) => x.P; }";

    [Test]
    public async Task CallOnOtherClosureOfGenericBase_UsesThatClosure() =>
        await Assert.That(Outcome(Program(Base,
                "public long M() { var d = new D<long>(); d.Go(new Bb<List<long>>()); d.Go(new Bb<List<long>>()); return Bb<List<long>>.C * 10 + Bb<long>.C; }")))
            .IsEqualTo("20").Or.IsEqualTo(Refused);

    [Test]
    public async Task GetterOnOtherClosureOfGenericBase_UsesThatClosure() =>
        await Assert.That(Outcome(Program(Base,
                "public long M() { Bb<List<long>>.C = 7; Bb<long>.C = 1; return new D<long>().Read(new Bb<List<long>>()); }")))
            .IsEqualTo("7").Or.IsEqualTo(Refused);
}
