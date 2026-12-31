using Poly.Grammar;

namespace Poly.Extensions.CSharp;

/// <summary>
/// Language-owned C# token: kind + text + source position. Position is
/// language-owned (the engine knows nothing about it), matching
/// <c>DslToken</c>.
/// </summary>
public readonly record struct CSharpToken(CSharpTokenKind Kind, string Text, int Line, int Col) : IToken<CSharpTokenKind> {
    /// <summary>1-based line of the position just past the token's last source character; 0 when unknown.</summary>
    public int EndLine { get; init; }

    /// <summary>1-based column of the position just past the token's last source character; 0 when unknown.</summary>
    public int EndCol { get; init; }

    /// <summary>True when an identifier was spelled with a leading <c>@</c> escape.</summary>
    public bool AtPrefixed { get; init; }
}