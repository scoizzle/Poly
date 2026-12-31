namespace Poly.Extensions.CSharp;

/// <summary>Extracts the set of identifier names from one C# document.</summary>
public interface ICSharpIdentifierLexer {
    /// <summary>Every identifier name in <paramref name="text"/>, with a leading <c>@</c> stripped.</summary>
    IReadOnlySet<string> LexIdentifiers(string text, CancellationToken cancellationToken = default);
}
