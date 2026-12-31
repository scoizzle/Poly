using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

using Poly.Extensions.Ingestion;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>The files, trees and references one package request loads, with what could not be read.</summary>
internal sealed record RoslynPackageLoad(
    IReadOnlyList<SourceDocument> Documents,
    IReadOnlyList<SyntaxTree> Trees,
    IReadOnlyList<AssemblyMetadata> References,
    IReadOnlyList<CoverageLedgerEntry> Ledger);

/// <summary>
/// The one loader behind <see cref="RoslynCSharpFrontEnd"/> and the read-only review queries: it
/// reads the request's documents and references, parses with the request's options and builds the
/// compilation, so analyzer and query see the same trees and metadata.
/// </summary>
internal static class RoslynPackageLoader {
    public static RoslynPackageLoad Load(SourcePackageRequest request, CancellationToken cancellationToken) {
        var settings = CompilationSettings.Read(request);
        var ledger = new List<CoverageLedgerEntry>();
        var documents = new List<SourceDocument>();
        var trees = new List<SyntaxTree>();
        foreach (var unsupported in settings.UnsupportedDocuments)
            ledger.Add(new CoverageLedgerEntry(CoverageEntryKind.DocumentNotRead, "razor", "unsupported", unsupported));
        foreach (var excluded in settings.ExcludedInputs)
            ledger.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, excluded, "outside-root"));
        foreach (var path in request.Documents) {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes;
            try {
                bytes = request.Contents.TryGetValue(path, out var content)
                    ? Encoding.UTF8.GetBytes(content)
                    : File.ReadAllBytes(Path.Combine(request.Root, path));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                ledger.Add(new(CoverageEntryKind.DocumentNotRead, "document", CodeOf(exception), path));
                continue;
            }
            documents.Add(new(path, Convert.ToHexStringLower(SHA256.HashData(bytes))));
            if (RoslynNesting.ExceedsLimit(Encoding.UTF8.GetString(bytes))) {
                ledger.Add(new(CoverageEntryKind.ConstructNotWalked, "document", "too-complex", path));
                continue;
            }
            var tree = CSharpSyntaxTree.ParseText(SourceText.From(bytes, bytes.Length), settings.Parse, path, cancellationToken);
            if (RoslynSyntaxDepth.ExceedsLimit(tree.GetRoot(cancellationToken), cancellationToken)) {
                ledger.Add(new(CoverageEntryKind.ConstructNotWalked, "document", "too-complex", path));
                continue;
            }
            trees.Add(tree);
        }

        var references = new List<AssemblyMetadata>();
        try {
            foreach (var path in request.References) {
                cancellationToken.ThrowIfCancellationRequested();
                if (LoadReference(path, out var code) is { } metadata)
                    references.Add(metadata);
                else
                    ledger.Add(new(CoverageEntryKind.ReferenceUnresolved, Path.GetFileName(path) is { Length: > 0 } name ? name : "reference", code));
            }
        }
        catch {
            foreach (var reference in references)
                reference.Dispose();
            throw;
        }
        return new(documents, trees, references, ledger);
    }

    public static CSharpCompilation Compile(
        SourcePackageRequest request,
        IReadOnlyList<SyntaxTree> trees,
        IReadOnlyList<AssemblyMetadata> references,
        CancellationToken cancellationToken) {
        var settings = CompilationSettings.Read(request);
        var output = settings.OutputKind ?? (trees.Any(tree =>
                ((CompilationUnitSyntax)tree.GetRoot(cancellationToken)).Members.Any(static member => member is GlobalStatementSyntax))
            ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary);
        IEnumerable<SyntaxTree> sources = settings.GlobalUsings.Length == 0
            ? trees : [.. trees, CSharpSyntaxTree.ParseText(settings.GlobalUsings, settings.Parse, cancellationToken: cancellationToken)];
        // The id is the assembly's name, so a reference's InternalsVisibleTo applies; a name cannot hold a path character.
        return CSharpCompilation.Create(
            settings.AssemblyName is { Length: > 0 } assemblyName ? assemblyName : request.Id.Replace('/', '_').Replace('\\', '_').Replace(':', '_').Trim(),
            sources, references.Select(static metadata => metadata.GetReference()),
            new CSharpCompilationOptions(output, allowUnsafe: true, nullableContextOptions: settings.Nullable));
    }

    internal static AssemblyMetadata? LoadReference(string path, out string code) {
        code = "not-an-assembly";
        try {
            // Into memory, so a build can replace the file while it is read.
            var image = ImmutableCollectionsMarshal.AsImmutableArray(File.ReadAllBytes(path));
            using (var reader = new PEReader(image)) {
                if (!reader.HasMetadata || !reader.GetMetadataReader().IsAssembly)
                    return null;
            }
            return AssemblyMetadata.CreateFromImage(image);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
            code = CodeOf(exception);
            return null;
        }
        catch (Exception exception) when (exception is BadImageFormatException or ArgumentException) {
            return null;
        }
    }

    private static string CodeOf(Exception exception) =>
        exception is FileNotFoundException or DirectoryNotFoundException ? "not-found" : "unreadable";
}
