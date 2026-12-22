namespace Poly.AbstractSyntax;

/// <summary>
/// The 1-based source line and column a front end read a node from, with the end of the node's text and
/// the document it is in when the front end knows them. Carried as data on <see cref="Node.Location"/>;
/// it names where a node came from and never changes what it means. Every field takes part in equality,
/// so the same position in two documents, or two nodes that start together and end apart, are different
/// locations.
/// </summary>
/// <param name="Line">1-based line of the first character.</param>
/// <param name="Column">1-based column of the first character.</param>
/// <param name="EndLine">1-based line of the position just past the last character; 0 when unknown.</param>
/// <param name="EndColumn">1-based column of the position just past the last character; 0 when unknown.</param>
/// <param name="Document">Index in the analyzed document table; 0 when unknown or when there is one document.</param>
public readonly record struct SourceLocation(
    int Line, int Column, int EndLine = 0, int EndColumn = 0, int Document = 0) {
    /// <summary>Whether the end of the text is known; otherwise the location is a start position only.</summary>
    public bool HasEndPosition => EndLine > 0 && EndColumn > 0;

    /// <summary>Whether the location names a document in the analyzed document table.</summary>
    public bool HasDocument => Document > 0;

    /// <summary>This location in the document at <paramref name="document"/>; 0 clears the document.</summary>
    public SourceLocation WithDocument(int document) {
        ArgumentOutOfRangeException.ThrowIfNegative(document);
        return this with { Document = document };
    }

    /// <summary>
    /// The span from this start to the end of <paramref name="end"/>, or to its start when its end is
    /// unknown. Both must be in one document, and the span cannot end before it starts.
    /// </summary>
    public SourceLocation SpanTo(SourceLocation end) {
        if (end.Document != Document)
            throw new ArgumentException($"A span cannot run from {this} to {end}: they are in different documents.", nameof(end));
        var (endLine, endColumn) = end.HasEndPosition ? (end.EndLine, end.EndColumn) : (end.Line, end.Column);
        if (endLine < Line || (endLine == Line && endColumn < Column))
            throw new ArgumentException($"A span cannot run from {this} to {end}: it would end before it starts.", nameof(end));
        return this with { EndLine = endLine, EndColumn = endColumn };
    }

    /// <summary>The start position alone.</summary>
    public void Deconstruct(out int Line, out int Column) => (Line, Column) = (this.Line, this.Column);

    /// <summary><c>line:column</c>, then <c>-line:column</c> for a known end, after <c>#document </c> for a known document.</summary>
    public override string ToString() =>
        (HasDocument ? $"#{Document} " : "") + $"{Line}:{Column}" + (HasEndPosition ? $"-{EndLine}:{EndColumn}" : "");
}