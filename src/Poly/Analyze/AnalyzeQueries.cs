using System.Text;
using Poly.Diagnostics;

using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Hosting.Conversions;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Hosting.Analyze;

/// <summary>What one front end found, and which of its findings the filter matched.</summary>
internal sealed record AnalyzeQueryAnswer(IngestResult Result, IReadOnlyList<AnalysisFinding> Matched);

/// <summary>Extra inputs for a cross-boundary analyze: provider source packages and optional explicit maps.</summary>
internal sealed record AnalyzeOptions(
    IReadOnlyList<PackageInput>? Providers = null, string? BoundaryPath = null, CodeRoot? BoundaryRoot = null,
    string? ContractPath = null, CodeRoot? ContractRoot = null);

/// <summary>The one query behind the <c>analyze</c> command and the <c>poly_analyze</c> tool.</summary>
internal sealed class AnalyzeQueries(params IEnumerable<ISourcePackageFrontEnd> frontEnds) {
    private readonly Dictionary<string, ISourcePackageFrontEnd> _frontEnds = frontEnds.ToDictionary(static frontEnd => frontEnd.Language, StringComparer.Ordinal);

    internal async Task<AnalyzeQueryAnswer> RunAsync(
        PackageInput input, AnalyzeFilter filter, CancellationToken cancellationToken, AnalyzeOptions? options = null,
        bool includeAllConversions = false) {
        using var span = PolyTracing.Start("query.analyze");
        span?.SetTag("path", input.Path);
        try {
            var answer = await RunCoreAsync(input, filter, cancellationToken, options, includeAllConversions).ConfigureAwait(false);
            span?.SetTag("language", answer.Result.Producer);
            span?.SetTag("findings", answer.Matched.Count);
            span?.SetTag("coverage.complete", answer.Result.Coverage.Entries.Count == 0);
            span?.SetTag("coverage.entries", answer.Result.Coverage.Entries.Count);
            if (options?.Providers is { Count: > 0 } providers)
                span?.SetTag("provider.count", providers.Count);
            return answer;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private async Task<AnalyzeQueryAnswer> RunCoreAsync(
        PackageInput input, AnalyzeFilter filter, CancellationToken cancellationToken, AnalyzeOptions? options = null,
        bool includeAllConversions = false) {
        var (language, request) = await input.ToRequestAsync(cancellationToken);
        try {
            var contractActive = options?.ContractPath is not null;
            if (contractActive && language != PackageInput.CSharp)
                throw new PackageInputException(
                    "--contract requires a C# package path; analyze the C# package and pass PL/SQL with --provider-path.");
            var result = _frontEnds[language].Ingest(request, cancellationToken);
            var boundaryActive = options is not null && ((options.Providers?.Count ?? 0) > 0
                || options.BoundaryPath is not null || filter.BoundaryOnly
                || filter.Consumers.Count > 0 || filter.Providers.Count > 0);
            if (options is not null && (boundaryActive || contractActive)) {
                var providers = new List<ProviderResult>();
                foreach (var providerInput in options.Providers ?? []) {
                    var (providerLanguage, providerRequest) = await providerInput.ToRequestAsync(cancellationToken);
                    if (!_frontEnds.TryGetValue(providerLanguage, out var providerFrontEnd))
                        throw new PackageInputException($"no front end for provider language '{providerLanguage}'.");
                    var providerResult = providerFrontEnd.Ingest(providerRequest, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    providers.Add(new ProviderResult(providerInput, providerLanguage, providerRequest, providerResult));
                }
                if (boundaryActive) {
                    BoundaryMap? map = null;
                    if (options.BoundaryPath is { } boundaryPath) {
                        string path;
                        try {
                            path = options.BoundaryRoot is { } root ? root.Resolve(boundaryPath) : Path.GetFullPath(boundaryPath);
                        }
                        catch (ArgumentException) {
                            throw new PackageInputException("the boundary map cannot be read.");
                        }
                        var json = await ReadMapAsync(path, "boundary map", cancellationToken);
                        try {
                            map = BoundaryMap.Parse(json);
                            _ = map.Resolve([.. providers.SelectMany(static provider => provider.Result.Callables)]);
                        }
                        catch (BoundaryMapException exception) {
                            throw new PackageInputException(exception.Message);
                        }
                    }
                    BoundaryJoinResult joined;
                    try {
                        joined = BoundaryJoin.Join(new BoundaryJoinRequest(
                            result, [.. providers.Select(static provider => provider.Result)],
                            PlSqlBoundaryTextResolver.Instance, map));
                    }
                    catch (BoundaryMapException exception) {
                        throw new PackageInputException(exception.Message);
                    }
                    result = MergeBoundary(result, joined);
                }
                if (options.ContractPath is { } contractPath) {
                    string path;
                    try {
                        path = options.ContractRoot is { } root ? root.Resolve(contractPath) : Path.GetFullPath(contractPath);
                    }
                    catch (ArgumentException) {
                        throw new PackageInputException("the data-contract map cannot be read.");
                    }
                    var json = await ReadMapAsync(path, "data-contract map", cancellationToken);
                    DataContractMap map;
                    try {
                        map = DataContractMap.Parse(json);
                    }
                    catch (DataContractMapException exception) {
                        throw new PackageInputException(exception.Message);
                    }
                    var schemaFields = new List<ContractFieldFact>();
                    var schemaProvided = HasSchema(language, request);
                    if (language == PackageInput.CSharp && request.SchemaReferences.Count > 0)
                        schemaFields.AddRange(PlSqlSchemaContractEndpoints.Read(
                            request.SchemaReferences, input.LengthSemantics, cancellationToken));
                    foreach (var provider in providers) {
                        var providerHasSchema = HasSchema(provider.Language, provider.Request);
                        schemaProvided |= providerHasSchema;
                        if (provider.Language == PackageInput.CSharp && provider.Request.SchemaReferences.Count > 0)
                            schemaFields.AddRange(PlSqlSchemaContractEndpoints.Read(
                                provider.Request.SchemaReferences, provider.Input.LengthSemantics, cancellationToken));
                    }
                    DataContractJoinResult joined;
                    try {
                        joined = DataContractJoin.Join(new DataContractJoinRequest(
                            result, [.. providers.Select(static provider => provider.Result)], map,
                            schemaFields, schemaProvided));
                    }
                    catch (DataContractMapException exception) {
                        throw new PackageInputException(exception.Message);
                    }
                    result = MergeContract(result, joined);
                }
            }
            if (includeAllConversions && filter.RequestsOnlyConversions) {
                var present = result.Findings
                    .Where(static finding => finding.FactKind == AnalysisFactKinds.Conversion)
                    .Select(static finding => finding.Id)
                    .ToHashSet(StringComparer.Ordinal);
                var extra = result.Conversions
                    // An explicit cast with a possible loss has its own finding; when it was suppressed, the
                    // catalog still carries the fact, but no finding is synthesized for it.
                    .Where(fact => !present.Contains(fact.Id) && !fact.LossSuppressed)
                    .Select(fact => AnalysisFinding.ForConversion(fact, "CNV0001", "information",
                        $"{(fact.IsImplicit ? "implicit" : "explicit")} conversion from '{fact.SourceType}' to '{fact.TargetType}'"))
                    .ToList();
                if (extra.Count > 0)
                    result = new IngestResult(result.Package, result.Producer, result.Conversions, result.Coverage,
                        result.Totals.Members, result.Failures, [.. result.Findings, .. extra], result.Callables,
                        result.BoundaryCandidates, result.ContractFields, result.DataContracts, result.SearchedMembers);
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

    private static bool HasSchema(string language, SourcePackageRequest request) =>
        request.SchemaReferences.Count > 0
        || (language == PackageInput.PlSql && request.References.Count > 0);

    private sealed record ProviderResult(
        PackageInput Input, string Language, SourcePackageRequest Request, IngestResult Result);

    private const int MaxMapBytes = 1024 * 1024;

    private static async Task<string> ReadMapAsync(string path, string what, CancellationToken cancellationToken) {
        try {
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            if (stream.Length > MaxMapBytes)
                throw new PackageInputException($"the {what} is larger than 1 MiB.");
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0) {
                if (buffer.Length + read > MaxMapBytes)
                    throw new PackageInputException($"the {what} is larger than 1 MiB.");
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
            throw new PackageInputException($"the {what} cannot be read.");
        }
    }

    private static IngestResult MergeBoundary(IngestResult consumer, BoundaryJoinResult joined) {
        var coverage = new CoverageLedger([.. consumer.Coverage.Entries, .. joined.Coverage]);
        return new IngestResult(
            consumer.Package, consumer.Producer, consumer.Conversions, coverage, consumer.Totals.Members,
            [.. consumer.Failures, .. joined.Facts],
            [.. consumer.Findings, .. joined.Findings],
            consumer.Callables,
            consumer.BoundaryCandidates,
            consumer.ContractFields,
            consumer.DataContracts,
            consumer.SearchedMembers);
    }

    private static IngestResult MergeContract(IngestResult consumer, DataContractJoinResult joined) {
        var coverage = new CoverageLedger([.. consumer.Coverage.Entries, .. joined.Coverage]);
        var ownDocuments = consumer.Package.Documents.Select(static document => document.Path)
            .ToHashSet(StringComparer.Ordinal);
        var known = consumer.Coverage.Entries
            .Where(static entry => entry.Member is not null)
            .Select(static entry => (Document: entry.Document, Member: entry.Member))
            .Concat(consumer.SearchedMembers.Select(static member =>
                (Document: (string?)member.Document, Member: (string?)member.Member)))
            .ToHashSet();
        // Contract fields are additional members the join searched in this package's own documents.
        var extraMembers = joined.SearchedMembers
            .Where(member => ownDocuments.Contains(member.Document))
            .Select(static member => (member.Document, member.Member))
            .Concat(joined.Coverage
                .Where(entry => entry.Member is not null && entry.Document is not null
                    && ownDocuments.Contains(entry.Document))
                .Select(static entry => (entry.Document!, entry.Member!)))
            .Where(pair => !known.Contains(pair))
            .Distinct()
            .Count();
        var members = consumer.Totals.Members is { } count ? count + extraMembers : (int?)null;
        return new IngestResult(
            consumer.Package, consumer.Producer, consumer.Conversions, coverage, members,
            consumer.Failures,
            [.. consumer.Findings, .. joined.Findings],
            consumer.Callables,
            consumer.BoundaryCandidates,
            consumer.ContractFields,
            [.. consumer.DataContracts, .. joined.Facts],
            consumer.SearchedMembers);
    }
}
