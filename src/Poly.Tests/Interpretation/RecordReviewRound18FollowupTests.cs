using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-18 ruling: C# base constructor chaining runs the base constructor body first,
/// including explicit <c>: base(args)</c>, base field initializers, and closed generic base owners.</summary>
public class RecordReviewRound18FollowupTests {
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

    [Test]
    public async Task BaseConstructor_Implicit_NonGeneric_RunsBaseBody() =>
        await Assert.That(Outcome(Program(
            "public class Bb { public long V { get; set; } public Bb() { this.V = 5; } } public class D : Bb { public D() { } }",
            "public long M() => new D().V;")))
            .IsEqualTo("5");

    [Test]
    public async Task BaseConstructor_ExplicitArguments_WithBaseFieldInitializer() =>
        await Assert.That(Outcome(Program(
            "public class Bb { public long Seed = 2; public long V { get; set; } public Bb(long x) { this.V = this.Seed + x; } } public class D : Bb { public D(long x) : base(x) { } }",
            "public long M() => new D(3).V;")))
            .IsEqualTo("5");

    [Test]
    public async Task BaseConstructor_Generic_Implicit_UsesClosedBaseView() =>
        await Assert.That(Outcome(Program(
            "public class Bb<T> { public long V { get; set; } public Bb() { this.V = 5; } } public class D<T> : Bb<T> { public D() { } }",
            "public long M() => new D<long>().V;")))
            .IsEqualTo("5");

    [Test]
    public async Task BaseConstructor_Generic_BumpsOwnStatic_UsesClosedBaseView() =>
        await Assert.That(Outcome(Program(
            "public class Bb<T> { public static long C; public Bb() { Bb<T>.C = Bb<T>.C + 1; } } public class D<T> : Bb<T> { public D() { } }",
            "public long M() { Bb<long>.C = 20; var d = new D<long>(); return Bb<long>.C; }")))
            .IsEqualTo("21");

    [Test]
    public async Task BaseConstructor_MultiLevelChain_ExplicitArguments_RunRootFirst() =>
        await Assert.That(Outcome(Program(
            "public class A { public long V { get; set; } public A(long x) { this.V = x; } } "
            + "public class B : A { public B(long x) : base(x + 1) { this.V = this.V * 10; } } "
            + "public class C : B { public C(long x) : base(x + 2) { } }",
            "public long M() => new C(1).V;")))
            .IsEqualTo("40");
}
