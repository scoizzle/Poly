using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Extensions.CSharp;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>Identifier lexer backed by Roslyn <see cref="SyntaxFactory.ParseTokens"/>.</summary>
public sealed class RoslynCSharpIdentifierLexer : ICSharpIdentifierLexer {
    public IReadOnlySet<string> LexIdentifiers(string text, out bool complete, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(text);
        if (RoslynNesting.ExceedsLimit(text)) {
            complete = false;
            var fallback = new HashSet<string>(StringComparer.Ordinal);
            AddRawIdentifiers(text, fallback);
            return fallback;
        }
        complete = true;
        var names = new HashSet<string>(StringComparer.Ordinal);
        AddTokens(SyntaxFactory.ParseTokens(text), names, cancellationToken);
        return names;
    }

    /// <summary>Conservative whole-file identifier scan used when Roslyn lexing is too deep to be safe.</summary>
    private static void AddRawIdentifiers(string text, HashSet<string> names) {
        var index = 0;
        while (index < text.Length) {
            var current = text[index];
            if (IsIdentifierStart(current) || (current == '@' && index + 1 < text.Length && IsIdentifierStart(text[index + 1]))) {
                if (current == '@')
                    index++;
                var start = index;
                if (index < text.Length && IsIdentifierStart(text[index])) {
                    index++;
                    while (index < text.Length && IsIdentifierPart(text[index]))
                        index++;
                    names.Add(text[start..index]);
                }
                continue;
            }
            index++;
        }
    }

    private static bool IsIdentifierStart(char value) => char.IsLetter(value) || value == '_';

    private static bool IsIdentifierPart(char value) => char.IsLetterOrDigit(value) || value == '_';

    private static void AddTokens(IEnumerable<SyntaxToken> tokens, HashSet<string> names, CancellationToken cancellationToken) {
        foreach (var token in tokens) {
            cancellationToken.ThrowIfCancellationRequested();
            AddDisabledText(token.LeadingTrivia, names, cancellationToken);
            AddDisabledText(token.TrailingTrivia, names, cancellationToken);
            if (token.IsKind(SyntaxKind.IdentifierToken)) {
                var name = token.ValueText;
                if (name.Length > 0)
                    names.Add(name);
                continue;
            }
            if (token.IsKind(SyntaxKind.InterpolatedStringToken)) {
                var expression = SyntaxFactory.ParseExpression(token.Text);
                AddTokens(expression.DescendantTokens(), names, cancellationToken);
            }
        }
    }

    private static void AddDisabledText(SyntaxTriviaList trivia, HashSet<string> names, CancellationToken cancellationToken) {
        foreach (var item in trivia) {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.IsKind(SyntaxKind.DisabledTextTrivia))
                AddTokens(SyntaxFactory.ParseTokens(item.ToFullString()), names, cancellationToken);
        }
    }
}
