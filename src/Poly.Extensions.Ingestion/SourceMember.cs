namespace Poly.Extensions.Ingestion;

/// <summary>A member a front end or join searched: its package-relative document and qualified member identity.</summary>
public sealed record SourceMember(string Document, string Member) {
    public string Document { get; } = PackagePath.Normalize(Required(Document, nameof(Document)));
    public string Member { get; } = Required(Member, nameof(Member));

    private static string Required(string? value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }
}
