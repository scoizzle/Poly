using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;
using static Poly.Tests.TestHelpers.EmittedTreeScaling;

namespace Poly.Tests.Interpretation;

/// <summary>Round-9 review repros for slice 16b2, held to the coordinator's round-8 rulings: a program that runs on
/// master is never newly refused, and a changed result must be Roslyn's (otherwise master's exact result).</summary>
public class RecordReviewRound9ReproTests {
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

    private static string Program(string types, string body) =>
        types + " public class H { public H() { } " + body + " } new H().M();";

    // Blocker 1: every object-typed string conversion inlines a ToString branch for every Syntax class in the
    // program and compiles each user override eagerly. One override the VM cannot compile (here `base.ToString()`)
    // refuses unrelated conversions at Compile, including dead code. Master runs all of these.

    private const string UncompilableOverride =
        "public class Z { public Z() { } public override string ToString() => \"[\" + base.ToString() + \"]\"; }";

    [Test]
    public async Task UnrelatedObjectConcat_WithUncompilableOverrideElsewhere_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program(UncompilableOverride, "public string M() { object o = 5L; return \"a\" + o; }")))
            .IsEqualTo("a5");

    [Test]
    public async Task UnrelatedLongConcat_WithUncompilableOverrideElsewhere_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program(UncompilableOverride, "public string M() { long v = 3; return \"a\" + v; }")))
            .IsEqualTo("a3");

    [Test]
    public async Task UnrelatedObjectInterpolation_WithUncompilableOverrideElsewhere_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program(UncompilableOverride, "public string M() { object o = 5L; return $\"{o}\"; }")))
            .IsEqualTo("5");

    [Test]
    public async Task DeadConversionOfClassWithUncompilableOverride_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program(UncompilableOverride,
                "public string M() { if (1 > 2) { var s = \"a\" + new Z(); } return \"ok\"; }")))
            .IsEqualTo("ok");

    [Test]
    public async Task ConversionOfClassWhoseOverrideCallsBaseToString_IsRoslynOrMastersValue() =>
        await Assert.That(Outcome(Program(UncompilableOverride, "public string M() => \"a\" + new Z();")))
            .IsEqualTo("a[Z]").Or.IsEqualTo("aSystem.Collections.Generic.Dictionary`2[System.String,System.Object]");

    // Structural guard for the O(Syntax types x conversion sites) blow-up originally observed here (500 classes
    // x 200 object conversions compiled in ~12 s): both dimensions scale 5x from small to large, so a quadratic
    // emitted tree grows 25x while a linear tree grows 5x.
    [Test]
    public async Task ManyClassesManyObjectConversions_CompileStaysLinear() {
        string Body(int conversions) =>
            "public string M() { object o = 1L; string r = \"\"; "
            + string.Concat(Enumerable.Repeat("r = r + o; ", conversions)) + "return r; }";
        var smallCount = EmittedNodeCount(Usings, Classes(100) + InlineLambda(Body(40)));
        var largeCount = EmittedNodeCount(Usings, Classes(500) + InlineLambda(Body(200)));
        const double linearFactor = 5;
        const double slack = 2.5;
        await Assert.That((double)largeCount)
            .IsLessThanOrEqualTo(smallCount * linearFactor * slack)
            .Because($"emitted tree must stay sub-quadratic: small(100 classes x 40 conversions)={smallCount} nodes, "
                + $"large(500 classes x 200 conversions)={largeCount} nodes, linear bound={smallCount * linearFactor * slack}");
    }

    // Blocker 2: an instance of a generic Syntax class created over an open type argument prints its bare name
    // ("Box"), not Roslyn's "Box`1[System.Int64]" (namespace and arity dropped). Master refused these programs
    // ("no matching constructor for 'Box<T>'"), so this is a newly accepted wrong value.

    [Test]
    public async Task OpenGenericClassInstance_InGenericClass_PrintsRoslynNameOrRefuses() =>
        await Assert.That(Outcome(Program(
                "public class Box<T> { public Box() { } } public class W<T> { public W() { } public string F() { object o = new Box<T>(); return \"x\" + o; } }",
                "public string M() => new W<long>().F();")))
            .IsEqualTo("xBox`1[System.Int64]").Or.IsEqualTo(Refused);

    [Test]
    public async Task OpenGenericClassInstance_AsObjectRecordMember_PrintsRoslynNameOrRefuses() =>
        await Assert.That(Outcome(Program(
                "public class Box<T> { public Box() { } } public record R(object O); public class W<T> { public W() { } public string F() => new R(new Box<T>()).ToString(); }",
                "public string M() => new W<long>().F();")))
            .IsEqualTo("R { O = Box`1[System.Int64] }").Or.IsEqualTo(Refused);

    // Blocker 3: an object-typed record member holding a class with a ToString override prints the type name, not
    // the override (ruling 1). Through StringBuilder.Append master printed "", so the changed value must be Roslyn's.

    private const string Overriding = "public class C { public C() { } public override string ToString() => \"K\"; } public record R(object O);";

    [Test]
    public async Task ObjectRecordMember_HoldingClassWithOverride_UsesOverride() =>
        await Assert.That(Outcome(Program(Overriding, "public string M() => new R(new C()).ToString();")))
            .IsEqualTo("R { O = K }");

    [Test]
    public async Task ObjectRecordMember_HoldingClassWithOverride_ThroughStringBuilder_UsesOverride() =>
        await Assert.That(Outcome(Program(Overriding,
                "public string M() { var sb = new StringBuilder(); sb.Append(new R(new C())); return sb.ToString(); }")))
            .IsEqualTo("R { O = K }");

    // Blocker 4: char[] through string.Concat. Single-argument Concat(char[]) printed "System.Int64[]" on master and
    // now joins the char codes ("112113"), neither Roslyn's "pq" nor master's result. Four char[] arguments crashed
    // on master (InvalidProgramException) and the new span redirect now prints "System.Int64[]" four times instead
    // of "pqpqpqpq".

    private const string Chars = "var a = new char[2]; a[0] = 'p'; a[1] = 'q'; ";

    [Test]
    public async Task StringConcat_SingleCharArray_IsRoslynOrMastersValue() =>
        await Assert.That(Outcome(Program("", "public string M() { " + Chars + "return string.Concat(a); }")))
            .IsEqualTo("pq").Or.IsEqualTo("System.Int64[]");

    [Test]
    public async Task StringConcat_FourCharArrays_IsRoslynValueOrRefuses() =>
        await Assert.That(Outcome(Program("", "public string M() { " + Chars + "return string.Concat(a, a, a, a); }")))
            .IsEqualTo("pqpqpqpq").Or.IsEqualTo(Refused);
}
