using System.Collections.Immutable;

using Poly.Grammar;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>
/// The matcher's view of a document: the tokens from a position the reader sets up to a limit, then the end of the input.
/// The limit keeps one failed item from being scanned past its own end.
/// </summary>
internal sealed class PlSqlTokenWindow(ImmutableArray<PlSqlToken> tokens) : ITokenReader<PlSqlToken, PlSqlTokenKind> {
    private int _position;
    private int _limit;
    private IReadOnlyDictionary<int, PlSqlTokenKind> _kinds = NoKinds;
    private static readonly IReadOnlyDictionary<int, PlSqlTokenKind> NoKinds = new Dictionary<int, PlSqlTokenKind>();

    public void Set(int position, int limit) => (_position, _limit) = (position, limit);

    /// <summary>The kinds the matcher sees instead of the tokens' own, by index; null for none.</summary>
    public void Mark(IReadOnlyDictionary<int, PlSqlTokenKind>? kinds) => _kinds = kinds ?? NoKinds;

    public PlSqlToken Peek(int offset = 0) {
        var index = _position + offset;
        if (index >= _limit)
            return tokens[^1];
        return _kinds.Count > 0 && _kinds.TryGetValue(index, out var kind) ? tokens[index] with { Kind = kind } : tokens[index];
    }

    public void Consume(int count) => _position += count;

    public bool EndOfStream(PlSqlTokenKind kind) => kind == PlSqlTokenKind.EndOfInput;
}
