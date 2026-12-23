using System.Runtime.InteropServices;

using Poly.Grammar;

namespace Poly.Extensions.Dsl;

/// <summary>
/// Language-owned token for the product DSL: the kind plus the half-open source range
/// <c>[Start, Start + Length)</c> into its <see cref="SourceText"/>. Scanning materialises no text: the raw
/// slice is <see cref="Span"/>, a word's text is <see cref="Name"/>, a string literal's decoded value is
/// <see cref="Unescape"/>, and <see cref="Line"/>/<see cref="Col"/> come from the source's line table.
/// Equality is the kind, the range and the <see cref="Source"/> reference.
/// </summary>
/// <remarks>
/// <see cref="Name"/> interns into <see cref="SourceText.Names"/>, which is not thread-safe, so the tokens of
/// one document are read on one thread at a time (each parse owns its <see cref="SourceText"/>).
/// </remarks>
[StructLayout(LayoutKind.Explicit)]
public readonly record struct DslToken : IToken<DslTokenKind> {
    // The scanner tracks line and column as it scans and packs both into the four bytes that
    // would otherwise be padding, so Line/Col need no line-table lookup. Zero means no packed
    // position (a token built through the public constructor, or positions over 65535) and
    // falls back to the source line table.
    [FieldOffset(0)] private readonly DslTokenKind _kind;
    [FieldOffset(4)] private readonly int _start;
    [FieldOffset(8)] private readonly int _length;
    [FieldOffset(12)] private readonly int _lineCol;
    [FieldOffset(16)] private readonly SourceText? _source;

    public DslToken(DslTokenKind Kind, int Start, int Length, SourceText Source) {
        _kind = Kind;
        _start = Start;
        _length = Length;
        _source = Source;
        _lineCol = 0;
    }

    internal DslToken(DslTokenKind kind, int start, int length, SourceText source, int line, int col) {
        _kind = kind;
        _start = start;
        _length = length;
        _source = source;
        _lineCol = line is >= 1 and <= ushort.MaxValue && col is >= 1 and <= ushort.MaxValue
            ? (line << 16) | col
            : 0;
    }

    public DslTokenKind Kind { get => _kind; init => _kind = value; }

    // Changing the range or the source invalidates a packed position; clear it so Line/Col
    // recompute from the source line table.
    public int Start { get => _start; init { _start = value; _lineCol = 0; } }

    public int Length { get => _length; init => _length = value; }

    public SourceText Source { get => _source!; init { _source = value; _lineCol = 0; } }

    public void Deconstruct(out DslTokenKind Kind, out int Start, out int Length, out SourceText Source) {
        Kind = _kind;
        Start = _start;
        Length = _length;
        Source = _source!;
    }

    /// <summary>1-based line of <see cref="Start"/>.</summary>
    public int Line => _lineCol != 0 ? (int)((uint)_lineCol >> 16) : Source.GetLineColumn(Start).Line;

    /// <summary>1-based column of <see cref="Start"/>.</summary>
    public int Col => _lineCol != 0 ? _lineCol & 0xFFFF : Source.GetLineColumn(Start).Col;

    /// <summary>The raw source slice: a string literal keeps its quotes and escapes; empty at end of input.</summary>
    public ReadOnlySpan<char> Span => Source.Text.Span.Slice(Start, Length);

    /// <summary>Whether the raw slice equals <paramref name="text"/> under <paramref name="comparison"/>.</summary>
    public bool TextEquals(ReadOnlySpan<char> text, StringComparison comparison = StringComparison.Ordinal) =>
        Span.Equals(text, comparison);

    /// <summary>
    /// The text of a word token: an identifier is interned once per document (<see cref="SourceText.Names"/>);
    /// a keyword is its canonical spelling, which is its source spelling. Numbers, string literals,
    /// punctuation and end of input are not names and throw, so they never enter the name table.
    /// </summary>
    public string Name() {
        if (Kind == DslTokenKind.Identifier)
            return Source.Names.Intern(Span);
        if (IsWordKind(Kind))
            return DslGrammar.CanonicalText(Kind);
        throw new InvalidOperationException($"Name() reads a word token; this token is {Kind}.");
    }

    /// <summary>
    /// The decoded value of a string literal: the quotes are dropped and <c>\"</c>/<c>\\</c> unescape; any other
    /// backslash is kept, and an unterminated literal runs to end of input. Allocates; throws for other kinds.
    /// </summary>
    public string Unescape() {
        if (Kind != DslTokenKind.StringLiteral)
            throw new InvalidOperationException($"Unescape() reads a string literal; this token is {Kind}.");

        var raw = Span;
        var sb = new StringBuilder(raw.Length);
        for (var i = 1; i < raw.Length; i++) {
            var ch = raw[i];
            if (ch == '"')
                break;
            if (ch == '\\' && i + 1 < raw.Length && raw[i + 1] is '"' or '\\') {
                sb.Append(raw[i + 1]);
                i++;
                continue;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    public bool Equals(DslToken other) =>
        _kind == other._kind
        && _start == other._start
        && _length == other._length
        && ReferenceEquals(_source, other._source);

    public override int GetHashCode() => HashCode.Combine(_kind, _start, _length, _source);

    private static bool IsWordKind(DslTokenKind kind) =>
        kind is not (DslTokenKind.EndOfFile or DslTokenKind.Identifier or DslTokenKind.Number or DslTokenKind.StringLiteral)
        && char.IsLetter(DslGrammar.CanonicalText(kind)[0]);

    // Hand-written so a default token (no Source) prints instead of throwing from Line/Col/Span.
    private bool PrintMembers(StringBuilder builder) {
        builder.Append("Kind = ").Append(Kind)
            .Append(", Start = ").Append(Start)
            .Append(", Length = ").Append(Length);
        if (Source is null || (uint)Start > (uint)Source.Length || (uint)Length > (uint)(Source.Length - Start)) {
            builder.Append(", Source = ").Append(Source is null ? "null" : "out of range");
            return true;
        }
        var line = Line;
        var col = Col;
        builder.Append(", Line = ").Append(line)
            .Append(", Col = ").Append(col)
            .Append(", Span = ").Append(Span);
        return true;
    }
}
