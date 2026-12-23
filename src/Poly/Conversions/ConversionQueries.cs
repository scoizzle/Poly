using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Hosting.Conversions;

/// <summary>A path, project or option value that gives no package: a caller's error, never a defect.</summary>
internal class PackageInputException(string message) : Exception(message);

/// <summary>What one front end found, and which of its conversions the filter matched.</summary>
internal sealed record ConversionAnswer(IngestResult Result, IReadOnlyList<ConversionFact> Matched);

/// <summary>The one query behind the <c>conversions</c> command and the <c>poly_conversions</c> tool.</summary>
internal sealed class ConversionQueries(params IEnumerable<ISourcePackageFrontEnd> frontEnds) {
    private readonly Dictionary<string, ISourcePackageFrontEnd> _frontEnds = frontEnds.ToDictionary(static frontEnd => frontEnd.Language, StringComparer.Ordinal);

    internal async Task<ConversionAnswer> RunAsync(PackageInput input, ConversionFilter filter, CancellationToken cancellationToken) {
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
