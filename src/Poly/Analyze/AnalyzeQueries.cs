using Poly.Extensions.Ingestion;
using Poly.Hosting.Conversions;

namespace Poly.Hosting.Analyze;

/// <summary>What one front end found, and which of its findings the filter matched.</summary>
internal sealed record AnalyzeQueryAnswer(IngestResult Result, IReadOnlyList<AnalysisFinding> Matched);

/// <summary>The one query behind the <c>analyze</c> command and the <c>poly_analyze</c> tool.</summary>
internal sealed class AnalyzeQueries(params IEnumerable<ISourcePackageFrontEnd> frontEnds) {
    private readonly Dictionary<string, ISourcePackageFrontEnd> _frontEnds = frontEnds.ToDictionary(static frontEnd => frontEnd.Language, StringComparer.Ordinal);

    internal async Task<AnalyzeQueryAnswer> RunAsync(PackageInput input, AnalyzeFilter filter, CancellationToken cancellationToken) {
        var (language, request) = await input.ToRequestAsync(cancellationToken);
        try {
            var result = _frontEnds[language].Ingest(request, cancellationToken);
            return new(result, [.. result.Findings.Where(filter.Matches)]);
        }
        catch (ArgumentException ex) when (ex.ParamName == "request") {
            throw new PackageInputException(ex.Message);
        }
    }
}
