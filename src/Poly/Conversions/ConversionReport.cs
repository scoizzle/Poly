using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Hosting.Conversions;

/// <summary>The text and JSON renderings of one result. Both list the matched conversions and the whole coverage.</summary>
internal static class ConversionReport {
    private const string Uncategorized = "uncategorized";

    private static readonly JsonSerializerOptions _json = new() {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static string Text(IngestResult result, IReadOnlyList<ConversionFact> matched) {
        var text = new StringBuilder();
        foreach (var fact in matched) {
            Line($"{Position(fact.Span)}  {fact.SourceType} -> {fact.TargetType}  {fact.Category ?? Uncategorized}  [{(fact.IsImplicit ? "implicit" : "explicit")}] {fact.Site}"
                + (fact.Traits == ConversionTraits.None ? "" : $"  [{string.Join(", ", TraitsOf(fact))}]")
                + (fact.Method is null ? "" : $"  via {fact.Method}"));
        }
        if (matched.Count > 0)
            Line("");
        Line($"Conversions: {matched.Count} matched, {result.Conversions.Count} found");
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
        if (entries.Count > 0)
            Line("Entries:");
        foreach (var entry in entries) {
            Line($"  {(entry.Span is { } span ? Position(span) : entry.Document ?? "-")}  {entry.Kind} {entry.Code}  {entry.Construct}"
                + (entry.Member is null ? "" : $"  in {entry.Member}"));
        }
        return text.ToString();

        void Line(string line) => text.Append(line).Append('\n');

        void Counts(string title, IEnumerable<string> names) {
            var counts = Count(names);
            if (counts.Count > 0)
                Line(title);
            foreach (var (name, count) in counts)
                Line($"  {count}  {name}");
        }
    }

    internal static string Json(IngestResult result, IReadOnlyList<ConversionFact> matched) => JsonSerializer.Serialize(new {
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
        conversions = matched.Select(static fact => new {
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
        }),
        coverage = new {
            complete = result.Coverage.IsComplete,
            totals = new {
                documents = result.Totals.Documents,
                documentsRead = result.Totals.DocumentsRead,
                documentsWithErrors = result.Totals.DocumentsWithErrors,
                members = result.Totals.Members,
                membersCovered = result.Totals.MembersCovered,
            },
            entries = result.Coverage.Entries.Select(static entry => new {
                kind = entry.Kind.ToString(),
                construct = entry.Construct,
                code = entry.Code,
                file = entry.Document,
                line = entry.Span?.Line,
                column = entry.Span?.Column,
                endLine = entry.Span?.EndLine,
                endColumn = entry.Span?.EndColumn,
                member = entry.Member,
            }),
        },
    }, _json) + "\n";

    private static string Position(SourceSpan span) =>
        $"{span.Document}:{span.Line}:{span.Column}-{span.EndLine}:{span.EndColumn}";

    private static IEnumerable<string> TraitsOf(ConversionFact fact) => Enum.GetValues<ConversionTraits>()
        .Where(trait => trait != ConversionTraits.None && fact.Traits.HasFlag(trait))
        .Select(static trait => trait.ToString());

    private static OrderedDictionary<string, int> Count(IEnumerable<string> names) => new(names.CountBy(static name => name)
        .OrderByDescending(static pair => pair.Value).ThenBy(static pair => pair.Key, StringComparer.Ordinal));
}
