using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Hosting.Conversions;

/// <summary>The renderings of one answer. Each lists conversions and the whole coverage.</summary>
internal static partial class ConversionReport {
    private const string Uncategorized = "uncategorized";

    /// <summary>PL/SQL's site for a column that itself converts in a predicate.</summary>
    private const string PredicateColumn = "sql-predicate-column";

    internal static JsonSerializerOptions JsonOptions { get; } = new() {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The conversions worth a line each, and how many more the counts hold because no value is known to be at risk.</summary>
    internal static string Text(ConversionAnswer answer, ConversionFilter filter, bool all) {
        var matched = answer.Matched;
        if (all || filter.AsksByName)
            return Text(answer, matched, note: null);
        List<ConversionFact> listed = [.. matched.Where(static fact => fact.Category?.EndsWith("-unproven", StringComparison.Ordinal) != true)];
        var unproven = matched.Count - listed.Count;
        return Text(answer, listed, unproven == 0 ? null
            : $"{unproven} unproven narrowing{(unproven == 1 ? "" : "s")} not listed; --all lists {(unproven == 1 ? "it" : "them")}");
    }

    /// <param name="listed">The conversions to list; the counts are of every matched one.</param>
    /// <param name="note">What is said about the ones that are not listed.</param>
    internal static string Text(ConversionAnswer answer, IReadOnlyList<ConversionFact> listed, string? note, bool includeEntries = true) {
        var (result, matched) = answer;
        var text = new StringBuilder();
        foreach (var fact in listed) {
            // The column converts; whether an index exists is not known.
            Line($"{Position(fact.Span)}  {fact.SourceType} -> {fact.TargetType}  {fact.Category ?? Uncategorized}  [{(fact.IsImplicit ? "implicit" : "explicit")}] {fact.Site}{(fact.Site == PredicateColumn ? " (may block index)" : "")}"
                + (fact.Traits == ConversionTraits.None ? "" : $"  [{string.Join(", ", TraitsOf(fact))}]")
                + (fact.Method is null ? "" : $"  via {fact.Method}"));
        }
        if (listed.Count > 0)
            Line("");
        Line($"Conversions: {matched.Count} matched, {result.Conversions.Count} found");
        if (note is not null)
            Line(note);
        Counts("By category:", matched.Select(static fact => fact.Category ?? Uncategorized));
        Counts("By trait:", matched.SelectMany(TraitsOf));

        var totals = result.Totals;
        var entries = result.Coverage.Entries;
        Line("");
        Line($"Coverage: {(result.Coverage.IsComplete ? "complete" : "partial")}");
        Line($"  documents: {totals.DocumentsRead}/{totals.Documents} read, {totals.DocumentsWithErrors} with errors");
        if (totals.Members is { } members)
            Line($"  members: {totals.MembersCovered}/{members} covered");
        else
            Line("  members: not counted");
        Counts("Not covered:", entries.Select(static entry => $"{entry.Kind} {entry.Code}"));
        if (includeEntries && entries.Count > 0) {
            Line("Entries:");
            foreach (var entry in entries)
                Line(EntryLine(entry));
        }
        return text.ToString();

        void Line(string line) => text.Append(Printable(line)).Append('\n');

        void Counts(string title, IEnumerable<string> names) {
            var counts = Count(names);
            if (counts.Count > 0)
                Line(title);
            foreach (var (name, count) in counts)
                Line($"  {count}  {name}");
        }
    }

    internal static string Json(ConversionAnswer answer) => JsonSerializer.Serialize(Model(answer, answer.Matched), JsonOptions) + "\n";

    /// <summary>The command's JSON with only <paramref name="listed"/> conversions and <paramref name="listedEntries"/> ledger entries, and where they are among them.</summary>
    internal static JsonElement JsonPage(
        ConversionAnswer answer, IReadOnlyList<ConversionFact> listed, IReadOnlyList<CoverageLedgerEntry> listedEntries,
        bool summaryOnly, int offset, int entryOffset, string? nextCursor) {
        var json = JsonSerializer.SerializeToNode(Model(answer, listed, summaryOnly, listedEntries, includeCoverageSummary: true), JsonOptions)!.AsObject();
        json["page"] = JsonSerializer.SerializeToNode(new {
            offset, count = listed.Count, total = answer.Matched.Count, nextCursor,
            entriesOffset = entryOffset, entriesCount = listedEntries.Count, entriesTotal = answer.Result.Coverage.Entries.Count,
        });
        return JsonSerializer.SerializeToElement(json);
    }

    private static object Model(
        ConversionAnswer answer, IReadOnlyList<ConversionFact> listed, bool summaryOnly = false,
        IReadOnlyList<CoverageLedgerEntry>? listedEntries = null, bool includeCoverageSummary = false) {
        var (result, matched) = answer;
        var entries = result.Coverage.Entries;
        return new {
            package = new { id = result.Package.Id, language = result.Package.Language, root = result.Package.Root, revision = result.Package.Revision },
            producer = result.Producer,
            summary = new {
                found = result.Conversions.Count,
                matched = matched.Count,
                @implicit = matched.Count(static fact => fact.IsImplicit),
                @explicit = matched.Count(static fact => !fact.IsImplicit),
                byKind = Count(matched.Select(static fact => fact.Kind.ToString())),
                byCategory = Count(matched.Select(static fact => fact.Category ?? Uncategorized)),
                byTrait = Count(matched.SelectMany(TraitsOf)),
            },
            conversions = summaryOnly ? Enumerable.Empty<object>() : listed.Select(ConversionJson),
            coverage = CoverageJson(result, entries, listedEntries, summaryOnly, includeCoverageSummary),
        };
    }

    private static Dictionary<string, object?> CoverageJson(
        IngestResult result, IReadOnlyList<CoverageLedgerEntry> entries, IReadOnlyList<CoverageLedgerEntry>? listedEntries,
        bool summaryOnly, bool includeSummary) {
        Dictionary<string, object?> coverage = new() {
            ["complete"] = result.Coverage.IsComplete,
            ["totals"] = new {
                documents = result.Totals.Documents,
                documentsRead = result.Totals.DocumentsRead,
                documentsWithErrors = result.Totals.DocumentsWithErrors,
                members = result.Totals.Members,
                membersCovered = result.Totals.MembersCovered,
            },
        };
        if (includeSummary) {
            coverage["summary"] = new {
                entries = entries.Count,
                byKind = entries.Select(static entry => entry.Kind.ToString()).CountBy(static kind => kind)
                    .OrderByDescending(static pair => pair.Value).ThenBy(static pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal),
                topConstructs = Count(entries.Select(static entry => entry.Construct)).Take(5)
                    .Select(static pair => new { construct = pair.Key, count = pair.Value }).ToList(),
                topMembers = Count(entries.Where(static entry => entry.Member is not null).Select(static entry => entry.Member!)).Take(5)
                    .Select(static pair => new { member = pair.Key, count = pair.Value }).ToList(),
            };
        }
        coverage["entries"] = summaryOnly ? Enumerable.Empty<object>() : (listedEntries ?? entries).Select(EntryJson);
        return coverage;
    }

    private static object ConversionJson(ConversionFact fact) => fact.Span is SourceRange range
        ? new {
            id = fact.Id,
            file = range.Document,
            offset = range.Offset,
            length = range.Length,
            source = fact.SourceType,
            target = fact.TargetType,
            kind = fact.Kind.ToString(),
            innerKind = fact.InnerKind.ToString(),
            category = fact.Category,
            @implicit = fact.IsImplicit,
            site = fact.Site,
            method = fact.Method,
            traits = TraitsOf(fact),
            member = fact.Member,
            constant = fact.Constant,
            occurrence = fact.Occurrence,
        }
        : new {
            id = fact.Id,
            file = fact.Span.Document,
            line = fact.Span.Line,
            column = fact.Span.Column,
            endLine = fact.Span.EndLine,
            endColumn = fact.Span.EndColumn,
            source = fact.SourceType,
            target = fact.TargetType,
            kind = fact.Kind.ToString(),
            innerKind = fact.InnerKind.ToString(),
            category = fact.Category,
            @implicit = fact.IsImplicit,
            site = fact.Site,
            method = fact.Method,
            traits = TraitsOf(fact),
            member = fact.Member,
            constant = fact.Constant,
            occurrence = fact.Occurrence,
        };

    private static string EntryLine(CoverageLedgerEntry entry) =>
        $"  {(entry.Span is { } span ? Position(span) : entry.Document ?? "-")}  {entry.Kind} {entry.Code}  {entry.Construct}"
        + (entry.Member is null ? "" : $"  in {entry.Member}")
        + (entry.Count is { } count ? $"  ({count} occurrences" + (entry.Example is null ? ")" : $", e.g. {entry.Example})") : "");

    private static Dictionary<string, object?> EntryJson(CoverageLedgerEntry entry) {
        Dictionary<string, object?> json = entry.Span is SourceRange range
            ? new() {
                ["kind"] = entry.Kind.ToString(),
                ["construct"] = entry.Construct,
                ["code"] = entry.Code,
                ["file"] = entry.Document,
                ["offset"] = range.Offset,
                ["length"] = range.Length,
                ["member"] = entry.Member,
            }
            : new() {
                ["kind"] = entry.Kind.ToString(),
                ["construct"] = entry.Construct,
                ["code"] = entry.Code,
                ["file"] = entry.Document,
                ["line"] = entry.Span?.Line,
                ["column"] = entry.Span?.Column,
                ["endLine"] = entry.Span?.EndLine,
                ["endColumn"] = entry.Span?.EndColumn,
                ["member"] = entry.Member,
            };
        json["count"] = entry.Count;
        json["example"] = entry.Example;
        return json;
    }

    /// <summary>Names come from the source: one that holds a line break or a terminal's control code must not write a line of its own.</summary>
    private static string Printable(string line) => line.Any(IsControl)
        ? string.Concat(line.Select(static character => IsControl(character) ? $"\\u{(int)character:X4}" : character.ToString()))
        : line;

    private static bool IsControl(char character) => char.IsControl(character) || character is '\u2028' or '\u2029';

    private static string Position(SourceSpan span) => span is SourceRange range
        ? $"{range.Document}@{range.Offset}+{range.Length}"
        : $"{span.Document}:{span.Line}:{span.Column}-{span.EndLine}:{span.EndColumn}";

    private static IEnumerable<string> TraitsOf(ConversionFact fact) => Enum.GetValues<ConversionTraits>()
        .Where(trait => trait != ConversionTraits.None && fact.Traits.HasFlag(trait))
        .Select(static trait => trait.ToString());

    private static OrderedDictionary<string, int> Count(IEnumerable<string> names) => new(names.CountBy(static name => name)
        .OrderByDescending(static pair => pair.Value).ThenBy(static pair => pair.Key, StringComparer.Ordinal));
}
