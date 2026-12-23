using System.Text;

namespace Poly.Extensions.Ingestion;

/// <summary>
/// A neutral range of bytes in one document: the package-relative path, a 0-based byte offset and a length in bytes.
/// It is a <see cref="SourceSpan"/> form so every fact and ledger entry accepts it, but it carries no line or column:
/// asking one of a byte range throws.
/// </summary>
public sealed record SourceRange : SourceSpan {
    /// <summary>The range of <paramref name="length"/> bytes starting at <paramref name="offset"/> in
    /// <paramref name="document"/>. The offset and length are bytes, never characters or lines.</summary>
    public SourceRange(string document, long offset, long length) : base(document) {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        Offset = offset;
        Length = length;
    }

    public long Offset { get; }
    public long Length { get; }

    public override int Line => throw NoTextPosition();
    public override int Column => throw NoTextPosition();
    public override int EndLine => throw NoTextPosition();
    public override int EndColumn => throw NoTextPosition();

    protected override bool PrintMembers(StringBuilder builder) {
        builder.Append("Document = ").Append(Document)
            .Append(", Offset = ").Append(Offset)
            .Append(", Length = ").Append(Length);
        return true;
    }

    public void Deconstruct(out string Document, out long Offset, out long Length) {
        Document = this.Document;
        Offset = this.Offset;
        Length = this.Length;
    }

    private static InvalidOperationException NoTextPosition() =>
        new("A byte range has no line or column; read its Offset and Length.");
}
