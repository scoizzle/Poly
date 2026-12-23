using Poly.Grammar;

namespace Poly.Tests.DomainModeling.Parsing;

/// <summary>
/// The scanner tracks line and column as it scans and carries them on the token; both must agree
/// with <see cref="SourceText.GetLineColumn"/> for every token, including forms that span lines
/// (strings and comments), and tokens built or edited outside the scanner must fall back to it.
/// </summary>
public class DslTokenPositionTests {
    [Test]
    public async Task ScannedToken_LineAndCol_MatchesSourceLineColumn_ForMultilineForms() {
        string[] texts = [
            "domain A\n\nA: entity {\n  N: Text default \"a\\\"b\\\\c\"\n}\n",
            "domain A\n// one\r\n// two\r\n\t\"a\nb\"\r\n",
            "\uFEFF\n\tdomain A\r\n\t\"x\\\"y\" // tail",
            "x \"line1\nline2\nline3\" y",
            "domain A\n// comment at end",
        ];
        var checkedTokens = 0;
        foreach (var text in texts) {
            var source = new SourceText(text);
            var reader = new DslTokenReader(source);
            for (var i = 0; ; i++) {
                var token = reader.Peek(i);
                await Assert.That((token.Line, token.Col)).IsEqualTo(source.GetLineColumn(token.Start));
                checkedTokens++;
                if (token.Kind == DslTokenKind.EndOfFile)
                    break;
            }
        }
        await Assert.That(checkedTokens).IsGreaterThan(20);
    }

    [Test]
    public async Task ScanError_Position_MatchesSourceLineColumn_AfterMultilineForms() {
        (string Text, char Bad)[] cases = [
            ("domain A\n\"line1\nline2\" @\n", '@'),
            ("domain A\r\n// comment\r\n\t\u0661", '\u0661'),
            ("\uFEFF\n\t\"a\nb\" \u200B", '\u200B'),
        ];
        foreach (var (text, bad) in cases) {
            var expected = new SourceText(text).GetLineColumn(text.IndexOf(bad));
            var ex = Assert.Throws<GrammarException>(() => DslSyntaxTree.Parse(text));

            await Assert.That((ex.Line, ex.Column)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task Token_PublicConstructorAndWith_RereadsPositionFromSource() {
        const string text = "domain A\n\nA: entity {\n  N: Text\n}\n";
        var source = new SourceText(text);
        var scanned = new DslTokenReader(source).Peek(0);
        var manual = new DslToken(DslTokenKind.Domain, scanned.Start, scanned.Length, source);

        await Assert.That(manual).IsEqualTo(scanned);
        await Assert.That(manual.GetHashCode()).IsEqualTo(scanned.GetHashCode());
        await Assert.That((manual.Line, manual.Col)).IsEqualTo(source.GetLineColumn(manual.Start));

        var movedStart = text.IndexOf("A: entity", StringComparison.Ordinal);
        var moved = scanned with { Start = movedStart };
        await Assert.That((moved.Line, moved.Col)).IsEqualTo(source.GetLineColumn(movedStart));

        var otherSource = new SourceText("\n\n\n" + text);
        var remapped = scanned with { Source = otherSource };
        await Assert.That((remapped.Line, remapped.Col)).IsEqualTo(otherSource.GetLineColumn(remapped.Start));
    }

    [Test]
    public async Task Token_ColumnPastPackedLimit_FallsBackToLineTable() {
        var text = new string(' ', 70_000) + "domain A";
        var source = new SourceText(text);
        var token = new DslTokenReader(source).Peek(0);

        await Assert.That((token.Line, token.Col)).IsEqualTo((1, 70_001));
        await Assert.That((token.Line, token.Col)).IsEqualTo(source.GetLineColumn(token.Start));
    }
}
