using Poly.AbstractSyntax;

namespace Poly.Extensions.Ingestion;

/// <summary>
/// A range of one document: the package-relative path, a 1-based start, and a 1-based end that is one past the last
/// character. A front end that knows only a start position states an empty range there.
/// </summary>
public sealed record SourceSpan(string Document, int Line, int Column, int EndLine, int EndColumn) {
    public string Document { get; } = PackagePath.Normalize(Document);
    public int Line { get; } = Positive(Line, nameof(Line));
    public int Column { get; } = Positive(Column, nameof(Column));
    public int EndLine { get; } = EndLine >= Line
        ? EndLine : throw new ArgumentOutOfRangeException(nameof(EndLine), EndLine, "A span ends before it starts.");
    public int EndColumn { get; } = EndColumn >= (EndLine == Line ? Column : 1)
        ? EndColumn : throw new ArgumentOutOfRangeException(nameof(EndColumn), EndColumn, "A span ends before it starts.");

    private static int Positive(int value, string name) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, name);
        return value;
    }

    /// <summary>A node's location in <paramref name="document"/>, the path the caller's document table holds at its index;
    /// an empty range when the location has no end.</summary>
    public static SourceSpan From(string document, SourceLocation location) => location.HasEndPosition
        ? new(document, location.Line, location.Column, location.EndLine, location.EndColumn)
        : new(document, location.Line, location.Column, location.Line, location.Column);

    /// <summary>Document order, then position: the order every result lists its records in.</summary>
    internal static int Compare(SourceSpan left, SourceSpan right) {
        var document = string.CompareOrdinal(left.Document, right.Document);
        return document != 0 ? document
            : (left.Line, left.Column, left.EndLine, left.EndColumn)
                .CompareTo((right.Line, right.Column, right.EndLine, right.EndColumn));
    }
}
