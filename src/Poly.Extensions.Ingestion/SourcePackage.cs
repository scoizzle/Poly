namespace Poly.Extensions.Ingestion;

/// <summary>One document a front end read: its package-relative path and the SHA-256 of its bytes, in lowercase hex.</summary>
public sealed record SourceDocument(string Path, string Sha256) {
    public string Path { get; } = PackagePath.Normalize(Path);
    public string Sha256 { get; } = Sha256 is { Length: 64 } && Sha256.All(char.IsAsciiHexDigit)
        ? Sha256.ToLowerInvariant()
        : throw new ArgumentException("A SHA-256 is 64 hexadecimal digits.", nameof(Sha256));
}

/// <summary>
/// The package a front end read: what it is, where it came from and which documents it holds, in path order.
/// <see cref="Root"/> and <see cref="Revision"/> say where and when it was read and are never part of a fact's identity.
/// </summary>
public sealed class SourcePackage {
    public SourcePackage(string id, string language, string root, string? revision, IEnumerable<SourceDocument> documents) {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(documents);
        Id = id;
        Language = language;
        Root = root;
        Revision = revision;
        Documents = [.. documents.OrderBy(static document => document.Path, StringComparer.Ordinal)];
        for (var i = 1; i < Documents.Count; i++) {
            if (Documents[i].Path == Documents[i - 1].Path)
                throw new ArgumentException($"The package lists '{Documents[i].Path}' twice.", nameof(documents));
        }
    }

    public string Id { get; }
    public string Language { get; }
    public string Root { get; }
    public string? Revision { get; }
    public IReadOnlyList<SourceDocument> Documents { get; }
}
