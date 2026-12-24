using Poly.Interpretation.Analysis.Semantics;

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
    /// <param name="failures">Every failure-path finding found, in any order.</param>
    /// <param name="findings">Every analysis finding (diagnostic-backed conversions and failure paths), in any order.</param>
    /// <param name="callables">Every source callable summary, in any order.</param>
    public IngestResult(
        SourcePackage package, string producer, IEnumerable<ConversionFact> conversions, CoverageLedger coverage,
        int? members = null, IEnumerable<FailurePathFact>? failures = null, IEnumerable<AnalysisFinding>? findings = null,
        IEnumerable<CallableFact>? callables = null, IEnumerable<BoundaryCandidateFact>? boundaryCandidates = null) {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(producer);
        ArgumentNullException.ThrowIfNull(conversions);
        ArgumentNullException.ThrowIfNull(coverage);
        Package = package;
        Producer = producer;
        Coverage = coverage;
        Conversions = Number(package, conversions);
        Failures = NumberFailures(package, failures);
        Findings = NumberFindings(package, findings, Conversions, Failures);
        Callables = NumberCallables(package, callables);
        BoundaryCandidates = NumberBoundaryCandidates(package, boundaryCandidates);
        Diagnostics = [.. Findings.Select(AnalysisDiagnostic.From)];
        Totals = CoverageTotals.Of(package, coverage, members);
    }

    public SourcePackage Package { get; }
    public string Producer { get; }
    public IReadOnlyList<ConversionFact> Conversions { get; }
    public IReadOnlyList<FailurePathFact> Failures { get; }
    public IReadOnlyList<AnalysisFinding> Findings { get; }
    public IReadOnlyList<CallableFact> Callables { get; }
    public IReadOnlyList<BoundaryCandidateFact> BoundaryCandidates { get; }
    /// <summary>The standard diagnostic projection of <see cref="Findings"/>, always the same length and order.</summary>
    public IReadOnlyList<AnalysisDiagnostic> Diagnostics { get; }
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

    private static IReadOnlyList<FailurePathFact> NumberFailures(
        SourcePackage package, IEnumerable<FailurePathFact>? failures) {
        if (failures is null)
            return [];
        var documents = package.Documents.Select(static document => document.Path).ToHashSet(StringComparer.Ordinal);
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var facts = new List<FailurePathFact>();
        foreach (var fact in failures.Order(FailureContentOrder)) {
            if (fact.Language != package.Language)
                throw new ArgumentException($"A '{fact.Language}' fact is not from a '{package.Language}' package.", nameof(failures));
            if (!documents.Contains(fact.Span.Document))
                throw new ArgumentException($"The package does not list '{fact.Span.Document}'.", nameof(failures));
            var first = fact.WithOccurrence(0);
            var occurrence = occurrences.GetValueOrDefault(first.Id);
            occurrences[first.Id] = occurrence + 1;
            facts.Add(first.WithOccurrence(occurrence));
        }
        return [.. facts];
    }


    private static IReadOnlyList<AnalysisFinding> NumberFindings(
        SourcePackage package, IEnumerable<AnalysisFinding>? findings, IReadOnlyList<ConversionFact> conversions,
        IReadOnlyList<FailurePathFact> failures) {
        if (findings is null)
            return [];
        var documents = package.Documents.Select(static document => document.Path).ToHashSet(StringComparer.Ordinal);
        var factIds = conversions.Select(static fact => fact.Id).Concat(failures.Select(static fact => fact.Id))
            .ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<AnalysisFinding>();
        foreach (var finding in findings.Order(FindingOrder)) {
            if (finding.Language != package.Language)
                throw new ArgumentException($"A '{finding.Language}' finding is not from a '{package.Language}' package.", nameof(findings));
            if (!documents.Contains(finding.Span.Document))
                throw new ArgumentException($"The package does not list '{finding.Span.Document}'.", nameof(findings));
            if (!factIds.Contains(finding.Id))
                throw new ArgumentException($"Finding '{finding.Id}' names no fact of the package.", nameof(findings));
            if (!seen.Add(finding.Id))
                throw new ArgumentException($"The package has two findings with id '{finding.Id}'.", nameof(findings));
            ordered.Add(finding);
        }
        return ordered;
    }


    private static IReadOnlyList<CallableFact> NumberCallables(
        SourcePackage package, IEnumerable<CallableFact>? callables) {
        if (callables is null)
            return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<CallableFact>();
        foreach (var callable in callables.Order(CallableOrder)) {
            if (callable.Language != package.Language)
                throw new ArgumentException($"A '{callable.Language}' callable is not from a '{package.Language}' package.", nameof(callables));
            if (!seen.Add(callable.Id))
                throw new ArgumentException($"The package has two callables with id '{callable.Id}'.", nameof(callables));
            ordered.Add(callable);
        }
        return ordered;
    }

    private static readonly Comparer<CallableFact> CallableOrder = Comparer<CallableFact>.Create(static (left, right) => {
        var order = CompareText(
            (left.Language, right.Language), (left.Member, right.Member),
            (string.Join("\u001f", left.ParameterTypes), string.Join("\u001f", right.ParameterTypes)),
            (left.Id, right.Id));
        return order;
    });

    private static IReadOnlyList<BoundaryCandidateFact> NumberBoundaryCandidates(
        SourcePackage package, IEnumerable<BoundaryCandidateFact>? candidates) {
        if (candidates is null)
            return [];
        var documents = package.Documents.Select(static document => document.Path).ToHashSet(StringComparer.Ordinal);
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var facts = new List<BoundaryCandidateFact>();
        foreach (var fact in candidates.Order(BoundaryContentOrder)) {
            if (fact.Language != package.Language)
                throw new ArgumentException($"A '{fact.Language}' boundary candidate is not from a '{package.Language}' package.", nameof(candidates));
            if (!documents.Contains(fact.Span.Document))
                throw new ArgumentException($"The package does not list '{fact.Span.Document}'.", nameof(candidates));
            var first = fact.WithOccurrence(0);
            var occurrence = occurrences.GetValueOrDefault(first.Id);
            occurrences[first.Id] = occurrence + 1;
            facts.Add(first.WithOccurrence(occurrence));
        }
        return [.. facts];
    }

    private static readonly Comparer<BoundaryCandidateFact> BoundaryContentOrder = Comparer<BoundaryCandidateFact>.Create(static (left, right) => {
        var order = SourceSpan.Compare(left.Span, right.Span);
        if (order != 0)
            return order;
        order = CompareText(
            (left.Language, right.Language), (left.Site, right.Site), (left.Member, right.Member),
            (left.ConsumerCallableId, right.ConsumerCallableId), (left.SinkKind.ToString(), right.SinkKind.ToString()),
            (left.CommandKind.ToString(), right.CommandKind.ToString()), (left.CommandText, right.CommandText),
            (left.SinkArgumentCount.ToString(), right.SinkArgumentCount.ToString()),
            (left.Awaited.ToString(), right.Awaited.ToString()), (left.Returned.ToString(), right.Returned.ToString()),
            (left.DiscardedTask.ToString(), right.DiscardedTask.ToString()),
            (left.AsyncVoidEnclosing.ToString(), right.AsyncVoidEnclosing.ToString()),
            (left.CatchContext.ToString(), right.CatchContext.ToString()),
            (left.Occurrence.ToString(), right.Occurrence.ToString()));
        return order;
    });

    private static readonly Comparer<AnalysisFinding> FindingOrder = Comparer<AnalysisFinding>.Create(static (left, right) => {
        var order = SourceSpan.Compare(left.Span, right.Span);
        if (order != 0)
            return order;
        order = CompareText(
            (left.FactKind, right.FactKind), (left.Kind, right.Kind), (left.Site, right.Site),
            (left.Member, right.Member), (left.Id, right.Id));
        return order;
    });

    private static readonly Comparer<FailurePathFact> FailureContentOrder = Comparer<FailurePathFact>.Create(static (left, right) => {
        var order = SourceSpan.Compare(left.Span, right.Span);
        if (order != 0)
            return order;
        order = CompareText(
            (left.Language, right.Language), (left.Kind.ToString(), right.Kind.ToString()),
            (left.Site, right.Site), (left.Member, right.Member), (left.Category, right.Category),
            (left.Propagation.ToString(), right.Propagation.ToString()), (left.Traits.ToString(), right.Traits.ToString()),
            (left.Code, right.Code), (left.Severity.ToString(), right.Severity.ToString()), (left.Message, right.Message));
        if (order != 0)
            return order;
        order = CompareHandler(left.Handler, right.Handler);
        if (order != 0)
            return order;
        order = CompareCrossing(left.Crossing, right.Crossing);
        if (order != 0)
            return order;
        order = CompareTransaction(left.Transaction, right.Transaction);
        return order != 0 ? order : left.Occurrence.CompareTo(right.Occurrence);
    });

    private static int CompareHandler(FailureHandler? left, FailureHandler? right) {
        if (left is null || right is null)
            return left is null ? right is null ? 0 : -1 : 1;
        var order = CompareText(
            (left.Outcome.ToString(), right.Outcome.ToString()),
            (left.CatchesAll.ToString(), right.CatchesAll.ToString()),
            (left.HasFilter.ToString(), right.HasFilter.ToString()),
            (left.BodyEmpty.ToString(), right.BodyEmpty.ToString()));
        if (order != 0)
            return order;
        order = left.ExceptionNames.Count.CompareTo(right.ExceptionNames.Count);
        if (order != 0)
            return order;
        for (var i = 0; i < left.ExceptionNames.Count; i++) {
            order = string.CompareOrdinal(left.ExceptionNames[i], right.ExceptionNames[i]);
            if (order != 0)
                return order;
        }
        return 0;
    }

    private static int CompareCrossing(FailureCrossing? left, FailureCrossing? right) {
        if (left is null || right is null)
            return left is null ? right is null ? 0 : -1 : 1;
        return CompareText(
            (left.CrossesCall.ToString(), right.CrossesCall.ToString()),
            (left.Callee, right.Callee), (left.Boundary, right.Boundary), (left.Condition, right.Condition));
    }

    private static int CompareTransaction(FailureTransaction? left, FailureTransaction? right) {
        if (left is null || right is null)
            return left is null ? right is null ? 0 : -1 : 1;
        return CompareText(
            (left.Action.ToString(), right.Action.ToString()), (left.Savepoint, right.Savepoint));
    }
}
