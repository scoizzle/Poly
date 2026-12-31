using Poly.Extensions.CSharp;

namespace Poly.Tests.Grammar;

/// <summary>Focused tokenizer and keyword-grammar coverage for the identifier-parity classes (#1847-#1851).</summary>
public class CSharpTokenizerTests {
    private static List<CSharpToken> Scan(string text) {
        var tokenizer = new CSharpTokenizer(text);
        var tokens = new List<CSharpToken>();
        while (true) {
            var token = tokenizer.Peek(0);
            if (token.Kind == CSharpTokenKind.EndOfFile)
                return tokens;
            tokens.Add(token);
            tokenizer.Consume(1);
        }
    }

    [Test]
    public async Task ContextualKeywords_ScanAsIdentifiers() {
        var tokens = Scan("var await async record get set init yield required");

        await Assert.That(tokens.All(static token => token.Kind == CSharpTokenKind.Identifier)).IsTrue();
        await Assert.That(tokens.Select(static token => token.Text))
            .IsEquivalentTo(["var", "await", "async", "record", "get", "set", "init", "yield", "required"]);
    }

    [Test]
    public async Task ReservedKeywords_ScanAsKeywordKindsNotIdentifiers() {
        var words = new[] {
            "abstract", "checked", "delegate", "event", "explicit", "extern", "fixed", "implicit",
            "lock", "operator", "params", "ref", "sizeof", "stackalloc", "unchecked", "unsafe", "virtual",
        };
        var tokens = Scan(string.Join(' ', words));

        await Assert.That(tokens.All(static token => token.Kind != CSharpTokenKind.Identifier)).IsTrue();
        await Assert.That(tokens.Select(static token => CSharpGrammar.CanonicalText(token.Kind)))
            .IsEquivalentTo(words);
    }

    [Test]
    public async Task InterpolatedForms_ScanWholeWithHoleQuotesAndVerbatimRawDelimiters() {
        var tokens = Scan(""""
            var plain = $"{(name == "a" ? Join.One() : "b")} {value:X8}";
            var atDollar = $@"C:\{Verbatim.Hole()} ""q""";
            var dollarAt = @$"C:\{DollarAt.Hole()}";
            var raw = $$"""{{Raw.Hole("x")}}""";
            """");

        var strings = tokens.Where(static token => token.Kind is
            CSharpTokenKind.InterpolatedStringLiteral
            or CSharpTokenKind.VerbatimInterpolatedStringLiteral
            or CSharpTokenKind.RawInterpolatedStringLiteral).ToArray();
        await Assert.That(strings.Select(static token => token.Kind)).IsEquivalentTo([
            CSharpTokenKind.InterpolatedStringLiteral,
            CSharpTokenKind.VerbatimInterpolatedStringLiteral,
            CSharpTokenKind.VerbatimInterpolatedStringLiteral,
            CSharpTokenKind.RawInterpolatedStringLiteral,
        ]);
        await Assert.That(tokens.Any(static token => token.Kind == CSharpTokenKind.Identifier && token.Text == "Join")).IsFalse();
    }

    [Test]
    public async Task Utf8Suffix_IsFoldedIntoStringLiteral() {
        var tokens = Scan(""""
            "a"u8; @"b"u8; """c"""u8;
            """");

        await Assert.That(tokens.Where(static token => token.Kind == CSharpTokenKind.StringLiteral).Count()).IsEqualTo(3);
        await Assert.That(tokens.Any(static token => token.Kind == CSharpTokenKind.Identifier && token.Text == "u8")).IsFalse();
    }
}