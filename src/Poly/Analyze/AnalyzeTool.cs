using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Hosting.Conversions;
using Poly.Mcp;

namespace Poly.Hosting.Analyze;

/// <summary>
/// Answers <c>poly_analyze</c> with the command's own query and JSON writer, a page at a time and within a
/// <see cref="CodeRoot"/>. Nothing is kept between calls: each reads the files again.
/// </summary>
internal sealed class AnalyzeTool(AnalyzeQueries queries, CodeRoot root) {
    internal const int DefaultLimit = 100;
    internal const int MaxLimit = 1000;

    internal async Task<AnalyzeAnswer> AnswerAsync(AnalyzeRequest request, CancellationToken cancellationToken) {
        try {
            var limit = request.Limit ?? DefaultLimit;
            if (limit is < 1 or > MaxLimit)
                throw new PackageInputException($"limit is {limit}; use 1 to {MaxLimit}.");
            if (request.Language is not (null or PackageInput.CSharp or PackageInput.PlSql))
                throw new PackageInputException($"unknown language '{request.Language}'; use {PackageInput.CSharp} or {PackageInput.PlSql}.");
            if (request.LengthSemantics is not (null or "byte" or "char"))
                throw new PackageInputException($"unknown lengthSemantics '{request.LengthSemantics}'; use byte or char.");
            var filter = new AnalyzeFilter {
                FactKinds = [.. request.FactKinds.Select(static value => Parse(value, "fact kind", AnalyzeFilter.ParseFactKind, AnalyzeFilter.FactKindNames))],
                Kinds = [.. request.Kinds.Select(static value => Parse(value, "kind", AnalyzeFilter.ParseKind, AnalyzeFilter.KindNames))],
                Sites = request.Sites,
                Categories = request.Categories,
                Traits = [.. request.Traits.Select(static value => Parse(value, "trait", AnalyzeFilter.ParseTrait, AnalyzeFilter.TraitNames))],
                Severities = [.. request.Severities.Select(static value => Parse(value, "severity", AnalyzeFilter.ParseSeverity, AnalyzeFilter.SeverityNames))],
                Members = request.Members,
                Consumers = request.Consumers ?? [],
                Providers = request.Providers ?? [],
                Dimensions = [.. (request.Dimensions ?? []).Select(static value => Parse(value, "dimension", AnalyzeFilter.ParseDimension, AnalyzeFilter.DimensionNames))],
                Tables = request.Tables ?? [],
                Columns = request.Columns ?? [],
                BoundaryOnly = request.AcrossBoundary,
                ImplicitOnly = request.ImplicitOnly,
                Lossy = request.Lossy,
                From = request.From,
                To = request.To,
            };
            var providerPaths = request.ProviderPaths ?? [];
            if (providerPaths.Any(string.IsNullOrWhiteSpace))
                throw new PackageInputException("a provider path is empty.");
            if ((request.Dimensions ?? []).Any(string.IsNullOrWhiteSpace)
                || (request.Tables ?? []).Any(string.IsNullOrWhiteSpace)
                || (request.Columns ?? []).Any(string.IsNullOrWhiteSpace))
                throw new PackageInputException("a filter is empty.");
            if (request.Boundary is not null && string.IsNullOrWhiteSpace(request.Boundary))
                throw new PackageInputException("boundary is empty.");
            if (request.Contract is not null && string.IsNullOrWhiteSpace(request.Contract))
                throw new PackageInputException("contract is empty.");
            var allowSchemas = request.Contract is not null;
            var input = new PackageInput(request.Path) {
                Language = request.Language, Framework = request.Framework, Schemas = request.Schemas,
                LengthSemantics = request.LengthSemantics, AllowSchemas = allowSchemas, Within = root,
            };
            var providerInputs = providerPaths
                .Select(provider => new PackageInput(provider) {
                    Language = request.Language, Framework = request.Framework, Schemas = request.Schemas,
                    LengthSemantics = request.LengthSemantics, AllowSchemas = allowSchemas, Within = root,
                })
                .ToList();
            var options = new AnalyzeOptions(providerInputs, request.Boundary, root, request.Contract, root);
            var answer = await queries.RunAsync(input, filter, cancellationToken, options);

            var (total, state) = (answer.Matched.Count, StateOf(answer));
            var offset = request.Cursor is null ? 0 : OffsetOf(request.Cursor, state, total);
            List<AnalysisFinding> listed = [.. answer.Matched.Skip(offset).Take(limit)];
            var end = offset + listed.Count;
            var next = end < total ? $"{end.ToString(CultureInfo.InvariantCulture)}.{state}" : null;
            return new AnalyzeAnswer(
                AnalyzeReport.JsonPage(answer, listed, offset, next),
                AnalyzeReport.Text(answer, listed, next is null && offset == 0 ? null
                    : $"Listed: {offset + 1} to {end} of {total}{(next is null ? "" : $"; next cursor: {next}")}"));
        }
        catch (PathRefusedException ex) {
            throw new AnalyzeRefusedException("PATH_REFUSED", ex.Message);
        }
        catch (PackageInputException ex) {
            throw new AnalyzeRefusedException("INVALID_ARGUMENT", ex.Message);
        }
    }

    private static string Parse(string text, string name, Func<string, string?> parse, IReadOnlyList<string> names) =>
        parse(text) ?? throw new PackageInputException($"unknown {name} '{text}'; use {string.Join(", ", names)}.");

    /// <summary>What a cursor counts in. Other findings or changed documents give another, so no page skips or repeats one.</summary>
    private static string StateOf(AnalyzeQueryAnswer answer) {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in answer.Result.Package.Documents.Select(static document => document.Sha256)
            .Prepend(answer.Result.Package.Root).Concat(answer.Matched.Select(static finding => finding.Id)))
            hash.AppendData(Encoding.UTF8.GetBytes(part + "\n"));
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }

    private static int OffsetOf(string cursor, string state, int total) =>
        cursor.Split('.') is [var number, var other] && other == state
        && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var offset) && offset > 0 && offset < total
            ? offset
            : throw new PackageInputException("the cursor is not from this query, or the source changed since; start again without one.");
}
