namespace Poly.Extensions.CSharp;

/// <summary>Extracts the set of identifier names from one C# document.</summary>
public interface ICSharpIdentifierLexer {
    /// <summary>
    /// Every identifier name in <paramref name="text"/>, with a leading <c>@</c> stripped.
    /// <paramref name="complete"/> is false when the lexer had to fall back to a conservative scan.
    /// </summary>
    IReadOnlySet<string> LexIdentifiers(string text, out bool complete, CancellationToken cancellationToken = default);
}
