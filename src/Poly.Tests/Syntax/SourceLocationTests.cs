using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Extensions.CSharp;
using Poly.Extensions.Dsl;

using Add = Poly.AbstractSyntax.Nodes.Add;
using Multiply = Poly.AbstractSyntax.Nodes.Multiply;
using Subtract = Poly.AbstractSyntax.Nodes.Subtract;

namespace Poly.Tests.Syntax;

/// <summary>
/// <see cref="SourceLocation"/> carries a start, an optional end and an optional document, and the front ends
/// fill the end: the text between a node's start and end is the text the node was read from.
/// </summary>
public class SourceLocationTests {
    // ── the value ─────────────────────────────────────────────────────────────

    [Test]
    public async Task StartOnly_KeepsConstructionEqualityAndDeconstruction() {
        var location = new SourceLocation(3, 5);

        await Assert.That(location).IsEqualTo(new SourceLocation(3, 5));
        await Assert.That(location.GetHashCode()).IsEqualTo(new SourceLocation(3, 5).GetHashCode());
        await Assert.That(location).IsNotEqualTo(new SourceLocation(3, 6));
        await Assert.That(location).IsEqualTo(new SourceLocation(3, 5, 0, 0, 0));
        await Assert.That(location.HasEndPosition).IsFalse();
        await Assert.That(location.HasDocument).IsFalse();
        var (line, column) = location;
        await Assert.That((line, column)).IsEqualTo((3, 5));
    }

    [Test]
    public async Task EndAndDocument_RoundTripAndTakePartInEquality() {
        var location = new SourceLocation(3, 5, 4, 9, 2);

        var (line, column, endLine, endColumn, document) = location;
        await Assert.That((line, column, endLine, endColumn, document)).IsEqualTo((3, 5, 4, 9, 2));
        await Assert.That(location.HasEndPosition).IsTrue();
        await Assert.That(location.HasDocument).IsTrue();
        await Assert.That(location).IsEqualTo(new SourceLocation(3, 5, 4, 9, 2));
        SourceLocation[] distinct = [
            location, new(3, 5), location with { EndLine = 5 }, location with { EndColumn = 10 }, location with { Document = 3 },
        ];
        await Assert.That(distinct.ToHashSet().Count).IsEqualTo(distinct.Length);
    }

    [Test]
    [Arguments(3, 5, 0, 0, 0, "3:5")]
    [Arguments(3, 5, 4, 9, 0, "3:5-4:9")]
    [Arguments(3, 5, 0, 0, 2, "#2 3:5")]
    [Arguments(3, 5, 4, 9, 2, "#2 3:5-4:9")]
    public async Task ToString_ShowsOnlyWhatIsKnown(int line, int column, int endLine, int endColumn, int document, string expected) =>
        await Assert.That(new SourceLocation(line, column, endLine, endColumn, document).ToString()).IsEqualTo(expected);

    [Test]
    public async Task WithDocument_SetsAndClearsTheDocument() {
        var location = new SourceLocation(3, 5, 4, 9);

        await Assert.That(location.WithDocument(2)).IsEqualTo(new SourceLocation(3, 5, 4, 9, 2));
        await Assert.That(location.WithDocument(2).WithDocument(0)).IsEqualTo(location);
        await Assert.That(() => location.WithDocument(-1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task SpanTo_RunsToTheEndOfTheOther_OrToItsStartWhenItHasNoEnd() {
        var start = new SourceLocation(3, 5, 3, 7, 2);

        await Assert.That(start.SpanTo(new(4, 1, 4, 9, 2))).IsEqualTo(new SourceLocation(3, 5, 4, 9, 2));
        await Assert.That(start.SpanTo(new(4, 1, Document: 2))).IsEqualTo(new SourceLocation(3, 5, 4, 1, 2));
        await Assert.That(start.SpanTo(start)).IsEqualTo(start);
    }

    [Test]
    public async Task SpanTo_AnotherDocumentOrAnEarlierEnd_Throws() {
        var start = new SourceLocation(3, 5, 3, 7, 2);

        await Assert.That(() => start.SpanTo(new(4, 1, 4, 9, 1))).Throws<ArgumentException>();
        await Assert.That(() => start.SpanTo(new(3, 1, 3, 4, 2))).Throws<ArgumentException>();
        await Assert.That(() => start.SpanTo(new(2, 9, 2, 12, 2))).Throws<ArgumentException>();
    }

    // ── C# tokens and nodes ───────────────────────────────────────────────────

    [Test]
    public async Task CSharpTokens_EndAfterTheirSourceSpelling() {
        // The token text is the decoded value, so its length is not the source length.
        const string text = "@if >>= \"a\\n\" @\"x\ny\" 0x1F 'c'\n  $\"{b}\" ??=";
        string[] expected = ["@if", ">", ">=", "\"a\\n\"", "@\"x\ny\"", "0x1F", "'c'", "$\"{b}\"", "??=", ""];
        var reader = new CSharpTokenizer(text);

        for (var i = 0; i < expected.Length; i++) {
            var token = reader.Peek(i);
            await Assert.That(Slice(text, new SourceLocation(token.Line, token.Col, token.EndLine, token.EndCol))).IsEqualTo(expected[i]);
        }
        await Assert.That(reader.Peek(expected.Length - 1).Kind).IsEqualTo(CSharpTokenKind.EndOfFile);
    }

    [Test]
    public async Task CSharpNodes_SpanTheTextTheyWereReadFrom() {
        const string text = "class C {\n  int M() {\n    return a + b * 2\n      - c.D(e)[0];\n  }\n}";
        var nodes = Walk(CSharpLanguage.Read(text)).ToList();

        await Assert.That(Slice(text, nodes.OfType<Return>().Single())).IsEqualTo("return a + b * 2\n      - c.D(e)[0];");
        await Assert.That(Slice(text, nodes.OfType<Subtract>().Single())).IsEqualTo("a + b * 2\n      - c.D(e)[0]");
        // Each step of a left-associative or postfix chain ends at its own last operand, not at the chain's end.
        await Assert.That(Slice(text, nodes.OfType<Add>().Single())).IsEqualTo("a + b * 2");
        await Assert.That(Slice(text, nodes.OfType<Multiply>().Single())).IsEqualTo("b * 2");
        await Assert.That(Slice(text, nodes.OfType<IndexAccess>().Single())).IsEqualTo("c.D(e)[0]");
        await Assert.That(Slice(text, nodes.OfType<Invoke>().Single())).IsEqualTo("c.D(e)");
        await Assert.That(Slice(text, nodes.OfType<Member>().Single())).IsEqualTo("c.D");
        await Assert.That(nodes.OfType<Variable>().Select(v => Slice(text, v))).IsEquivalentTo(["a", "b", "c", "e"]);
    }

    [Test]
    public async Task CSharpShiftChain_EachStepEndsAtItsOwnOperand() {
        const string text = "class C { int M() { return a << 1 >> 2; } }";
        var nodes = Walk(CSharpLanguage.Read(text)).ToList();

        await Assert.That(Slice(text, nodes.OfType<ShiftLeft>().Single())).IsEqualTo("a << 1");
        await Assert.That(Slice(text, nodes.OfType<ShiftRight>().Single())).IsEqualTo("a << 1 >> 2");
    }

    [Test]
    public async Task CSharpConditionalAccess_SpansTheWholeChain() {
        const string text = "class C { object M() { return a?.B.C; } }";
        var nodes = Walk(CSharpLanguage.Read(text)).ToList();

        await Assert.That(Slice(text, nodes.OfType<Conditional>().Single())).IsEqualTo("a?.B.C");
        await Assert.That(nodes.OfType<Member>().Select(m => Slice(text, m))).IsEquivalentTo(["a?.B.C", "a?.B"]);
    }

    [Test]
    [Arguments("(a).B", "(a).B")]
    [Arguments("(a + b).B", "(a + b).B")]
    [Arguments("((a)).B.C", "((a)).B.C", "((a)).B")]
    [Arguments("(a)?.B.C", "(a)?.B.C", "(a)?.B")]
    public async Task CSharpPostfixOnParentheses_IncludesTheOpeningParenthesis(string expression, params string[] members) {
        var text = $"class C {{ object M() {{ return {expression}; }} }}";
        var nodes = Walk(CSharpLanguage.Read(text)).ToList();

        await Assert.That(nodes.OfType<Member>().Select(m => Slice(text, m))).IsEquivalentTo(members);
        await Assert.That(nodes.OfType<Conditional>().Select(c => Slice(text, c)).All(slice => slice == expression)).IsTrue();
    }

    [Test]
    public async Task CSharpInterpolationHole_IsPlacedInTheFile() {
        const string text = "class C {\n  string M() { return $\"n: {a + b}\"; }\n}";
        var nodes = Walk(CSharpLanguage.Read(text)).ToList();

        await Assert.That(Slice(text, nodes.OfType<Add>().Single())).IsEqualTo("a + b");
        await Assert.That(nodes.OfType<Variable>().Select(v => Slice(text, v))).IsEquivalentTo(["a", "b"]);
    }

    // ── DSL nodes ─────────────────────────────────────────────────────────────

    [Test]
    public async Task DslExpressions_SpanTheTextTheyWereReadFrom() {
        const string text = "clamp(12.5, 3)\n  + match { a > 1 -> 7,\n else -> 9 }";
        var nodes = Walk(DslExpressionFragment.ParseExpressionFragment(text)).ToList();

        await Assert.That(Slice(text, nodes.OfType<FunctionCall>().Single())).IsEqualTo("clamp(12.5, 3)");
        await Assert.That(Slice(text, nodes.OfType<MatchExpr>().Single())).IsEqualTo("match { a > 1 -> 7,\n else -> 9 }");
        await Assert.That(nodes.OfType<Literal>().Select(l => Slice(text, l))).IsEquivalentTo(["12.5", "3", "1", "7", "9"]);
    }

    [Test]
    public async Task DslEffects_SpanTheTextTheyWereReadFrom() {
        const string text = """
            domain D
            E: entity {
              N: Number
              A: action {
                assign N to 1 + 2
                if (N > 1) { assign N to 2 }
                else if (N > 2) { assign N to 3 }
                else { assign N to 4 }
              }
            }
            """;
        var changes = new PolyDslParser(text, TestCatalogs.Core.Authoring).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, Poly.DomainModeling.DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes);
        var effects = result.Root!.Types.OfType<Entity>().Single().Actions.Single().Effects;
        var outer = (ConditionalEffect)effects[1];
        var inner = (ConditionalEffect)outer.ElseEffects!.Single();

        await Assert.That(Slice(text, effects[0])).IsEqualTo("assign N to 1 + 2");
        await Assert.That(Slice(text, outer)).StartsWith("if (N > 1)").And.EndsWith("else { assign N to 4 }");
        await Assert.That(Slice(text, inner)).StartsWith("if (N > 2)").And.EndsWith("else { assign N to 4 }");
        await Assert.That(Slice(text, outer.ThenEffects.Single())).IsEqualTo("assign N to 2");
        await Assert.That(Slice(text, inner.ElseEffects!.Single())).IsEqualTo("assign N to 4");
    }

    private static string Slice(string text, Node node) =>
        Slice(text, node.Location ?? throw new InvalidOperationException($"{node.GetType().Name} has no location."));

    private static string Slice(string text, SourceLocation location) {
        if (!location.HasEndPosition)
            throw new InvalidOperationException($"{location} has no end.");
        return text[Offset(location.Line, location.Column)..Offset(location.EndLine, location.EndColumn)];

        int Offset(int line, int column) =>
            text.Split('\n').Take(line - 1).Sum(l => l.Length + 1) + column - 1;
    }

    private static IEnumerable<Node> Walk(Node root) => root.Children.SelectMany(Walk).Prepend(root);
}