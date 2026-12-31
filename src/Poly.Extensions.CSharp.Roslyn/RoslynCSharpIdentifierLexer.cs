using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Extensions.CSharp;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>Identifier lexer backed by Roslyn <see cref="SyntaxFactory.ParseTokens"/>.</summary>
public sealed class RoslynCSharpIdentifierLexer : ICSharpIdentifierLexer {
    public IReadOnlySet<string> LexIdentifiers(string text, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(text);
        var names = new HashSet<string>(StringComparer.Ordinal);
        AddTokens(SyntaxFactory.ParseTokens(text), names, cancellationToken);
        return names;
    }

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
