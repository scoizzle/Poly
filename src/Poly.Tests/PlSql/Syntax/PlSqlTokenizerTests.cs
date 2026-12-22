using Poly.Extensions.PlSql.Syntax;
using Poly.Grammar;

namespace Poly.Tests.PlSql.Syntax;

/// <summary>
/// Tests the tokenizer directly: literal delimiters and SQL*Plus lines are where a wrong rule silently shifts everything
/// after it, and the tree shows only the consequence.
/// </summary>
public class PlSqlTokenizerTests {
    private static List<PlSqlToken> Tokens(string text) => [.. PlSqlTokenizer.Tokenize(new SourceText(text)).SkipLast(1)];

    private static string Kinds(string text) => string.Join(" ", Tokens(text).Select(static token => $"{token.Kind}:{token.Text}"));

    [Test]
    [Arguments("1..10", "Number:1 DotDot:.. Number:10")]
    [Arguments("1.5e-3 .5 5. 1e5 10f 10D 1e", "Number:1.5e-3 Number:.5 Number:5. Number:1e5 Number:10f Number:10D Number:1 Identifier:e")]
    [Arguments("a:=b=>c**d||e", "Identifier:a Assign::= Identifier:b Arrow:=> Identifier:c Power:** Identifier:d Concat:|| Identifier:e")]
    [Arguments("a<>b!=c^=d~=e<=f>=g", "Identifier:a NotEqual:<> Identifier:b NotEqual:!= Identifier:c NotEqual:^= Identifier:d NotEqual:~= Identifier:e LessOrEqual:<= Identifier:f GreaterOrEqual:>= Identifier:g")]
    [Arguments("<<l>> c%FOUND t@d :b1", "LabelOpen:<< Identifier:l LabelClose:>> Identifier:c Percent:% Identifier:FOUND Identifier:t At:@ Identifier:d Bind::b1")]
    [Arguments("a -- b 'c\nd /* ' \n */ e", "Identifier:a Identifier:d Identifier:e")]
    [Arguments("a / b\n / \nc", "Identifier:a Slash:/ Identifier:b UnitEnd:/ Identifier:c")]
    [Arguments("x &v &&w..y", "Identifier:x Substitution:&v Substitution:&&w. Dot:. Identifier:y")]
    [Arguments("x \"a b\" \"open", "Identifier:x QuotedIdentifier:\"a b\" Unterminated:\"open")]
    [Arguments("x \"\" ` y", "Identifier:x Unknown:\"\" Unknown:` Identifier:y")]
    public async Task Tokenize_Text_GivesTheseTokens(string text, string expected) => await Assert.That(Kinds(text)).IsEqualTo(expected);

    [Test]
    [Arguments("'it''s'", "it's")]
    [Arguments("''", "")]
    [Arguments("''''", "'")]
    [Arguments("N'x'", "x")]
    [Arguments("n'it''s'", "it's")]
    [Arguments("q'[a]b'c]'", "a]b'c")]
    [Arguments("Q'{a'b}'", "a'b")]
    [Arguments("q'(a'b)'", "a'b")]
    [Arguments("q'<a'b>'", "a'b")]
    [Arguments("q'!a'b!'", "a'b")]
    [Arguments("q'|it''s|'", "it''s")]
    [Arguments("q'\"a\"'", "a")]
    [Arguments("q'XabX'", "ab")]
    [Arguments("q''a''", "a")]
    [Arguments("nQ'[x]'", "x")]
    [Arguments("q'[]'", "")]
    public async Task Tokenize_StringLiteral_DecodesToItsCharacters(string text, string value) {
        var token = Tokens(text + ";")[0];
        await Assert.That(token.Kind).IsEqualTo(PlSqlTokenKind.String);
        await Assert.That(token.Length).IsEqualTo(text.Length);
        await Assert.That(PlSqlTokenizer.Decode(token)).IsEqualTo(value);
    }

    [Test]
    public async Task Tokenize_EveryPrintableQuoteDelimiter_Closes() {
        for (var open = '!'; open <= '~'; open++) {
            var close = open switch { '[' => ']', '{' => '}', '(' => ')', '<' => '>', _ => open };
            var tokens = Tokens($"q'{open} '; /* {close}' + 1");
            await Assert.That(tokens.Select(static token => token.Kind))
                .IsEquivalentTo([PlSqlTokenKind.String, PlSqlTokenKind.Plus, PlSqlTokenKind.Number]).Because($"delimiter {open}");
        }
    }

    [Test]
    public async Task Tokenize_Names_FoldUnlessQuoted() {
        var tokens = Tokens("begin Mixed_Name$1# \"Mixed\"");
        await Assert.That(tokens.Skip(1).Select(static token => token.Folded())).IsEquivalentTo(["MIXED_NAME$1#", "Mixed"]);
        await Assert.That(tokens[0].Kind).IsEqualTo(PlSqlTokenKind.Begin);
        await Assert.That(ReferenceEquals(tokens[1].Folded(), tokens[1].Folded())).IsTrue();
    }

    [Test]
    public async Task Tokenize_SqlPlusCommand_ExistsOnlyBetweenUnits() {
        await Assert.That(Kinds("set x -\n y\nbegin\nset\n/\nset z")).IsEqualTo(
            "SqlPlusLine:set x -\n y Begin:begin Identifier:set UnitEnd:/ SqlPlusLine:set z");
        await Assert.That(Kinds("update t\nset a = 1;\nset b")).IsEqualTo(
            "Update:update Identifier:t Identifier:set Identifier:a Equal:= Number:1 Semicolon:; SqlPlusLine:set b");
    }
}
