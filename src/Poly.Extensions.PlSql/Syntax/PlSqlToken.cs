using System.Collections.Frozen;

using Poly.Grammar;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// A token: its kind, the source range <c>[Start, Start + Length)</c> and its index in the document's token list, so a
/// matched form knows its token range. No text is copied.
/// </summary>
internal readonly record struct PlSqlToken(PlSqlTokenKind Kind, int Start, int Length, int Index, SourceText Source) : IToken<PlSqlTokenKind> {
    private static readonly FrozenDictionary<string, PlSqlTokenKind>.AlternateLookup<ReadOnlySpan<char>> ReservedWords =
        Enum.GetValues<PlSqlTokenKind>().Where(static kind => kind >= PlSqlTokenKind.All)
            // AT and MINUS share their spelling with a punctuation kind.
            .ToFrozenDictionary(static kind => kind.ToString().TrimEnd('_'), StringComparer.OrdinalIgnoreCase)
            .GetAlternateLookup<ReadOnlySpan<char>>();

    public ReadOnlySpan<char> Text => Source.Text.Span.Slice(Start, Length);

    public bool IsReserved => Kind >= PlSqlTokenKind.All;

    /// <summary>True for an identifier spelled <paramref name="word"/> in any case: a word Oracle does not reserve.</summary>
    public bool IsWord(string word) => Kind == PlSqlTokenKind.Identifier && Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a token that can be a name where nothing says otherwise.</summary>
    public bool IsName => Kind is PlSqlTokenKind.Identifier or PlSqlTokenKind.QuotedIdentifier;

    public static PlSqlTokenKind KindOfWord(ReadOnlySpan<char> word) =>
        ReservedWords.TryGetValue(word, out var kind) ? kind : PlSqlTokenKind.Identifier;

    /// <summary>The name Oracle looks up: upper case, or the exact text of a quoted name. Interned, so names compare ordinally.</summary>
    public string Folded() {
        var text = Text;
        if (Kind == PlSqlTokenKind.QuotedIdentifier)
            return Source.Names.Intern(text[1..^1]);
        var upper = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        text.ToUpperInvariant(upper);
        return Source.Names.Intern(upper);
    }
}
