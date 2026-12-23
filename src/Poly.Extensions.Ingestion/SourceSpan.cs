using Poly.AbstractSyntax;

namespace Poly.Extensions.Ingestion;

/// <summary>
/// A range of one document: the package-relative path, a 1-based start, and a 1-based end that is one past the last
/// character. A front end that knows only a start position states an empty range there. A byte range is the
/// <see cref="SourceRange"/> form; reading a text position from one throws.
/// </summary>
public record SourceSpan {
    /// <summary>A text range in <paramref name="document"/>.</summary>
    public SourceSpan(string Document, int Line, int Column, int EndLine, int EndColumn) {
        this.Document = PackagePath.Normalize(Document);
        this.Line = Positive(Line, nameof(Line));
        this.Column = Positive(Column, nameof(Column));
        this.EndLine = EndLine >= this.Line
            ? EndLine : throw new ArgumentOutOfRangeException(nameof(EndLine), EndLine, "A span ends before it starts.");
        this.EndColumn = EndColumn >= (this.EndLine == this.Line ? this.Column : 1)
            ? EndColumn : throw new ArgumentOutOfRangeException(nameof(EndColumn), EndColumn, "A span ends before it starts.");
    }

    /// <summary>The base of a byte-range form: it has a document and no line or column.</summary>
    private protected SourceSpan(string document) {
        Document = PackagePath.Normalize(document);
    }

    public string Document { get; }
    public virtual int Line { get; }
    public virtual int Column { get; }
    public virtual int EndLine { get; }
    public virtual int EndColumn { get; }

    private static int Positive(int value, string name) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, name);
        return value;
    }

    /// <summary>A node's location in <paramref name="document"/>, the path the caller's document table holds at its index;
    /// an empty range when the location has no end.</summary>
    public static SourceSpan From(string document, SourceLocation location) => location.HasEndPosition
        ? new(document, location.Line, location.Column, location.EndLine, location.EndColumn)
        : new(document, location.Line, location.Column, location.Line, location.Column);

    public void Deconstruct(out string Document, out int Line, out int Column, out int EndLine, out int EndColumn) {
        Document = this.Document;
        Line = this.Line;
        Column = this.Column;
        EndLine = this.EndLine;
        EndColumn = this.EndColumn;
    }

    /// <summary>Document order, then position: the order every result lists its records in.</summary>
    internal static int Compare(SourceSpan left, SourceSpan right) {
        var document = string.CompareOrdinal(left.Document, right.Document);
        if (document != 0)
            return document;
        return (left, right) switch {
            (SourceRange a, SourceRange b) => (a.Offset, a.Length).CompareTo((b.Offset, b.Length)),
            (SourceRange, _) => -1,
            (_, SourceRange) => 1,
            _ => (left.Line, left.Column, left.EndLine, left.EndColumn)
                .CompareTo((right.Line, right.Column, right.EndLine, right.EndColumn)),
        };
    }
}
