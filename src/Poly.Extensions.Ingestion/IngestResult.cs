using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Contracts;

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
    /// <param name="boundaryCandidates">Every boundary command sink candidate, in any order.</param>
    /// <param name="contractFields">Every contract field declaration, in any order.</param>
    /// <param name="dataContracts">Every derived data-contract disagreement, in any order.</param>
    /// <param name="searchedMembers">The document and qualified identity of every member the front end counted, when it can state them.</param>
    public IngestResult(
        SourcePackage package, string producer, IEnumerable<ConversionFact> conversions, CoverageLedger coverage,
        int? members = null, IEnumerable<FailurePathFact>? failures = null, IEnumerable<AnalysisFinding>? findings = null,
        IEnumerable<CallableFact>? callables = null, IEnumerable<BoundaryCandidateFact>? boundaryCandidates = null,
        IEnumerable<ContractFieldFact>? contractFields = null, IEnumerable<DataContractFact>? dataContracts = null,
        IEnumerable<SourceMember>? searchedMembers = null) {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(producer);
        ArgumentNullException.ThrowIfNull(conversions);
        ArgumentNullException.ThrowIfNull(coverage);
        Package = package;
        Producer = producer;
        Coverage = coverage;
        Conversions = Number(package, conversions);
        Failures = NumberFailures(package, failures);
        ContractFields = NumberContractFields(package, contractFields);
        DataContracts = NumberDataContracts(package, dataContracts);
        SearchedMembers = NumberSearchedMembers(package, searchedMembers);
        Findings = NumberFindings(package, findings, Conversions, Failures, ContractFields, DataContracts);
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
    public IReadOnlyList<ContractFieldFact> ContractFields { get; }
    public IReadOnlyList<DataContractFact> DataContracts { get; }
    /// <summary>The document and qualified identity of each member the front end counted, in document then member order.</summary>
    public IReadOnlyList<SourceMember> SearchedMembers { get; }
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


    private static IReadOnlyList<ContractFieldFact> NumberContractFields(
        SourcePackage package, IEnumerable<ContractFieldFact>? contractFields) {
        if (contractFields is null)
            return [];
        var documents = package.Documents.Select(static document => document.Path).ToHashSet(StringComparer.Ordinal);
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var facts = new List<ContractFieldFact>();
        foreach (var fact in contractFields.Order(ContractFieldContentOrder)) {
            if (fact.Language != package.Language)
                throw new ArgumentException($"A '{fact.Language}' contract field is not from a '{package.Language}' package.", nameof(contractFields));
            if (fact.Span is not null && !documents.Contains(fact.Span.Document))
                throw new ArgumentException($"The package does not list '{fact.Span.Document}'.", nameof(contractFields));
            var first = fact.WithOccurrence(0);
            var occurrence = occurrences.GetValueOrDefault(first.Id);
            occurrences[first.Id] = occurrence + 1;
            facts.Add(first.WithOccurrence(occurrence));
        }
        return [.. facts];
    }

    private static IReadOnlyList<SourceMember> NumberSearchedMembers(
        SourcePackage package, IEnumerable<SourceMember>? searchedMembers) {
        if (searchedMembers is null)
            return [];
        var documents = package.Documents.Select(static document => document.Path).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<(string Document, string Member)>();
        var ordered = new List<SourceMember>();
        foreach (var member in searchedMembers
                     .OrderBy(static item => item.Document, StringComparer.Ordinal)
                     .ThenBy(static item => item.Member, StringComparer.Ordinal)) {
            ArgumentNullException.ThrowIfNull(member);
            if (!documents.Contains(member.Document))
                throw new ArgumentException($"The package does not list '{member.Document}'.", nameof(searchedMembers));
            if (seen.Add((member.Document, member.Member)))
                ordered.Add(member);
        }
        return ordered;
    }

    private static readonly Comparer<ContractFieldFact> ContractFieldContentOrder =
        Comparer<ContractFieldFact>.Create(static (left, right) => {
            var order = CompareNullableSpan(left.Span, right.Span);
            if (order != 0)
                return order;
            order = CompareContractField(left.Field, right.Field);
            if (order != 0)
                return order;
            order = CompareText((left.Language, right.Language),
                (left.Supported.ToString(), right.Supported.ToString()), (left.GapCode, right.GapCode));
            return order != 0 ? order : left.Occurrence.CompareTo(right.Occurrence);
        });

    private static int CompareNullableSpan(SourceSpan? left, SourceSpan? right) => (left, right) switch {
        (null, null) => 0,
        (null, _) => -1,
        (_, null) => 1,
        var (a, b) => SourceSpan.Compare(a, b),
    };

    private static int CompareContractField(ContractField left, ContractField right) {
        var order = left.Origin.Role.CompareTo(right.Origin.Role);
        if (order != 0)
            return order;
        order = CompareText(
            (left.Origin.Identity, right.Origin.Identity), (left.Name, right.Name),
            (left.Type.TypeSystem, right.Type.TypeSystem), (left.Type.Name, right.Type.Name));
        if (order != 0)
            return order;
        order = left.Type.Family.CompareTo(right.Type.Family);
        if (order != 0)
            return order;
        order = Nullable.Compare(left.Bounds.Length, right.Bounds.Length);
        if (order != 0)
            return order;
        order = left.Bounds.Unit.CompareTo(right.Bounds.Unit);
        if (order != 0)
            return order;
        order = Nullable.Compare(left.Bounds.Precision, right.Bounds.Precision);
        if (order != 0)
            return order;
        order = Nullable.Compare(left.Bounds.Scale, right.Bounds.Scale);
        if (order != 0)
            return order;
        order = left.Nullability.CompareTo(right.Nullability);
        if (order != 0)
            return order;
        order = CompareText(
            (left.Origin.Container, right.Origin.Container), (left.Origin.Member, right.Origin.Member),
            (left.Origin.Column?.Owner, right.Origin.Column?.Owner),
            (left.Origin.Column?.Table, right.Origin.Column?.Table),
            (left.Origin.Column?.Column, right.Origin.Column?.Column),
            (left.Origin.AnchorReference, right.Origin.AnchorReference));
        return order != 0 ? order : left.Origin.ExplicitNotNull.CompareTo(right.Origin.ExplicitNotNull);
    }

    private static IReadOnlyList<DataContractFact> NumberDataContracts(
        SourcePackage package, IEnumerable<DataContractFact>? dataContracts) {
        if (dataContracts is null)
            return [];
        var documents = package.Documents.Select(static document => document.Path).ToHashSet(StringComparer.Ordinal);
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var facts = new List<DataContractFact>();
        foreach (var fact in dataContracts.Order(DataContractContentOrder)) {
            var providerAnchored = fact.Provider is { } provider
                && provider.Language == fact.Language && provider.Document == fact.Span.Document;
            if (fact.Language != package.Language && !providerAnchored)
                throw new ArgumentException(
                    $"A '{fact.Language}' data contract is not from a '{package.Language}' package and is not anchored by a matching provider.",
                    nameof(dataContracts));
            if (!documents.Contains(fact.Span.Document) && !providerAnchored)
                throw new ArgumentException($"The package does not list '{fact.Span.Document}'.", nameof(dataContracts));
            var first = fact.WithOccurrence(0);
            var occurrence = occurrences.GetValueOrDefault(first.Id);
            occurrences[first.Id] = occurrence + 1;
            facts.Add(first.WithOccurrence(occurrence));
        }
        return [.. facts];
    }

    private static readonly Comparer<DataContractFact> DataContractContentOrder =
        Comparer<DataContractFact>.Create(static (left, right) => {
            var order = SourceSpan.Compare(left.Span, right.Span);
            if (order != 0)
                return order;
            order = left.Dimension.CompareTo(right.Dimension);
            if (order != 0)
                return order;
            order = left.Kind.CompareTo(right.Kind);
            if (order != 0)
                return order;
            order = CompareText((left.Site, right.Site), (left.Member, right.Member),
                (left.Local.Origin.Identity, right.Local.Origin.Identity),
                (left.Remote.Origin.Identity, right.Remote.Origin.Identity));
            return order != 0 ? order : left.Occurrence.CompareTo(right.Occurrence);
        });

    private static IReadOnlyList<AnalysisFinding> NumberFindings(
        SourcePackage package, IEnumerable<AnalysisFinding>? findings, IReadOnlyList<ConversionFact> conversions,
        IReadOnlyList<FailurePathFact> failures, IReadOnlyList<ContractFieldFact> contractFields,
        IReadOnlyList<DataContractFact> dataContracts) {
        if (findings is null)
            return [];
        var documents = package.Documents.Select(static document => document.Path).ToHashSet(StringComparer.Ordinal);
        var baseIdById = new Dictionary<string, string>(StringComparer.Ordinal);
        var occurrencesById = new Dictionary<string, int>(StringComparer.Ordinal);
        var numberedIdsByBase = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void IndexFact(string id, string baseId, int occurrence) {
            baseIdById[id] = baseId;
            occurrencesById[id] = occurrence;
            if (!numberedIdsByBase.TryGetValue(baseId, out var ids))
                numberedIdsByBase[baseId] = ids = [];
            ids.Add(id);
        }
        foreach (var fact in conversions)
            IndexFact(fact.Id, fact.WithOccurrence(0).Id, fact.Occurrence);
        foreach (var fact in failures)
            IndexFact(fact.Id, fact.WithOccurrence(0).Id, fact.Occurrence);
        foreach (var fact in contractFields)
            IndexFact(fact.Id, fact.WithOccurrence(0).Id, fact.Occurrence);
        foreach (var fact in dataContracts)
            IndexFact(fact.Id, fact.WithOccurrence(0).Id, fact.Occurrence);
        foreach (var ids in numberedIdsByBase.Values)
            ids.Sort((left, right) => occurrencesById[left].CompareTo(occurrencesById[right]));
        var used = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<AnalysisFinding>();
        foreach (var finding in findings.Order(FindingOrder)) {
            var providerAnchored = finding.FactKind == AnalysisFactKinds.DataContract
                && finding.ContractProvider is { } provider
                && provider.Language == finding.Language && provider.Document == finding.Span.Document;
            if (finding.Language != package.Language && !providerAnchored)
                throw new ArgumentException($"A '{finding.Language}' finding is not from a '{package.Language}' package.", nameof(findings));
            if (!documents.Contains(finding.Span.Document) && !providerAnchored)
                throw new ArgumentException($"The package does not list '{finding.Span.Document}'.", nameof(findings));
            if (!baseIdById.TryGetValue(finding.Id, out var baseId))
                throw new ArgumentException($"Finding '{finding.Id}' names no fact of the package.", nameof(findings));
            var assignedId = used.Add(finding.Id)
                ? finding.Id
                : numberedIdsByBase[baseId].FirstOrDefault(used.Add);
            if (assignedId is null)
                throw new ArgumentException($"The package has two findings with id '{finding.Id}'.", nameof(findings));
            ordered.Add(Rekey(finding, assignedId, occurrencesById[assignedId]));
        }
        return ordered;
    }

    private static AnalysisFinding Rekey(AnalysisFinding finding, string id, int occurrence) =>
        finding.Id == id && finding.Occurrence == occurrence ? finding : new AnalysisFinding(
            id, finding.Language, finding.Span, finding.Member, finding.FactKind, finding.Kind, finding.Site,
            finding.Category, finding.Traits, finding.Severity, finding.Code, finding.Message, occurrence,
            SourceType: finding.SourceType, TargetType: finding.TargetType, InnerKind: finding.InnerKind,
            IsImplicit: finding.IsImplicit, Method: finding.Method, Constant: finding.Constant,
            Handler: finding.Handler, Propagation: finding.Propagation, Crossing: finding.Crossing,
            Transaction: finding.Transaction, Evidence: finding.Evidence, Provider: finding.Provider,
            ContractDimension: finding.ContractDimension, ContractLocal: finding.ContractLocal,
            ContractRemote: finding.ContractRemote, ContractCounterpart: finding.ContractCounterpart,
            ContractProvider: finding.ContractProvider);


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
            (left.Member, right.Member), (left.Id, right.Id), (left.Category, right.Category),
            (string.Join("\u001f", left.Traits), string.Join("\u001f", right.Traits)),
            (left.Code, right.Code), (left.Severity, right.Severity), (left.Message, right.Message));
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
