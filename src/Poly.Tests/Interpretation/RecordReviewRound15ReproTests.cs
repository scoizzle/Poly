using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-15 review repros for slice 16b2 at 0ed13e1b, held to the standing rule that no program that runs on
/// master is newly refused and a changed result must be Roslyn's, and to the round-14 ruling (a reference left open
/// after substitution is refused with a position, never answered some other way).</summary>
public class RecordReviewRound15ReproTests {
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

    // Blocker 1: a generic class's own instance method called from a body that is compiled without a closed owner is
    // now refused. Only the method-call site passes a closed owner (AbiEmitter.Invoke.cs:165); constructors
    // (AbiEmitter.cs:692), interface dispatch (AbiEmitter.Invoke.cs:1473) and the other AST-callable sites pass none,
    // so inside those bodies `this.Seven()` reaches ClosedCallOwner (AbiEmitter.Invoke.cs:1136) with an open
    // declaring type and no closed owner, which throws. Master ran every program below to Roslyn's value.

    [Test]
    public async Task GenericConstructorCallingOwnInstanceMethod_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program(
                "public class Box<T> { public long V; public Box() { this.V = this.Seven(); } public long Seven() { return 7; } }",
                "public long M() => new Box<long>().V;")))
            .IsEqualTo("7");

    [Test]
    public async Task GenericRecordConstructorCallingOwnInstanceMethod_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program(
                "public record R<T> { public long X { get; init; } public R() { this.X = this.Seven(); } public long Seven() => 7; }",
                "public long M() => new R<long>().X;")))
            .IsEqualTo("7");

    [Test]
    public async Task GenericInterfaceImplementationCallingOwnInstanceMethod_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program(
                "public interface I { long M(); } public class Box<T> : I { public Box() { } public long M() { return this.Seven(); } public long Seven() { return 7; } }",
                "public long M() { I i = new Box<long>(); return i.M(); }")))
            .IsEqualTo("7");

    // Blocker 2: a generic class's ToString override that calls its own instance method is compiled without a closed
    // owner on the ToString paths (AbiEmitter.Records.cs), so the body is refused as above and the site falls back to
    // bag text. On a direct call master returned Roslyn's "B"; HEAD returns the dictionary's CLR text.

    private const string NamedBox =
        "public class Box<T> { public Box() { } public override string ToString() { return this.Name(); } public string Name() { return \"B\"; } }";

    [Test]
    public async Task GenericToStringOverrideCallingOwnMethod_DirectCall_IsRoslynsAsOnMaster() =>
        await Assert.That(Outcome(Program(NamedBox, "public string M() => new Box<long>().ToString();")))
            .IsEqualTo("B");

    [Test]
    public async Task GenericBaseToStringOverrideViaNonGenericDerived_DirectCall_IsRoslynsAsOnMaster() =>
        await Assert.That(Outcome(Program(NamedBox + " public class D : Box<long> { public D() { } }",
                "public string M() => new D().ToString();")))
            .IsEqualTo("B");

    // Master refused this program; HEAD now runs it to bag text instead of Roslyn's value or a positioned refusal.
    [Test]
    public async Task GenericToStringOverrideCallingOwnMethod_Conversions_AreRoslynsOrRefused() =>
        await Assert.That(Outcome(Program(NamedBox,
                "public string M() { var b = new Box<long>(); return b + \"|\" + $\"{b}\" + \"|\" + string.Concat(\"\", b); }")))
            .IsEqualTo("B|B|B").Or.IsEqualTo(Refused);

    // Blocker 3 (present since before this push; 8c02af3f gives the same): a generic class implementing a generic
    // interface over its own parameter (`Box<T> : I<T>`) is not found by interface dispatch, so `I<long> i = new
    // Box<long>(); i.M()` throws an unpositioned InvalidOperationException ("Type 'I' has no Syntax implementation of
    // 'M' for this instance") at run time. Master refused this program at analysis ("Type with name 'I' not found").

    [Test]
    public async Task GenericImplementationOfGenericInterface_DispatchesOrIsRefused() =>
        await Assert.That(Outcome(Program(
                "public interface I<T> { long M(); } public class Box<T> : I<T> { public Box() { } public long M() => 7; }",
                "public long M() { I<long> i = new Box<long>(); return i.M(); }")))
            .IsEqualTo("7").Or.IsEqualTo(Refused);

    [Test]
    public async Task GenericImplementationOfGenericInterface_DefaultMember_DispatchesOrIsRefused() =>
        await Assert.That(Outcome(Program(
                "public interface I<T> { long Seven(); long M() => this.Seven(); } public class Box<T> : I<T> { public Box() { } public long Seven() => 7; }",
                "public long M() { I<long> i = new Box<long>(); return i.M(); }")))
            .IsEqualTo("7").Or.IsEqualTo(Refused);
}
