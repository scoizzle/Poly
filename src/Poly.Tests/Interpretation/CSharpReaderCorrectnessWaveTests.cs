using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Grammar;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Regressions for the C# reader/tokenizer correctness wave (#1296, #1298, #1345,
/// #1346, #1347, #1348): source locations, folded integer literals, member
/// modifiers, escapes, numeric suffixes and ReadUnit diagnostics.
/// </summary>
public class CSharpReaderCorrectnessWaveTests {
    private static GrammarException ReadFailsPositioned(string text) {
        var error = Assert.Throws<FormatException>(() => CSharpLanguage.Read(text));
        var grammar = error as GrammarException
            ?? throw new InvalidOperationException($"Expected a positioned GrammarException, got {error.GetType().Name}.");
        if (grammar.Line <= 0 || grammar.Column <= 0)
            throw new InvalidOperationException($"Expected a positioned error, got '{grammar.Message}'.");
        return grammar;
    }

    private static IEnumerable<Node> Walk(Node node) {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Walk(child))
                yield return descendant;
    }

    // ── #1298: unary minus folded into the two §6.4.5.3 decimal literals ──────

    [Test]
    public async Task UnaryMinus_IntMinLiteral_FoldsToInt() {
        var unit = CSharpLanguage.Read("{ -2147483648; }");
        var constant = (Constant)((Block)unit.TopLevelStatements![0]).Nodes[0];
        await Assert.That(constant.Value).IsEqualTo(int.MinValue);
        await Assert.That(constant.Value).IsTypeOf<int>();
    }

    [Test]
    public async Task UnaryMinus_LongMinLiteral_FoldsToLong() {
        var unit = CSharpLanguage.Read("{ -9223372036854775808; }");
        var constant = (Constant)((Block)unit.TopLevelStatements![0]).Nodes[0];
        await Assert.That(constant.Value).IsEqualTo(long.MinValue);
        await Assert.That(constant.Value).IsTypeOf<long>();
    }

    [Test]
    public async Task UnaryMinus_OtherDecimalLiteral_KeepsItsOwnTyping() {
        var unit = CSharpLanguage.Read("{ -2147483649; -1; }");
        var nodes = ((Block)unit.TopLevelStatements![0]).Nodes;
        var first = (UnaryMinus)nodes[0];
        await Assert.That(((Constant)first.Operand).Value).IsEqualTo(2147483649U);
        await Assert.That(((Constant)first.Operand).Value).IsTypeOf<uint>();
        var second = (UnaryMinus)nodes[1];
        await Assert.That(((Constant)second.Operand).Value).IsEqualTo(1);
    }

    [Test]
    public async Task UnaryMinus_ScriptRun_ReportsCSharpTypes() {
        var intMin = CSharpScript.Run("var x = -2147483648;\nx.GetType() == typeof(int)");
        await Assert.That(intMin.Success).IsTrue().Because(string.Join("; ", intMin.Diagnostics));
        await Assert.That(intMin.Value).IsEqualTo("true");

        var longMin = CSharpScript.Run("var x = -9223372036854775808;\nx.GetType() == typeof(long)");
        await Assert.That(longMin.Success).IsTrue().Because(string.Join("; ", longMin.Diagnostics));
        await Assert.That(longMin.Value).IsEqualTo("true");
    }

    [Test]
    public async Task UnaryMinus_FoldedLiteral_RoundTripsIdempotently() {
        const string text = "class C {\n    long M() { return -2147483648; }\n    long N() => long.MinValue;\n}";
        var printed = CSharpLanguage.Write(CSharpLanguage.Read(text));
        var again = CSharpLanguage.Write(CSharpLanguage.Read(printed));
        await Assert.That(again).IsEqualTo(printed);
        await Assert.That(printed).Contains("-2147483648").And.Contains("long.MinValue");
    }

    // ── #1345: member modifiers ───────────────────────────────────────────────

    [Test]
    [Arguments("class C { protected internal int X; }")]
    [Arguments("class C { private protected int X; }")]
    [Arguments("class C { public private int X; }")]
    [Arguments("class C { public public int X; }")]
    public async Task CompoundOrDuplicateAccessModifiers_FailClosed(string text) =>
        ReadFailsPositioned(text);

    [Test]
    public async Task DefaultAccess_IsPrivateForMembers_AndInternalForTopLevelType() {
        var unit = CSharpLanguage.Read("class C { int X; void M() { } C() { } }");
        var type = unit.Types.Single();
        await Assert.That(type.AccessModifier).IsEqualTo(Poly.Introspection.AccessModifier.Internal);
        await Assert.That(type.Fields!.Single().AccessModifier).IsEqualTo(Poly.Introspection.AccessModifier.Private);
        await Assert.That(type.Methods!.Single().AccessModifier).IsEqualTo(Poly.Introspection.AccessModifier.Private);
        await Assert.That(type.Constructors!.Single().AccessModifier).IsEqualTo(Poly.Introspection.AccessModifier.Private);

        var printed = CSharpLanguage.Write(unit);
        await Assert.That(printed).Contains("internal class C").And.Contains("private int X;")
            .And.Contains("private void M()").And.Contains("private C()");
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
    }

    [Test]
    public async Task ExplicitMemberModifiers_ArePreserved() {
        var unit = CSharpLanguage.Read("class C { protected int X; internal long M() => 1; }");
        var type = unit.Types.Single();
        await Assert.That(type.Fields!.Single().AccessModifier).IsEqualTo(Poly.Introspection.AccessModifier.Protected);
        await Assert.That(type.Methods!.Single().AccessModifier).IsEqualTo(Poly.Introspection.AccessModifier.Internal);
    }

    [Test]
    [Arguments("class C { static C() { } }")]
    [Arguments("class C { Foo() { } }")]
    [Arguments("class C : B { public override int P => 2; }")]
    [Arguments("class C : B { public sealed override int P => 2; }")]
    [Arguments("class C { public sealed int P => 2; }")]
    [Arguments("interface I { static int X = 1; int M(); }")]
    [Arguments("interface I { int X; }")]
    [Arguments("class C { public const int M() => 1; }")]
    [Arguments("class C { public readonly int M() => 1; }")]
    [Arguments("class C { public volatile int P { get; set; } }")]
    public async Task InvalidMemberModifierShapes_FailClosedPositioned(string text) =>
        ReadFailsPositioned(text);

    [Test]
    public async Task AcceptedMethodModifiers_RoundTrip() {
        const string text = "class C : B { public sealed override long M() => 1; public static int X; }";
        var printed = CSharpLanguage.Write(CSharpLanguage.Read(text));
        await Assert.That(printed).Contains("public sealed override long M()")
            .And.Contains("public static int X;");
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
    }

    [Test]
    [Arguments("class C { void M() { int L() => 1; } }")]
    [Arguments("class C { void M() { static int L() => 1; } }")]
    [Arguments("class C { void M() { async System.Threading.Tasks.Task L() { await System.Threading.Tasks.Task.CompletedTask; } } }")]
    [Arguments("{ static int L() => 1; L(); }")]
    public async Task NestedLocalFunctions_RoundTripWithoutAccessModifier(string text) {
        var printed = CSharpLanguage.Write(CSharpLanguage.Read(text));
        await Assert.That(printed).DoesNotContain("public int L").And.DoesNotContain("private int L");
        var again = CSharpLanguage.Write(CSharpLanguage.Read(printed));
        await Assert.That(again).IsEqualTo(printed);
    }

    [Test]
    [Arguments("class C { void M() { [System.Obsolete] int L() => 1; } }")]
    [Arguments("{ [System.Obsolete] static int L() => 1; L(); }")]
    public async Task AttributedLocalFunctions_KeepAttributesAndRoundTrip(string text) {
        var printed = CSharpLanguage.Write(CSharpLanguage.Read(text));
        await Assert.That(printed).Contains("[System.Obsolete]")
            .And.DoesNotContain("public int L").And.DoesNotContain("private int L");
        var again = CSharpLanguage.Write(CSharpLanguage.Read(printed));
        await Assert.That(again).IsEqualTo(printed);
    }

    // ── #1346: char/string escape decoding ────────────────────────────────────

    [Test]
    public async Task UnicodeUEscape_DecodesSurrogatePair() {
        var result = CSharpScript.Run("var s = \"\\U0001F600\";\ns.Length");
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo("2");
    }

    [Test]
    public async Task HexEscape_DecodesOneToFourDigits() {
        var unit = CSharpLanguage.Read("{ \"\\x41\"; \"\\x41A\"; \"\\u0041\"; }");
        var nodes = ((Block)unit.TopLevelStatements![0]).Nodes;
        await Assert.That(((Constant)nodes[0]).Value).IsEqualTo("A");
        await Assert.That(((Constant)nodes[1]).Value).IsEqualTo("\u041A");
        await Assert.That(((Constant)nodes[2]).Value).IsEqualTo("A");
    }

    [Test]
    [Arguments("{ \"\\q\"; }")]
    [Arguments("{ '\\q'; }")]
    [Arguments("{ \"\\u12\"; }")]
    [Arguments("{ \"\\U0001F60\"; }")]
    [Arguments("{ \"\\U00110000\"; }")]
    [Arguments("{ \"\\U0000D800\"; }")]
    [Arguments("{ ''; }")]
    [Arguments("{ 'ab'; }")]
    [Arguments("{ 'a; }")]
    [Arguments("{ \"abc; }")]
    [Arguments("{ '\\U0001F600'; }")]
    [Arguments("{ $\"\\q\"; }")]
    public async Task MalformedEscapesAndCharLiterals_FailClosedPositioned(string text) =>
        ReadFailsPositioned(text);

    [Test]
    public async Task EmptyCharLiteral_ScriptFailsClosed() {
        var result = CSharpScript.Run("char c = '';\nc == '\\''");
        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Diagnostics).IsNotEmpty();
    }

    [Test]
    public async Task ValidCharEscapes_DecodeToTheirRuntimeValues() {
        var unit = CSharpLanguage.Read("{ '\\n'; '\\0'; '\\''; }");
        var nodes = ((Block)unit.TopLevelStatements![0]).Nodes;
        await Assert.That(((Constant)nodes[0]).Value).IsEqualTo('\n');
        await Assert.That(((Constant)nodes[1]).Value).IsEqualTo('\0');
        await Assert.That(((Constant)nodes[2]).Value).IsEqualTo('\'');
    }

    // ── #1347: numeric literal suffixes and TryRead contract ──────────────────

    [Test]
    public async Task SuffixedNumericLiterals_UseCSharpTypes() {
        var unit = CSharpLanguage.Read("{ 4294967296u; 9223372036854775808L; 1u; 1L; 1f; 1d; 1m; }");
        var nodes = ((Block)unit.TopLevelStatements![0]).Nodes;
        await Assert.That(((Constant)nodes[0]).Value).IsEqualTo(4294967296UL);
        await Assert.That(((Constant)nodes[0]).Value).IsTypeOf<ulong>();
        await Assert.That(((Constant)nodes[1]).Value).IsEqualTo(9223372036854775808UL);
        await Assert.That(((Constant)nodes[1]).Value).IsTypeOf<ulong>();
        await Assert.That(((Constant)nodes[2]).Value).IsEqualTo(1U);
        await Assert.That(((Constant)nodes[2]).Value).IsTypeOf<uint>();
        await Assert.That(((Constant)nodes[3]).Value).IsEqualTo(1L);
        await Assert.That(((Constant)nodes[3]).Value).IsTypeOf<long>();
        await Assert.That(((Constant)nodes[4]).Value).IsEqualTo(1f);
        await Assert.That(((Constant)nodes[5]).Value).IsEqualTo(1d);
        await Assert.That(((Constant)nodes[6]).Value).IsEqualTo(1m);
    }

    [Test]
    [Arguments("{ 99999999999999999999; }")]
    [Arguments("{ 1.5L; }")]
    [Arguments("{ 1uu; }")]
    [Arguments("{ 1fm; }")]
    [Arguments("{ 1e999; }")]
    [Arguments("{ 1e40f; }")]
    public async Task MalformedOrOverflowingLiterals_FailClosedPositioned(string text) {
        ReadFailsPositioned(text);
        await Assert.That(CSharpLanguage.TryRead(text) is InvalidCSharp).IsTrue();
    }

    [Test]
    public async Task TryRead_MalformedLiterals_ReturnsInvalidCSharpWithoutThrowing() {
        foreach (var text in new[] { "{ 99999999999999999999; }", "{ 1.5L; }", "{ 1e999; }", "{ 1uu; }" })
            await Assert.That(CSharpLanguage.TryRead(text) is InvalidCSharp).IsTrue();
    }

    // ── #1348: ReadUnit reports the real positioned error ─────────────────────

    [Test]
    public async Task ReadUnit_TypeDeclarationSyntaxError_ReportsRealPosition() {
        var result = CSharpScript.Run("record R(int A) { public int B => A +; } return new R(1).A;");
        await Assert.That(result.Success).IsFalse();
        await Assert.That(string.Join("; ", result.Diagnostics)).Contains("col 37");
    }

    [Test]
    public async Task ReadUnit_StatementSyntaxError_DoesNotShiftForWrapper() {
        var result = CSharpScript.Run("var x = 1 + ;\nx");
        await Assert.That(result.Success).IsFalse();
        await Assert.That(string.Join("; ", result.Diagnostics)).Contains("col 11");
    }

    // ── #1296: nested expression nodes carry their own Location ───────────────

    [Test]
    public async Task NestedExpressionNodes_CarryTheirOwnLocation() {
        const string text = "class C { void M() { return new Q().TakeB(k); } }";
        var unit = CSharpLanguage.Read(text);
        var invoke = Walk(unit).OfType<Invoke>().Single();
        // The invocation span starts at `new` (1-based column 29), not at the statement.
        await Assert.That(invoke.Location).IsEqualTo(new SourceLocation(1, 29, 1, 45));
        var member = (Member)invoke.Delegate;
        await Assert.That(member.Location).IsEqualTo(new SourceLocation(1, 29, 1, 42));
        var @new = (New)member.Value;
        await Assert.That(@new.Location).IsEqualTo(new SourceLocation(1, 29, 1, 36));
        var argument = invoke.Arguments.Single();
        await Assert.That(argument.Location).IsEqualTo(new SourceLocation(1, 43, 1, 44));
    }

    [Test]
    public async Task OperatorAndLiteralNodes_CarryTheirOwnLocation() {
        const string text = "class C { long M() { return 1 + 2 * 3; } }";
        var unit = CSharpLanguage.Read(text);
        var add = Walk(unit).OfType<Add>().Single();
        var multiply = Walk(unit).OfType<Multiply>().Single();
        await Assert.That(add.Location).IsNotNull();
        await Assert.That(multiply.Location).IsNotNull();
        var constants = Walk(unit).OfType<Constant>().ToArray();
        await Assert.That(constants.All(c => c.Location is not null)).IsTrue();
        await Assert.That(constants.Select(c => c.Location).Distinct().Count()).IsEqualTo(3);
    }
}