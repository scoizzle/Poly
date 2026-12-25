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
            var references = request.References ?? [];
            if (references.Any(string.IsNullOrWhiteSpace))
                throw new PackageInputException("a reference path is empty.");
            if ((request.Dimensions ?? []).Any(string.IsNullOrWhiteSpace)
                || (request.Tables ?? []).Any(string.IsNullOrWhiteSpace)
                || (request.Columns ?? []).Any(string.IsNullOrWhiteSpace))
                throw new PackageInputException("a filter is empty.");
            if (request.Boundary is not null && string.IsNullOrWhiteSpace(request.Boundary))
                throw new PackageInputException("boundary is empty.");
            if (request.Contract is not null && string.IsNullOrWhiteSpace(request.Contract))
                throw new PackageInputException("contract is empty.");
            var allowSchemas = request.Contract is not null;
            var resolvedReferences = references.Select(root.Resolve).ToList();
            var input = new PackageInput(request.Path) {
                Language = request.Language, Framework = request.Framework, Schemas = request.Schemas,
                LengthSemantics = request.LengthSemantics, AllowSchemas = allowSchemas, Within = root,
                References = resolvedReferences,
            };
            var providerInputs = providerPaths
                .Select(provider => new PackageInput(provider) {
                    Language = request.Language, Framework = request.Framework, Schemas = request.Schemas,
                    LengthSemantics = request.LengthSemantics, AllowSchemas = allowSchemas, Within = root,
                    References = resolvedReferences,
                })
                .ToList();
            var options = new AnalyzeOptions(providerInputs, request.Boundary, root, request.Contract, root);
            var answer = await queries.RunAsync(input, filter, cancellationToken, options);

            var summaryOnly = request.Summary;
            if (summaryOnly && request.Cursor is not null)
                throw new PackageInputException("summary cannot be combined with cursor.");
            var (total, entryTotal, state) = (answer.Matched.Count, answer.Result.Coverage.Entries.Count, StateOf(answer));
            var (offset, entryOffset) = request.Cursor is null ? (0, 0)
                : OffsetsOf(request.Cursor, state, total, entryTotal, summaryOnly);
            List<AnalysisFinding> listed = summaryOnly ? [] : [.. answer.Matched.Skip(offset).Take(limit)];
            List<CoverageLedgerEntry> listedEntries = summaryOnly
                ? [] : [.. answer.Result.Coverage.Entries.Skip(entryOffset).Take(limit)];
            var end = offset + listed.Count;
            var entryEnd = entryOffset + listedEntries.Count;
            var next = !summaryOnly && (end < total || entryEnd < entryTotal)
                ? $"{end.ToString(CultureInfo.InvariantCulture)}.{entryEnd.ToString(CultureInfo.InvariantCulture)}.{state}"
                : null;
            var note = summaryOnly || (offset == 0 && end == total && entryOffset == 0 && entryEnd == entryTotal)
                ? null
                : $"Listed: {(listed.Count == 0 ? 0 : offset + 1)} to {end} of {total}"
                    + (entryTotal == 0 ? "" : $"; entries {entryOffset + 1} to {entryEnd} of {entryTotal}")
                    + (next is null ? "" : $"; next cursor: {next}");
            return new AnalyzeAnswer(
                AnalyzeReport.JsonPage(answer, listed, listedEntries, summaryOnly, offset, entryOffset, next),
                AnalyzeReport.Text(answer, listed, note, summaryOnly, includeEntries: false));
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

    private static (int FindingOffset, int EntryOffset) OffsetsOf(
        string cursor, string state, int findings, int entries, bool summaryOnly) {
        if (cursor.Split('.') is not [var findingText, var entryText, var other] || other != state)
            throw InvalidCursor();
        if (!IsCanonicalOffset(findingText, findings, findings == 0) || !IsCanonicalOffset(entryText, entries, summaryOnly || entries == 0))
            throw InvalidCursor();
        var findingOffset = int.Parse(findingText, NumberStyles.None, CultureInfo.InvariantCulture);
        var entryOffset = int.Parse(entryText, NumberStyles.None, CultureInfo.InvariantCulture);
        if (findingOffset == findings && entryOffset == entries)
            throw InvalidCursor();
        return (findingOffset, entryOffset);

        static bool IsCanonicalOffset(string text, int total, bool mayStartAtZero) {
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                || value.ToString(CultureInfo.InvariantCulture) != text
                || value > total
                || (value == 0 && !mayStartAtZero))
                return false;
            return true;
        }

        static PackageInputException InvalidCursor() =>
            new("the cursor is not from this query, or the source changed since; start again without one.");
    }
}
