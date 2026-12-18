using System.Runtime.CompilerServices;

using Poly.DomainModeling.Compile;
using Poly.Extensions.CSharp;
using Poly.Extensions.Dsl;
using Poly.Extensions.Storage;
using Poly.DomainModeling.Libraries.Temporal;

namespace Poly.Benchmarks;

/// <summary>
/// The benchmark classes' shared loader: this checkout's root, one corpus document read with the
/// path in every failure, and the authoring session the invoke and analysis cases are built on. It
/// is not parse-specific, so the name does not say Parse.
/// </summary>
public static class BenchmarkSupport {
    /// <summary>The core language plus storage facet and generic persistence libraries over C#'s
    /// explicit target. Core itself holds no storage; the benchmark host composes the default set.</summary>
    public static LibraryCatalog CoreStorageCatalog { get; } = ComposeCoreStorageCatalog();

    private static LibraryCatalog ComposeCoreStorageCatalog() {
        var facets = new StorageFacetLibrary();
        return new LibraryCatalog()
            .With(new TemporalLibrary())
            .With(facets)
            .With(new PersistenceEmitLibrary())
            .WithSeed("authoring", [facets.Id])
            .WithTargetTypeSystem(CSharpTypeSystem.Shared);
    }

    /// <summary>This checkout's root: the parent of the directory holding this file at build time.</summary>
    public static string RepoRoot { get; } = RootOfFile();

    private static string RootOfFile([CallerFilePath] string sourceFile = "") {
        var directory = new DirectoryInfo(Path.GetDirectoryName(sourceFile)!);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Poly.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Poly.slnx not found above BenchmarkSupport.cs.");
    }

    /// <summary>
    /// Reads <paramref name="fullPath"/> for the corpus member <paramref name="relativePath"/>.
    /// Every failure is an <see cref="InvalidOperationException"/> naming the member and the full
    /// path, so a missing or unreadable document names itself instead of surfacing an OS error.
    /// </summary>
    public static string ReadText(string relativePath, string fullPath) {
        if (!File.Exists(fullPath))
            throw new InvalidOperationException($"Corpus document '{relativePath}' does not exist ({fullPath}).");
        try {
            return File.ReadAllText(fullPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
            throw new InvalidOperationException(
                $"Corpus document '{relativePath}' cannot be read ({fullPath}): {exception.Message}", exception);
        }
    }

    /// <summary>Reads a corpus document by repo-relative path and rejects a blank one.</summary>
    public static string ReadDocument(string relativePath) {
        var fullPath = Path.Combine(RepoRoot, relativePath);
        var text = ReadText(relativePath, fullPath);
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException($"Corpus document '{relativePath}' is empty ({fullPath}).");
        return text;
    }

    /// <summary>
    /// The session the invoke and analysis cases are built on: the define gate's authoring
    /// pipeline (<c>LibrarySelection.Load</c> with the authoring pack) with the product implicit set
    /// (<c>storage</c> plus <c>persistence</c>) as the seed when a document lists no
    /// <c>uses</c>, so a bare corpus document gets the same libraries <c>polyc</c> gives it and
    /// a <c>unique</c> property is not DMLIB001 (C-05). Every failure names the document path.
    /// </summary>
    public static DomainSession AuthoringSession(string text, string relativePath) {
        try {
            return DslLibrarySelection.Load(
                DslSyntaxTree.Parse(text),
                new SessionOptions(
                    CoreStorageCatalog,
                    [.. CoreStorageCatalog.Seed("authoring"), PersistenceEmitLibrary.LibraryId]) {
                    Authoring = true,
                    TargetTypeSystem = CSharpTypeSystem.Shared,
                });
        }
        catch (Exception exception) {
            throw new InvalidOperationException(
                $"Corpus document '{relativePath}' does not load ({Path.Combine(RepoRoot, relativePath)}): {exception.Message}",
                exception);
        }
    }
}