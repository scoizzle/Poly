using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Hosting.Analyze;
using Poly.Mcp;

namespace Poly.Hosting.Conversions;

/// <summary>
/// Answers the <c>poly conversions</c> command (and its request contract) with the command's own query and JSON
/// writer, a page at a time and within a <see cref="CodeRoot"/>; the removed <c>poly_conversions</c> MCP tool used
/// the same contract. Nothing is kept between calls: each reads the files again.
/// </summary>
internal sealed class ConversionsTool(ConversionQueries queries, CodeRoot root) {
    internal const int DefaultLimit = 100;
    internal const int MaxLimit = 1000;

    internal async Task<ConversionsAnswer> AnswerAsync(ConversionsRequest request, CancellationToken cancellationToken) {
        try {
            var limit = request.Limit ?? DefaultLimit;
            if (limit is < 1 or > MaxLimit)
                throw new PackageInputException($"limit is {limit}; use 1 to {MaxLimit}.");
            if (request.Language is not (null or PackageInput.CSharp or PackageInput.PlSql or PackageInput.X86_64))
                throw new PackageInputException($"unknown language '{request.Language}'; use {PackageInput.CSharp}, {PackageInput.PlSql} or {PackageInput.X86_64}.");
            if (request.LengthSemantics is not (null or "byte" or "char"))
                throw new PackageInputException($"unknown lengthSemantics '{request.LengthSemantics}'; use byte or char.");
            var filter = new ConversionFilter {
                ImplicitOnly = request.ImplicitOnly,
                Categories = request.Categories,
                Traits = request.Traits.Aggregate(ConversionTraits.None, static (all, name) => all | (ConversionFilter.ParseTrait(name)
                    ?? throw new PackageInputException($"unknown trait '{name}'; use {string.Join(", ", ConversionFilter.TraitNames)}."))),
                Sites = request.Sites,
                From = request.From,
                To = request.To,
            };
            var references = request.References ?? [];
            if (references.Any(string.IsNullOrWhiteSpace))
                throw new PackageInputException("a reference path is empty.");
            var resolvedReferences = references.Select(root.Resolve).ToList();
            var input = new PackageInput(request.Path) {
                Language = request.Language, Framework = request.Framework, Schemas = request.Schemas,
                LengthSemantics = request.LengthSemantics, Within = root,
                References = resolvedReferences,
            };
            var answer = await queries.RunAsync(input, filter, cancellationToken);

            var summaryOnly = request.Summary;
            if (summaryOnly && request.Cursor is not null)
                throw new PackageInputException("summary cannot be combined with cursor.");
            var (total, entryTotal, state) = (answer.Matched.Count, answer.Result.Coverage.Entries.Count, StateOf(answer, resolvedReferences));
            var (offset, entryOffset) = request.Cursor is null ? (0, 0)
                : OffsetsOf(request.Cursor, state, total, entryTotal);
            List<ConversionFact> listed = summaryOnly ? [] : [.. answer.Matched.Skip(offset).Take(limit)];
            List<CoverageLedgerEntry> listedEntries = summaryOnly
                ? [] : [.. answer.Result.Coverage.Entries.Skip(entryOffset).Take(limit)];
            var end = offset + listed.Count;
            var entryEnd = entryOffset + listedEntries.Count;
            var next = !summaryOnly && (end < total || entryEnd < entryTotal)
                ? $"{end.ToString(CultureInfo.InvariantCulture)}.{entryEnd.ToString(CultureInfo.InvariantCulture)}.{state}"
                : null;
            List<string> ranges = [];
            if (total > 0 && (offset > 0 || end < total))
                ranges.Add($"conversions {(end == 0 ? 0 : offset + 1)} to {end} of {total}");
            if (entryTotal > 0 && (entryOffset > 0 || entryEnd < entryTotal))
                ranges.Add($"entries {entryOffset + 1} to {entryEnd} of {entryTotal}");
            var note = summaryOnly || (ranges.Count == 0 && next is null)
                ? null
                : string.Join("; ", ranges.Concat(next is null ? [] : [$"next cursor: {next}"]));
            return new(
                ConversionReport.JsonPage(answer, listed, listedEntries, summaryOnly, offset, entryOffset, next),
                ConversionReport.Text(answer, listed, note, includeEntries: false));
        }
        catch (PathRefusedException ex) {
            throw new ConversionsRefusedException("PATH_REFUSED", ex.Message);
        }
        catch (PackageInputException ex) {
            throw new ConversionsRefusedException("INVALID_ARGUMENT", ex.Message);
        }
    }

    /// <summary>What a cursor counts in. Other facts or changed documents give another, so no page skips or repeats one.</summary>
    private static string StateOf(ConversionAnswer answer, IReadOnlyList<string> references) {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in answer.Result.Package.Documents.Select(static document => document.Sha256)
            .Prepend(answer.Result.Package.Root)
            .Concat(references)
            .Concat(answer.Matched.Select(static fact => fact.Id))
            .Concat(answer.Result.Coverage.Entries.Select(AnalyzeTool.EntryState)))
            hash.AppendData(Encoding.UTF8.GetBytes(part + "\n"));
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }

    private static (int FactOffset, int EntryOffset) OffsetsOf(
        string cursor, string state, int facts, int entries) {
        if (cursor.Split('.') is not [var factText, var entryText, var other] || other != state)
            throw InvalidCursor();
        if (!IsCanonicalOffset(factText, facts, facts == 0) || !IsCanonicalOffset(entryText, entries, entries == 0))
            throw InvalidCursor();
        var factOffset = int.Parse(factText, NumberStyles.None, CultureInfo.InvariantCulture);
        var entryOffset = int.Parse(entryText, NumberStyles.None, CultureInfo.InvariantCulture);
        if (factOffset == facts && entryOffset == entries)
            throw InvalidCursor();
        return (factOffset, entryOffset);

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
