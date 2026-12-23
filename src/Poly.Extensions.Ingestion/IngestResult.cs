namespace Poly.Extensions.Ingestion;

/// <summary>
/// What one front end found in one package. The same facts give the same result whatever order they were found in: facts
/// are in source order, and conversions that are otherwise identical at one span are numbered, never merged.
/// </summary>
public sealed class IngestResult {
    /// <param name="package">The package that was read.</param>
    /// <param name="producer">The front end and its version (<c>csharp-roslyn@5.12.0</c>).</param>
    /// <param name="conversions">Every conversion found, in any order.</param>
    /// <param name="coverage">Everything that was not covered.</param>
    /// <param name="members">How many members were searched, or null when the front end does not count them.</param>
    public IngestResult(
        SourcePackage package, string producer, IEnumerable<ConversionFact> conversions, CoverageLedger coverage,
        int? members = null) {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(producer);
        ArgumentNullException.ThrowIfNull(conversions);
        ArgumentNullException.ThrowIfNull(coverage);
        Package = package;
        Producer = producer;
        Coverage = coverage;
        Conversions = Number(package, conversions);
        Totals = CoverageTotals.Of(package, coverage, members);
    }

    public SourcePackage Package { get; }
    public string Producer { get; }
    public IReadOnlyList<ConversionFact> Conversions { get; }
    public CoverageLedger Coverage { get; }
    public CoverageTotals Totals { get; }

    private static IReadOnlyList<ConversionFact> Number(SourcePackage package, IEnumerable<ConversionFact> conversions) {
        var documents = package.Documents.Select(static document => document.Path).ToHashSet(StringComparer.Ordinal);
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var facts = new List<ConversionFact>();
        // Numbering follows the content of the facts, so it does not depend on the order the front end found them in.
        foreach (var fact in conversions.Order(ContentOrder)) {
            if (fact.Language != package.Language)
                throw new ArgumentException($"A '{fact.Language}' fact is not from a '{package.Language}' package.", nameof(conversions));
            if (!documents.Contains(fact.Span.Document))
                throw new ArgumentException($"The package does not list '{fact.Span.Document}'.", nameof(conversions));
            var first = fact.WithOccurrence(0);
            var occurrence = occurrences.GetValueOrDefault(first.Id);
            occurrences[first.Id] = occurrence + 1;
            facts.Add(first.WithOccurrence(occurrence));
        }
        return [.. facts];
    }

    private static readonly Comparer<ConversionFact> ContentOrder = Comparer<ConversionFact>.Create(static (left, right) => {
        var order = SourceSpan.Compare(left.Span, right.Span);
        // At one span an implicit conversion is applied before the explicit conversion that contains it
        // (a constant cast to a nullable type states the inner conversion first).
        if (order == 0)
            order = right.IsImplicit.CompareTo(left.IsImplicit);
        if (order == 0)
            order = CompareText(
                (left.SourceType, right.SourceType), (left.TargetType, right.TargetType), (left.Site, right.Site),
                (left.Member, right.Member), (left.Constant, right.Constant), (left.Method, right.Method),
                (left.Category, right.Category));
        return order != 0 ? order
            : (left.Kind, left.InnerKind, left.Traits, left.Occurrence)
                .CompareTo((right.Kind, right.InnerKind, right.Traits, right.Occurrence));
    });

    private static int CompareText(params ReadOnlySpan<(string? Left, string? Right)> pairs) {
        foreach (var (left, right) in pairs) {
            if (string.CompareOrdinal(left, right) is not 0 and var order)
                return order;
        }
        return 0;
    }
}
