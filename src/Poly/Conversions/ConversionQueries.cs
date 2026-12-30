using Poly.Diagnostics;
using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Hosting.Conversions;

/// <summary>A path, project or option value that gives no package: a caller's error, never a defect.</summary>
internal class PackageInputException(string message) : Exception(message);

/// <summary>What one front end found, and which of its conversions the filter matched.</summary>
internal sealed record ConversionAnswer(IngestResult Result, IReadOnlyList<ConversionFact> Matched);

/// <summary>The one query behind the <c>conversions</c> command; the removed <c>poly_conversions</c> MCP tool used it too.</summary>
internal sealed class ConversionQueries(params IEnumerable<ISourcePackageFrontEnd> frontEnds) {
    private readonly Dictionary<string, ISourcePackageFrontEnd> _frontEnds = frontEnds.ToDictionary(static frontEnd => frontEnd.Language, StringComparer.Ordinal);

    internal async Task<ConversionAnswer> RunAsync(PackageInput input, ConversionFilter filter, CancellationToken cancellationToken) {
        using var span = PolyTracing.Start("query.conversions");
        span?.SetTag("path", input.Path);
        try {
            var answer = await RunCoreAsync(input, filter, cancellationToken).ConfigureAwait(false);
            span?.SetTag("language", answer.Result.Producer);
            span?.SetTag("conversions", answer.Matched.Count);
            span?.SetTag("coverage.entries", answer.Result.Coverage.Entries.Count);
            return answer;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private async Task<ConversionAnswer> RunCoreAsync(PackageInput input, ConversionFilter filter, CancellationToken cancellationToken) {
        var (language, request) = await input.ToRequestAsync(cancellationToken);
        try {
            var result = _frontEnds[language].Ingest(request, cancellationToken);
            return new(result, [.. result.Conversions.Where(filter.Matches)]);
        }
        catch (ArgumentException ex) when (ex.ParamName == "request") {
            // The front end refuses an option value it does not know, such as a language version, and a malformed schema file.
            throw new PackageInputException(ex.Message);
        }
    }
}
