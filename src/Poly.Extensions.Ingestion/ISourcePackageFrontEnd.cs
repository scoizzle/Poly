using System.Collections.ObjectModel;

namespace Poly.Extensions.Ingestion;

/// <summary>
/// One language's reader of whole packages. Everything above it (a command, a tool, a store) sees only
/// <see cref="SourcePackageRequest"/> and <see cref="IngestResult"/>, so one implementation can replace another for the
/// same language without a caller changing.
/// </summary>
public interface ISourcePackageFrontEnd {
    /// <summary>The language this front end reads (<c>csharp</c>, <c>plsql</c>).</summary>
    string Language { get; }

    /// <summary>
    /// Reads the package. A document or construct it cannot understand is an entry in the result's
    /// <see cref="IngestResult.Coverage"/>, never an exception and never a silent skip.
    /// </summary>
    IngestResult Ingest(SourcePackageRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// What a front end is asked to read, already evaluated by the host: a front end starts no process and searches for no
/// file. The shape is the same for every language; what a reference is and which options exist is the language's.
/// </summary>
public sealed class SourcePackageRequest {
    /// <param name="id">The package's name.</param>
    /// <param name="root">The directory the document paths are relative to.</param>
    /// <param name="documents">The documents to read, relative to <paramref name="root"/>.</param>
    /// <param name="revision">The source revision, when known.</param>
    /// <param name="references">What the package compiles against (assemblies for C#, a schema export for PL/SQL), in order.</param>
    /// <param name="options">The language's own settings by name (<c>LangVersion</c>, <c>DefineConstants</c>).</param>
    /// <param name="contents">Document texts to read instead of the files on disk, keyed by package-relative document
    /// (an unsaved editor buffer); the front end reads these bytes and never opens those files.</param>
    /// <param name="schemaReferences">Schema exports to read alongside the package, normalized and in order.</param>
    public SourcePackageRequest(
        string id, string root, IEnumerable<string> documents, string? revision = null,
        IEnumerable<string>? references = null, IReadOnlyDictionary<string, string>? options = null,
        IReadOnlyDictionary<string, string>? contents = null, IEnumerable<string>? schemaReferences = null) {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(documents);
        Id = id;
        Root = root;
        Documents = [.. documents.Select(PackagePath.Normalize).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        Revision = revision;
        References = [.. references ?? []];
        Options = new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(options ?? ReadOnlyDictionary<string, string>.Empty, StringComparer.Ordinal));
        Contents = new ReadOnlyDictionary<string, string>(NormalizeContents(contents));
        SchemaReferences = [.. (schemaReferences ?? []).Select(static path => {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            return path;
        }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    public string Id { get; }
    public string Root { get; }
    public IReadOnlyList<string> Documents { get; }
    public string? Revision { get; }
    public IReadOnlyList<string> References { get; }
    public IReadOnlyDictionary<string, string> Options { get; }
    public IReadOnlyDictionary<string, string> Contents { get; }
    public IReadOnlyList<string> SchemaReferences { get; }

    private static Dictionary<string, string> NormalizeContents(IReadOnlyDictionary<string, string>? contents) {
        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        if (contents is null)
            return normalized;
        foreach (var (path, text) in contents) {
            ArgumentNullException.ThrowIfNull(text);
            if (!normalized.TryAdd(PackagePath.Normalize(path), text))
                throw new ArgumentException($"Two contents normalize to '{PackagePath.Normalize(path)}'.", nameof(contents));
        }
        return normalized;
    }
}
