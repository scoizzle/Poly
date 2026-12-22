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

    public void Set(int position, int limit) => (_position, _limit) = (position, limit);

    public PlSqlToken Peek(int offset = 0) => _position + offset < _limit ? tokens[_position + offset] : tokens[^1];

    public void Consume(int count) => _position += count;

    public bool EndOfStream(PlSqlTokenKind kind) => kind == PlSqlTokenKind.EndOfInput;
}
