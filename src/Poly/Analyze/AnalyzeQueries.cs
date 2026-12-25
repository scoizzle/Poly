using System.Text;

using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Hosting.Conversions;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Hosting.Analyze;

/// <summary>What one front end found, and which of its findings the filter matched.</summary>
internal sealed record AnalyzeQueryAnswer(IngestResult Result, IReadOnlyList<AnalysisFinding> Matched);

/// <summary>Extra inputs for a cross-boundary analyze: provider source packages and an optional explicit map.</summary>
internal sealed record AnalyzeOptions(
    IReadOnlyList<PackageInput>? Providers = null, string? BoundaryPath = null, CodeRoot? BoundaryRoot = null);

/// <summary>The one query behind the <c>analyze</c> command and the <c>poly_analyze</c> tool.</summary>
internal sealed class AnalyzeQueries(params IEnumerable<ISourcePackageFrontEnd> frontEnds) {
    private readonly Dictionary<string, ISourcePackageFrontEnd> _frontEnds = frontEnds.ToDictionary(static frontEnd => frontEnd.Language, StringComparer.Ordinal);

    internal async Task<AnalyzeQueryAnswer> RunAsync(
        PackageInput input, AnalyzeFilter filter, CancellationToken cancellationToken, AnalyzeOptions? options = null) {
        var (language, request) = await input.ToRequestAsync(cancellationToken);
        try {
            var result = _frontEnds[language].Ingest(request, cancellationToken);
            if (options is not null
                && ((options.Providers?.Count ?? 0) > 0 || options.BoundaryPath is not null || filter.BoundaryOnly
                    || filter.Consumers.Count > 0 || filter.Providers.Count > 0)) {
                var providers = new List<IngestResult>();
                foreach (var providerInput in options.Providers ?? []) {
                    var (providerLanguage, providerRequest) = await providerInput.ToRequestAsync(cancellationToken);
                    if (!_frontEnds.TryGetValue(providerLanguage, out var providerFrontEnd))
                        throw new PackageInputException($"no front end for provider language '{providerLanguage}'.");
                    providers.Add(providerFrontEnd.Ingest(providerRequest, cancellationToken));
                    cancellationToken.ThrowIfCancellationRequested();
                }
                BoundaryMap? map = null;
                if (options.BoundaryPath is { } boundaryPath) {
                    string path;
                    try {
                        path = options.BoundaryRoot is { } root ? root.Resolve(boundaryPath) : Path.GetFullPath(boundaryPath);
                    }
                    catch (ArgumentException) {
                        throw new PackageInputException("the boundary map cannot be read.");
                    }
                    var json = await ReadBoundaryMapAsync(path, cancellationToken);
                    try {
                        map = BoundaryMap.Parse(json);
                        _ = map.Resolve([.. providers.SelectMany(static provider => provider.Callables)]);
                    }
                    catch (BoundaryMapException exception) {
                        throw new PackageInputException(exception.Message);
                    }
                }
                BoundaryJoinResult joined;
                try {
                    joined = BoundaryJoin.Join(new BoundaryJoinRequest(result, providers, PlSqlBoundaryTextResolver.Instance, map));
                }
                catch (BoundaryMapException exception) {
                    throw new PackageInputException(exception.Message);
                }
                result = Merge(result, joined);
            }
            try {
                return new(result, [.. result.Findings.Where(filter.Matches)]);
            }
            catch (ArgumentException ex) when (ex.ParamName == "request") {
                throw new PackageInputException(ex.Message);
            }
        }
        catch (ArgumentException ex) when (ex.ParamName == "request") {
            throw new PackageInputException(ex.Message);
        }
    }

    private const int MaxBoundaryMapBytes = 1024 * 1024;

    private static async Task<string> ReadBoundaryMapAsync(string path, CancellationToken cancellationToken) {
        try {
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            if (stream.Length > MaxBoundaryMapBytes)
                throw new PackageInputException("the boundary map is larger than 1 MiB.");
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0) {
                if (buffer.Length + read > MaxBoundaryMapBytes)
                    throw new PackageInputException("the boundary map is larger than 1 MiB.");
                buffer.Write(chunk, 0, read);
            }
            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (PackageInputException) {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException) {
            // A host path or OS message is never part of the answer.
            throw new PackageInputException("the boundary map cannot be read.");
        }
    }

    private static IngestResult Merge(IngestResult consumer, BoundaryJoinResult joined) {
        var coverage = new CoverageLedger([.. consumer.Coverage.Entries, .. joined.Coverage]);
        return new IngestResult(
            consumer.Package, consumer.Producer, consumer.Conversions, coverage, consumer.Totals.Members,
            [.. consumer.Failures, .. joined.Facts],
            [.. consumer.Findings, .. joined.Findings],
            consumer.Callables, consumer.BoundaryCandidates);
    }
}
