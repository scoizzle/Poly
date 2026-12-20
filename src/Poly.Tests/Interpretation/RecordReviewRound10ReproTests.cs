using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;
using static Poly.Tests.TestHelpers.EmittedTreeScaling;

namespace Poly.Tests.Interpretation;

/// <summary>Round-10 review repros for slice 16b2, held to the coordinator's round-9 rulings: a program that runs on
/// master is never newly refused; a changed result is Roslyn's (otherwise master's exact result); a refusal is
/// positioned; plain class/record strings go through the one lazy runtime helper.</summary>
public class RecordReviewRound10ReproTests {
    private const string Refused = "REFUSED";
    private const string Unpositioned = "UNPOSITIONED-REFUSAL";
    private const string Usings = "using System; using System.Text; using System.Collections.Generic; ";
    private const string MasterBagText = "System.Collections.Generic.Dictionary`2[System.String,System.Object]";

    private static VmProgram Compile(string source) {
        var unit = CSharpScript.ReadUnit(Usings + source);
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        if (CSharpScript.Errors(analysis).Count > 0)
            throw new VmCompileRejectedException("analysis error", at: unit);
        return Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
    }

    private static string Outcome(string source) {
        VmProgram program;
        try {
            program = Compile(source);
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

    // Blocker 1: records are still inlined per object-typed conversion site, with each record's user ToString compiled
    // eagerly (AbiEmitter.Records.cs:864/880 -> EmitVirtualRecordToString -> :906). One record override the VM cannot
    // compile refuses unrelated conversions and dead code that master runs; and compile time is O(records x sites).

    private const string UncompilableRecordOverride =
        "public record Z(long X) { public override string ToString() { var f = (long x) => x + 1; return \"n\" + f(1); } }";

    [Test]
    public async Task UnrelatedObjectConcat_WithUncompilableRecordOverrideElsewhere_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program(UncompilableRecordOverride, "public string M() { object o = 5L; return \"a\" + o; }")))
            .IsEqualTo("a5");

    [Test]
    public async Task DeadConversionOfRecordWithUncompilableOverride_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program(UncompilableRecordOverride,
                "public string M() { if (1 > 2) { object z = new Z(1); var s = \"a\" + z; } return \"ok\"; }")))
            .IsEqualTo("ok");

    // Structural guard for the O(records x sites) blow-up originally observed here (500 records x 200 object
    // conversions compiled in ~9 s): both dimensions scale 5x from small to large, so a quadratic emitted tree
    // grows 25x while a linear tree grows 5x.
    [Test]
    public async Task ManyRecordsManyObjectConversions_CompileStaysLinear() {
        string Body(int conversions) =>
            "public string M() { object o = 1L; string r = \"\"; "
            + string.Concat(Enumerable.Repeat("r = r + o; ", conversions)) + "return r; }";
        var smallCount = EmittedNodeCount(Usings, Records(100) + InlineLambda(Body(40)));
        var largeCount = EmittedNodeCount(Usings, Records(500) + InlineLambda(Body(200)));
        const double linearFactor = 5;
        const double slack = 2.5;
        await Assert.That((double)largeCount)
            .IsLessThanOrEqualTo(smallCount * linearFactor * slack)
            .Because($"emitted tree must stay sub-quadratic: small(100 records x 40 conversions)={smallCount} nodes, "
                + $"large(500 records x 200 conversions)={largeCount} nodes, linear bound={smallCount * linearFactor * slack}");
    }

    // Blocker 2: `base.ToString()` in a class whose base declares an override returns the runtime type name instead of
    // calling the base override (AbiEmitter.Records.cs:617-626). Master printed the bag text; HEAD prints "a[D]".

    private const string DerivedCallsBase =
        "public class C { public C() { } public override string ToString() => \"C!\"; } "
        + "public class D : C { public D() { } public override string ToString() => \"[\" + base.ToString() + \"]\"; }";

    [Test]
    public async Task BaseToString_InDerivedClassOfOverridingBase_CallsBaseOverride() =>
        await Assert.That(Outcome(Program(DerivedCallsBase, "public string M() => \"a\" + new D();")))
            .IsEqualTo("a[C!]").Or.IsEqualTo("a" + MasterBagText);

    [Test]
    public async Task BaseToString_DirectCall_CallsBaseOverrideOrRefuses() =>
        await Assert.That(Outcome(Program(DerivedCallsBase, "public string M() => new D().ToString();")))
            .IsEqualTo("[C!]").Or.IsEqualTo(Refused);

    // Blocker 3: the one helper formats a record with its synthesized text and ignores the record's user ToString
    // (AbiEmitter.Records.cs:747/761/775 -> RecordRuntime.FormatSynthesized); a record nested in an object member
    // still formats class members by type name (RecordRuntime.AppendValue, RecordRuntime.cs:459-470).

    [Test]
    public async Task ObjectRecordMember_HoldingRecordWithOverride_UsesOverride() =>
        await Assert.That(Outcome(Program(
                "public record A(long X) { public override string ToString() => \"AA\"; } public record R(object O);",
                "public string M() => new R(new A(1)).ToString();")))
            .IsEqualTo("R { O = AA }").Or.IsEqualTo(Refused);

    [Test]
    public async Task NestedObjectRecordMember_HoldingClassWithOverride_UsesOverride() =>
        await Assert.That(Outcome(Program(
                "public class C { public C() { } public override string ToString() => \"K\"; } public record Q(object P); public record R(object O);",
                "public string M() => new R(new Q(new C())).ToString();")))
            .IsEqualTo("R { O = Q { P = K } }").Or.IsEqualTo(Refused);

    // Blocker 4: a generic class instance built over its own open parameter (`new Box<T>()` inside Box<T>) prints the
    // bag's storage text. Master refused the program ("Type with name 'Box' not found").

    [Test]
    public async Task OwnOpenGenericClassInstance_PrintsRoslynNameOrRefuses() =>
        await Assert.That(Outcome(Program(
                "public class Box<T> { public Box() { } public Box<T> Make() => new Box<T>(); }",
                "public string M() { var b = new Box<long>().Make(); object o = b; return \"x\" + o; }")))
            .IsEqualTo("xBox`1[System.Int64]").Or.IsEqualTo(Refused);

    // Blocker 5: the generalised params fallback (TypeAndMemberResolutionPass.cs:1245-1279) picks the first params
    // overload by name and arity without checking argument types. Master refused these at analysis (positioned);
    // HEAD runs them into an InvalidCastException, or refuses with no position.

    [Test]
    public async Task StringJoin_StringSeparatorThreeArguments_RunsOrRefusesPositioned() =>
        await Assert.That(Outcome(Program("", "public string M() => string.Join(\",\", \"a\", \"b\");")))
            .IsEqualTo("a,b").Or.IsEqualTo(Refused);

    [Test]
    public async Task StringJoin_CharSeparator_RunsOrRefusesPositioned() =>
        await Assert.That(Outcome(Program("", "public string M() => string.Join('-', \"a\", \"b\", \"c\");")))
            .IsEqualTo("a-b-c").Or.IsEqualTo(Refused);

    [Test]
    public async Task StringFormat_FourArguments_RunsOrRefusesPositioned() =>
        await Assert.That(Outcome(Program("", "public string M() => string.Format(\"{0}{1}{2}{3}\", \"a\", \"b\", \"c\", \"d\");")))
            .IsEqualTo("abcd").Or.IsEqualTo(Refused);

    [Test]
    public async Task StringJoin_LongValues_RunsOrRefusesPositioned() =>
        await Assert.That(Outcome(Program("", "public string M() => string.Join(\",\", 1L, 2L, 3L);")))
            .IsEqualTo("1,2,3").Or.IsEqualTo(Refused);
}
