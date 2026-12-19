using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-17 review repros for slice 16b2 at ab3a9f75, held to the standing rule that no program that runs on
/// master is newly refused and a changed result must be Roslyn's, and to the round-15/16 rulings (closed owners at every site that knows
/// one; a generic class implementing a generic interface dispatches as Roslyn does).</summary>
public class RecordReviewRound17ReproTests {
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

    // Blocker 1: a member inherited from a generic base class is compiled with the derived type as its closed owner,
    // not the base view that declares it. GetToStringTable passes closedOwner: runtimeType (AbiEmitter.Records.cs:928)
    // and interface dispatch passes the branch candidate (AbiEmitter.Invoke.cs:1527, and the property branches in
    // AbiEmitter.Expressions.cs). Inside Bb<T>'s body, `Bb<T>.C` closes only against an owner with Bb's own syntax
    // (CloseWithOwner), so with owner D<long> or E it stays open and is refused: the ToString helper then falls back
    // to bag text, and interface dispatch refuses although D<long>'s base view Bb<long> is the known owner.

    private const string GenericBase =
        "public class Bb<T> { public static long C; public Bb() { } public override string ToString() => \"B\" + Bb<T>.C; } "
        + "public class D<T> : Bb<T> { public D() { } }";

    [Test]
    public async Task ToStringInheritedFromGenericBase_DirectCall_IsRoslynsOrRefused() =>
        await Assert.That(Outcome(Program(GenericBase, "public string M() { Bb<long>.C = 3; return new D<long>().ToString(); }")))
            .IsEqualTo("B3").Or.IsEqualTo(Refused);

    [Test]
    public async Task ToStringInheritedFromGenericBase_IsPerClosedTypeAtEverySite() =>
        await Assert.That(Outcome(Program(GenericBase,
                "public string M() { Bb<long>.C = 3; Bb<string>.C = 4; var a = new D<long>(); var b = new D<string>(); return a.ToString() + b + $\"{a}\"; }")))
            .IsEqualTo("B3B4B3").Or.IsEqualTo(Refused);

    // Master ran this program to bag text (HEAD gives the same text); the base view Bb<long> is statically known, so
    // under ruling 2 the override should compile under it and give Roslyn's value. Refusal would newly refuse a
    // program that runs on master.
    [Test]
    public async Task ToStringInheritedFromClosedGenericBase_NonGenericDerived_IsRoslyns() =>
        await Assert.That(Outcome(Program(
                "public class Bb<T> { public static long C; public Bb() { } public override string ToString() => \"B\" + Bb<T>.C; } public class E : Bb<long> { public E() { } }",
                "public string M() { Bb<long>.C = 3; var e = new E(); return e.ToString() + e; }")))
            .IsEqualTo("B3B3");

    [Test]
    public async Task InterfaceMethodInheritedFromGenericBase_UsesBaseViewAsOwner() =>
        await Assert.That(Outcome(Program(
                "public interface I<T> { long M(); } public class Bb<T> : I<T> { public static long C; public Bb() { } public long M() { Bb<T>.C = Bb<T>.C + 1; return Bb<T>.C; } } public class D<T> : Bb<T> { public D() { } }",
                "public long M() { I<long> i = new D<long>(); i.M(); I<string> j = new D<string>(); return i.M() * 10 + j.M(); }")))
            .IsEqualTo("21");

    [Test]
    public async Task InterfacePropertyInheritedFromGenericBase_UsesBaseViewAsOwner() =>
        await Assert.That(Outcome(Program(
                "public interface I<T> { long P { get; } } public class Bb<T> : I<T> { public static long C; public Bb() { } public long P => Bb<T>.C; } public class D<T> : Bb<T> { public D() { } }",
                "public long M() { Bb<long>.C = 3; I<long> i = new D<long>(); return i.P; }")))
            .IsEqualTo("3");
}
