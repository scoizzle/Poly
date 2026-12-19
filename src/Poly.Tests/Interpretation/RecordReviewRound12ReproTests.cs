using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-12 review repros for slice 16b2, held to the coordinator's round-11 rulings (one lazy helper, ONE
/// uniform bag-text fallback that never refuses, record base.ToString non-virtual, own-open forwarding prints Roslyn's
/// value or refuses, + chains follow C# concatenation) and the standing rule that a program that runs on master is
/// never newly refused.</summary>
public class RecordReviewRound12ReproTests {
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

    private static string Outcome(Func<VmProgram> compile) {
        VmProgram program;
        try {
            program = compile();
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

    private static string Outcome(string source) => Outcome(() => Compile(source));

    private static string Program(string types, string body) =>
        types + " public class H { public H() { } " + body + " } new H().M();";

    // Blocker 1 (ruling 7 + never newly refused): a `+` chain with a `null` literal operand no longer reaches the
    // string-concatenation rewrite. CanParticipateInStringConcat (SyntaxTypeCompatibilityAnalyzer.cs:960-966) needs an
    // operand definition for every leaf, `null` has none, and the old `left/right is string` rule that master used was
    // deleted from CheckOperator (the new branch is :176-183), so the chain falls to integer arithmetic: "cannot resolve the integer width of 'null'".
    // Master and Roslyn print the values below.

    [Test]
    public async Task StringNullStringChain_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program("", "public string M() => \"a\" + null + \"b\";"))).IsEqualTo("ab");

    [Test]
    public async Task StringVariableNullStringChain_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program("", "public string M() { string s = \"x\"; return s + null + \"b\"; }"))).IsEqualTo("xb");

    [Test]
    public async Task StringNullNumberChain_RunsAsOnMaster() =>
        await Assert.That(Outcome(Program("", "public string M() => \"a\" + null + 1;"))).IsEqualTo("a1");

    // Blocker 2 (ruling 2): a direct `z.ToString()` on a Syntax class whose override cannot compile refuses at
    // dispatch, while `"a" + z`, `$"{z}"`, `object.ToString()` and the record direct call all give the bag text.
    // Master printed the bag text here, so this is also a newly refused program.

    [Test]
    public async Task ClassDirectToString_UncompilableOverride_UsesUniformFallback() =>
        await Assert.That(Outcome(Program(
                "public class Z { public Z() { } public override string ToString() { var f = (long x) => x + 1; return \"n\" + f(1); } }",
                "public string M() { Z z = new Z(); return z.ToString(); }")))
            .IsEqualTo(MasterBagText);

    // Blocker 3 (ruling 4): base.ToString() in a derived record whose base record declares its own ToString resolves to
    // that AstMethodDefinition, which TryEmitRecordVirtualInvoke sends to the virtual helper
    // (AbiEmitter.Records.cs:599-604, EmitRecordHelperToStringInvoke) without checking for a `base` receiver. The helper
    // dispatches on the runtime type back into the derived override until the VM stack overflows. Master refused.

    [Test]
    public async Task RecordBaseToString_BaseRecordDeclaresOverride_CallsItNonVirtually() =>
        await Assert.That(Outcome(Program(
                "public record A { public long X { get; init; } public override string ToString() => \"A!\"; } "
                + "public record B : A { public override string ToString() => \"<\" + base.ToString() + \">\"; }",
                "public string M() => \"\" + new B();")))
            .IsEqualTo("<A!>").Or.IsEqualTo(Refused);

    [Test]
    public async Task RecordBaseToString_IntermediateRecordDeclaresOverride_CallsItNonVirtually() =>
        await Assert.That(Outcome(Program(
                "public record A { public long X { get; init; } } public record B : A { public override string ToString() => \"B!\"; } "
                + "public record C : B { public override string ToString() => \"<\" + base.ToString() + \">\"; }",
                "public string M() => new C().ToString();")))
            .IsEqualTo("<B!>").Or.IsEqualTo(Refused);

    // Blocker 4 (ruling 6): the kept own-generic factory forwarding (master's V4_SyntaxGeneric_* AST tests,
    // AbiEmitter.cs:454-459 IsOwnGenericFactoryForwarding) builds an instance whose string is the bag text at every site.
    // Roslyn prints "Sample.Box`1[System.Int64]".

    private static TypeDefinitionNode ForwardingBox() {
        var t = new NamedTypeReference("T");
        var value = new Parameter("value", t);
        return new TypeDefinitionNode(
            "Box",
            "Sample",
            GenericParameters: [new Parameter("T")],
            Properties: [new PropertyDefinitionNode("Value", t)],
            Constructors: [
                new ConstructorDefinitionNode(
                    [value],
                    new Block([new Assignment(new Member(new ThisReference(), "Value"), value)]))
            ],
            Methods: [
                new MethodDefinitionNode(
                    "Of",
                    new NamedTypeReference("Box", "Sample", TypeArguments: [new NamedTypeReference("T")]),
                    Parameters: [value],
                    Body: new New(
                        new NamedTypeReference("Box", "Sample", TypeArguments: [new NamedTypeReference("T")]),
                        value),
                    IsStatic: true)
            ]);
    }

    private static string ForwardingOutcome(Func<Node, Node> site) {
        var analyzer = new TypeDefinitionNodeAnalyzer();
        var context = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        analyzer.Analyze(context, ForwardingBox());
        var source = context.Declarations();
        var boxLong = new NamedTypeReference("Box", "Sample", TypeArguments: [TypeReference.To(typeof(long))]);
        var made = new Invoke(new Member(boxLong, "Of"), new Constant(42L));
        try {
            var program = CSharpInterpreter.Compile(site(made), source);
            using var exec = CSharpInterpreter.Execute(program);
            return exec.GetValue<string>() ?? "<null>";
        }
        catch (VmCompileRejectedException e) {
            return e.At is null ? Unpositioned : Refused;
        }
    }

    [Test]
    public async Task OwnGenericFactoryForwarding_ToString_PrintsRoslynNameOrRefuses() =>
        await Assert.That(ForwardingOutcome(made => new Invoke(new Member(made, "ToString"))))
            .IsEqualTo("Sample.Box`1[System.Int64]").Or.IsEqualTo(Refused);

    [Test]
    public async Task OwnGenericFactoryForwarding_Concatenation_PrintsRoslynNameOrRefuses() =>
        await Assert.That(ForwardingOutcome(made => new Add(new Constant("x"), made)))
            .IsEqualTo("xSample.Box`1[System.Int64]").Or.IsEqualTo(Refused);
}
