using Poly.Extensions.Ingestion;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>Reads a C# package with the C# compiler's own binder.</summary>
public sealed class RoslynCSharpFrontEnd : ISourcePackageFrontEnd {
    public string Language => "csharp";

    public IngestResult Ingest(SourcePackageRequest request, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(request);
        return new(
            new SourcePackage(request.Id, Language, request.Root, request.Revision, []), "csharp-roslyn@0", [],
            new CoverageLedger(request.Documents.Select(static path =>
                new CoverageLedgerEntry(CoverageEntryKind.DocumentNotRead, "document", "unsupported", path))));
    }
}
