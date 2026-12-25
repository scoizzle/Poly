using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Mcp;

namespace Poly.Hosting.Conversions;

/// <summary>
/// Answers <c>poly_conversions</c> with the command's own query and JSON writer, a page at a time and within a
/// <see cref="CodeRoot"/>. Nothing is kept between calls: each reads the files again.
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
            var input = new PackageInput(request.Path) {
                Language = request.Language, Framework = request.Framework, Schemas = request.Schemas,
                LengthSemantics = request.LengthSemantics, Within = root,
            };
            var answer = await queries.RunAsync(input, filter, cancellationToken);

            var (total, state) = (answer.Matched.Count, StateOf(answer));
            var offset = request.Cursor is null ? 0 : OffsetOf(request.Cursor, state, total);
            List<ConversionFact> listed = [.. answer.Matched.Skip(offset).Take(limit)];
            var end = offset + listed.Count;
            var next = end < total ? $"{end.ToString(CultureInfo.InvariantCulture)}.{state}" : null;
            return new(
                ConversionReport.JsonPage(answer, listed, offset, next),
                ConversionReport.Text(answer, listed, next is null && offset == 0 ? null
                    : $"Listed: {offset + 1} to {end} of {total}{(next is null ? "" : $"; next cursor: {next}")}"));
        }
        catch (PathRefusedException ex) {
            throw new ConversionsRefusedException("PATH_REFUSED", ex.Message);
        }
        catch (PackageInputException ex) {
            throw new ConversionsRefusedException("INVALID_ARGUMENT", ex.Message);
        }
    }

    /// <summary>What a cursor counts in. Other facts or changed documents give another, so no page skips or repeats one.</summary>
    private static string StateOf(ConversionAnswer answer) {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in answer.Result.Package.Documents.Select(static document => document.Sha256)
            .Prepend(answer.Result.Package.Root).Concat(answer.Matched.Select(static fact => fact.Id)))
            hash.AppendData(Encoding.UTF8.GetBytes(part + "\n"));
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }

    private static int OffsetOf(string cursor, string state, int total) =>
        cursor.Split('.') is [var number, var other] && other == state
        && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var offset) && offset > 0 && offset < total
            ? offset
            : throw new PackageInputException("the cursor is not from this query, or the source changed since; start again without one.");
}
