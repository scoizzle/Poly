using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-19 review repros for slice 16b2 at f1959fa9, held to the standing rule that no program that runs on
/// master is newly refused and a changed result must be Roslyn's, and to the round-15/16 rulings (closed owners at every site that knows
/// one; a generic class implementing a generic interface dispatches as Roslyn does).</summary>
public class RecordReviewRound19ReproTests {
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

    // Blocker 1: a base constructor call with a `null` argument is refused (positioned) for every candidate.
    // ScoreBaseConstructor (AbiEmitter.cs:756) scores the argument from the analysis's resolved type and the type
    // system's conversion table, and the null literal matches neither, so every candidate scores -1 and
    // ResolveBaseConstructor throws "has no matching constructor". Master ran all three programs (to 0, without the
    // base body); `new A(null)` on the same constructors runs on master and HEAD. Programs that run on master may not
    // be newly refused.

    [Test]
    public async Task BaseCallWithNullArgument_StringParameter_Runs() =>
        await Assert.That(Outcome(Program(
                "public class A { public long V; public A(string x) { this.V = 4; } } public class B : A { public B() : base(null) { } }",
                "public long M() => new B().V;")))
            .IsEqualTo("4");

    [Test]
    public async Task BaseCallWithNullArgument_ClassParameter_Runs() =>
        await Assert.That(Outcome(Program(
                "public class P { public P() { } } public class A { public long V; public A(P x) { this.V = x == null ? 1 : 2; } } public class B : A { public B() : base(null) { } }",
                "public long M() => new B().V;")))
            .IsEqualTo("1");

    [Test]
    public async Task BaseCallWithNullArgument_StringAndLongOverloads_PicksString() =>
        await Assert.That(Outcome(Program(
                "public class A { public long V; public A(string x) { this.V = 4; } public A(long x) { this.V = 2; } } public class B : A { public B() : base(null) { } }",
                "public long M() => new B().V;")))
            .IsEqualTo("4");
}
