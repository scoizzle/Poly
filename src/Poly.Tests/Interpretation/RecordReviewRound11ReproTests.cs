using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;
using static Poly.Tests.TestHelpers.EmittedTreeScaling;

namespace Poly.Tests.Interpretation;

/// <summary>Round-11 review repros for slice 16b2, held to the coordinator's round-10 rulings (records on the one lazy
/// helper, declared-base dispatch, user overrides at any depth, own-open construction refused) and the standing
/// rulings: a program that runs on master is never newly refused; a changed result is Roslyn's; a refusal is
/// positioned.</summary>
public class RecordReviewRound11ReproTests {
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

    // Blocker 1 (ruling 1): a record-typed conversion site still inlines EmitVirtualRecordToString, which compiles every
    // candidate record's ToString eagerly and throws (AbiEmitter.Records.cs:894 -> :931, reached from AbiEmitter.Invoke.cs:465/:1880/:1887 via EmitRecordToStringFromObject :941). Only object-typed sites
    // reach the lazy helper.

    private const string UncompilableRecordOverride =
        "public record Z(long X) { public override string ToString() { var f = (long x) => x + 1; return \"n\" + f(1); } }";

    // Master runs this and prints "a" + bag text.
    [Test]
    public async Task RecordTypedConversion_UncompilableOverride_FallsBackForThatValue() =>
        await Assert.That(Outcome(Program(UncompilableRecordOverride, "public string M() { var z = new Z(1); return \"a\" + z; }")))
            .IsEqualTo("an2").Or.IsEqualTo("a" + MasterBagText);

    // Master and Roslyn both print "ok".
    [Test]
    public async Task DeadRecordTypedConversion_UncompilableOverride_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program(UncompilableRecordOverride,
                "public string M() { var z = new Z(1); if (1 > 2) { return \"a\" + z; } return \"ok\"; }")))
            .IsEqualTo("ok");

    private const string UncompilableOverrideOnUnusedSubtype =
        "public record A { public long X { get; init; } } "
        + "public record Z : A { public override string ToString() { var f = (long x) => x + 1; return \"n\" + f(1); } }";

    [Test]
    public async Task BaseRecordConversion_UncompilableOverrideOnUnconstructedSubtype_Runs() =>
        await Assert.That(Outcome(Program(UncompilableOverrideOnUnusedSubtype, "public string M() { A a = new A(); return \"x\" + a; }")))
            .IsEqualTo("xA { X = 0 }");

    [Test]
    public async Task BaseRecordToString_UncompilableOverrideOnUnconstructedSubtype_Runs() =>
        await Assert.That(Outcome(Program(UncompilableOverrideOnUnusedSubtype, "public string M() { A a = new A(); return a.ToString(); }")))
            .IsEqualTo("A { X = 0 }");

    // Structural guard for the O(subtypes x sites) blow-up originally observed here (300 derived records x 200
    // base-typed conversions compiled in ~7.8 s): both dimensions scale 5x from small to large, so a quadratic
    // emitted tree grows 25x while a linear tree grows 5x.
    [Test]
    public async Task ManyDerivedRecordsManyBaseTypedConversions_CompileStaysLinear() {
        string Records(int count) =>
            DerivedRecords("public record A { public long X { get; init; } } ", count);
        string Body(int conversions) =>
            "public string M() { A a = new A(); string r = \"\"; "
            + string.Concat(Enumerable.Repeat("r = string.Concat(r, a); ", conversions)) + "return r; }";
        var smallCount = EmittedNodeCount(Usings, Records(60) + InlineLambda(Body(40)));
        var largeCount = EmittedNodeCount(Usings, Records(300) + InlineLambda(Body(200)));
        const double linearFactor = 5;
        const double slack = 2.5;
        await Assert.That((double)largeCount)
            .IsLessThanOrEqualTo(smallCount * linearFactor * slack)
            .Because($"emitted tree must stay sub-quadratic: small(60 derived records x 40 conversions)={smallCount} nodes, "
                + $"large(300 derived records x 200 conversions)={largeCount} nodes, linear bound={smallCount * linearFactor * slack}");
    }

    // Blocker 2 (ruling 3 / Roslyn): a derived record synthesizes its own ToString even when its base record declares
    // one (only a sealed base override stops that). The lazy helper's FindUserToString walks to the base record's
    // override (AbiEmitter.Records.cs:876-877), so the object/nested path prints "A!" while the static path prints
    // "B { X = 0 }". Master refused these programs.

    private const string DerivedOfOverridingRecord =
        "public record A { public long X { get; init; } public override string ToString() => \"A!\"; } public record B : A { }";

    [Test]
    public async Task DerivedRecordThroughObject_UsesItsOwnSynthesizedToString() =>
        await Assert.That(Outcome(Program(DerivedOfOverridingRecord, "public string M() { object o = new B(); return \"\" + o; }")))
            .IsEqualTo("B { X = 0 }").Or.IsEqualTo(Refused);

    [Test]
    public async Task DerivedRecordInBaseTypedMember_UsesItsOwnSynthesizedToString() =>
        await Assert.That(Outcome(Program(DerivedOfOverridingRecord + " public record O(A P);", "public string M() => \"\" + new O(new B());")))
            .IsEqualTo("O { P = B { X = 0 } }").Or.IsEqualTo(Refused);

    // Blocker 3 (ruling 2): base.ToString() in a derived record resolves to the base record's synthesized ToString,
    // which is emitted as a virtual dispatch on the runtime type (EmitSynthesizedRecordInvoke ->
    // EmitVirtualRecordToString, AbiEmitter.Records.cs:432-433) and re-enters the derived override until the VM stack
    // overflows. Master refused the program.

    [Test]
    public async Task BaseToString_InDerivedRecord_CallsBaseSynthesizedToStringNonVirtually() =>
        await Assert.That(Outcome(Program(
                "public record A { public long X { get; init; } } "
                + "public record B : A { public long Y { get; init; } public override string ToString() => \"<\" + base.ToString() + \">\"; }",
                "public string M() => \"\" + new B();")))
            .IsEqualTo("<A { X = 0, Y = 0 }>").Or.IsEqualTo(Refused);

    // Blocker 4: a bare `base` used as a value (CS0175 in C#) now compiles as `this` (AbiEmitter.cs:417) and runs.
    // Master refused it.

    [Test]
    public async Task BareBaseAsValue_IsRefusedPositioned() =>
        await Assert.That(Outcome(Program(
                "public class B { public B() { } public override string ToString() => \"B!\"; } "
                + "public class D : B { public D() { } public override string ToString() => \"D!\"; public string G() { object o = base; return \"\" + o; } }",
                "public string M() => new D().G();")))
            .IsEqualTo(Refused);

    // Blocker 5 (ruling 4): own-open generic construction with constructor arguments is not refused
    // (AbiEmitter.cs:455 refuses only zero-argument `new Box<T>()`), and prints the bag text. Master refused both.

    [Test]
    public async Task OwnOpenGenericConstruction_FromInstanceMethodWithArguments_RefusesOrPrintsRoslynName() =>
        await Assert.That(Outcome(Program(
                "public class Box<T> { public T V; public Box(T v) { this.V = v; } public Box<T> Copy() => new Box<T>(this.V); }",
                "public string M() => \"x\" + new Box<long>(1).Copy();")))
            .IsEqualTo("xBox`1[System.Int64]").Or.IsEqualTo(Refused);

    [Test]
    public async Task OwnOpenGenericConstruction_WithNonGenericArgument_RefusesOrPrintsRoslynName() =>
        await Assert.That(Outcome(Program(
                "public class Box<T> { public long N; public Box(long n) { this.N = n; } public static Box<T> Make() => new Box<T>(1); }",
                "public string M() => \"x\" + Box<long>.Make();")))
            .IsEqualTo("xBox`1[System.Int64]").Or.IsEqualTo(Refused);

    // Blocker 6 (round-8 ruling 1, round-10 ruling 3): a `+` chain with a Syntax instance after the first string operand
    // yields an integer (heap-handle arithmetic), not a string. Master also printed a number (9); HEAD prints a
    // different one (11/13), so the result changed without becoming Roslyn's.

    [Test]
    public async Task StringRecordStringChain_ConcatenatesText() =>
        await Assert.That(Outcome(Program("public record R(long N);", "public string M() => \"a\" + new R(1) + \"b\";")))
            .IsEqualTo("aR { N = 1 }b");

    [Test]
    public async Task StringClassClassChain_ConcatenatesText() =>
        await Assert.That(Outcome(Program(
                "public class C { public C() { } public override string ToString() => \"K\"; }",
                "public string M() => \"\" + new C() + new C();")))
            .IsEqualTo("KK");
}
