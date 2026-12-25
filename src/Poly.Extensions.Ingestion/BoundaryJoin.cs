using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Extensions.Ingestion;

public sealed record BoundaryJoinRequest(
    IngestResult Consumer,
    IReadOnlyList<IngestResult> Providers,
    IBoundaryTextResolver? Resolver = null,
    BoundaryMap? Map = null);

public sealed record BoundaryJoinResult(
    IReadOnlyList<FailurePathFact> Facts,
    IReadOnlyList<AnalysisFinding> Findings,
    IReadOnlyList<CoverageLedgerEntry> Coverage);

/// <summary>
/// Joins consumer boundary candidates with provider callable summaries and failure paths. The join is neutral: no host
/// or language specifics live here, provider findings are never copied into the consumer, and every unresolved or
/// conflicting site stays in the coverage ledger instead of becoming a derived claim.
/// </summary>
public static class BoundaryJoin {
    public const string BoundaryCode = "FLP0100";

    private const string ProviderSwallowMessage =
        "Provider callable '{0}' swallows a failure in a handler; the consumer cannot observe it across the boundary.";
    private const string ProviderTransactionMessage =
        "Provider callable '{0}' performs transaction control in a failure handler; the consumer cannot make that atomic.";
    private const string ConsumerCatchAllMessage =
        "Provider callable '{0}' may raise and the consumer catches all failures here and returns normally, so the boundary failure is swallowed.";
    private const string ConsumerAsyncVoidMessage =
        "Provider callable '{0}' may raise inside an async void consumer callable; a boundary failure becomes an unhandled async void exception.";
    private const string ConsumerDroppedTaskMessage =
        "Provider callable '{0}' may raise and the consumer discards the task returned by this boundary call, so the failure is unobserved.";

    public static BoundaryJoinResult Join(BoundaryJoinRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Consumer);
        ArgumentNullException.ThrowIfNull(request.Providers);
        var consumer = request.Consumer;
        var providers = request.Providers;
        var providerCallables = providers.SelectMany(static provider => provider.Callables).ToList();
        var resolvedMap = request.Map?.Resolve(providerCallables) ?? [];
        var callableInfo = new Dictionary<string, (IngestResult Provider, CallableFact Callable)>(StringComparer.Ordinal);
        // A callable id names a language, member and parameter types, not a package: two provider packages that both
        // define it leave the endpoint undecided, so neither provider's facts are claimed for it.
        var duplicatedCallables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in providers.Distinct()) {
            foreach (var callable in provider.Callables) {
                if (!callableInfo.TryAdd(callable.Id, (provider, callable)))
                    duplicatedCallables.Add(callable.Id);
            }
        }

        var consumerCallableMembers = consumer.Callables
            .GroupBy(static callable => callable.Id, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First().Member, StringComparer.Ordinal);
        var coverage = new List<CoverageLedgerEntry>();
        var coverageKeys = new HashSet<string>(StringComparer.Ordinal);
        void AddCoverage(CoverageEntryKind kind, string construct, string code, SourceSpan? span = null, string? member = null) {
            var key = $"{kind}\u001f{construct}\u001f{code}\u001f{span?.Document}\u001f{span?.Line}\u001f{span?.Column}\u001f{span?.EndLine}\u001f{span?.EndColumn}\u001f{member}";
            if (coverageKeys.Add(key))
                coverage.Add(new CoverageLedgerEntry(kind, construct, code, span?.Document, span, member));
        }

        // A provider package's own gaps are not consumer documents; label them as provider-join entries.
        foreach (var provider in providers.OrderBy(static item => item.Package.Id, StringComparer.Ordinal)
                     .ThenBy(static item => item.Package.Root, StringComparer.Ordinal)) {
            foreach (var entry in provider.Coverage.Entries) {
                var key = $"provider\u001f{provider.Package.Id}\u001f{provider.Package.Root}\u001f{entry.Kind}\u001f{entry.Construct}\u001f{entry.Code}";
                if (coverageKeys.Add(key))
                    coverage.Add(new CoverageLedgerEntry(
                        CoverageEntryKind.ConstructNotWalked,
                        $"boundary-provider:{provider.Package.Id}:{entry.Construct}", entry.Code));
            }
        }

        var mapByCandidate = new Dictionary<int, List<BoundaryEndpoint>>();
        for (var edgeIndex = 0; edgeIndex < resolvedMap.Count; edgeIndex++) {
            var (edge, endpoint) = resolvedMap[edgeIndex];
            var matched = false;
            for (var candidateIndex = 0; candidateIndex < consumer.BoundaryCandidates.Count; candidateIndex++) {
                var candidate = consumer.BoundaryCandidates[candidateIndex];
                if (!MatchesMapEdge(edge, candidate, consumerCallableMembers))
                    continue;
                matched = true;
                if (!mapByCandidate.TryGetValue(candidateIndex, out var endpoints))
                    mapByCandidate[candidateIndex] = endpoints = [];
                if (!endpoints.Any(existing => existing.CallableId == endpoint.CallableId))
                    endpoints.Add(endpoint);
            }
            if (!matched)
                AddCoverage(CoverageEntryKind.ConstructNotWalked, "boundary-map", "map-no-consumer",
                    member: edge.Consumer ?? edge.Site);
        }

        var facts = new List<FailurePathFact>();
        var factKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var candidateIndex = 0; candidateIndex < consumer.BoundaryCandidates.Count; candidateIndex++) {
            var candidate = consumer.BoundaryCandidates[candidateIndex];
            var inferred = new List<BoundaryEndpoint>();
            var hasDeclared = mapByCandidate.TryGetValue(candidateIndex, out var declared) && declared is { Count: > 0 };
            if (candidate.CommandKind == BoundaryCommandKind.Dynamic) {
                if (!hasDeclared)
                    AddCoverage(CoverageEntryKind.ConstructNotWalked, "boundary-command", "dynamic-text",
                        candidate.Span, candidate.Member);
            }
            else if (request.Resolver is null) {
                AddCoverage(CoverageEntryKind.ConstructNotWalked, "boundary-command", "no-resolver",
                    candidate.Span, candidate.Member);
            }
            else {
                BoundaryTextResolution resolution;
                try {
                    resolution = request.Resolver.Resolve(candidate.CommandText!, providerCallables);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException) {
                    resolution = BoundaryTextResolution.Unresolved(unparseable: true);
                }
                if (resolution.Unparseable)
                    AddCoverage(CoverageEntryKind.ConstructNotWalked, "boundary-command", "unparseable-command",
                        candidate.Span, candidate.Member);
                // A parsed command text with no call-like qualification is call-free SQL, not a coverage gap.
                foreach (var call in resolution.Calls) {
                    switch (call.Outcome) {
                        case BoundaryCallResolution.Resolved:
                            foreach (var endpoint in call.Endpoints) {
                                if (!inferred.Any(existing => existing.CallableId == endpoint.CallableId))
                                    inferred.Add(endpoint);
                            }
                            break;
                        case BoundaryCallResolution.Unmapped:
                            AddCoverage(CoverageEntryKind.ConstructNotWalked, $"boundary-call:{call.Call.Routine}",
                                "unmapped-endpoint", candidate.Span, candidate.Member);
                            break;
                        case BoundaryCallResolution.Ambiguous:
                            AddCoverage(CoverageEntryKind.ConstructNotWalked, $"boundary-call:{call.Call.Routine}",
                                "ambiguous-endpoint", candidate.Span, candidate.Member);
                            break;
                        default:
                            throw new InvalidOperationException($"Unknown boundary call resolution '{call.Outcome}'.");
                    }
                }
            }

            if (!hasDeclared)
                declared = null;
            var conflict = declared is { Count: > 0 } && inferred.Count > 0
                && !SameEndpoints(declared, inferred);
            if (conflict) {
                AddCoverage(CoverageEntryKind.ConstructNotWalked, "boundary-map", "conflict",
                    candidate.Span, candidate.Member);
                continue;
            }
            var endpointsToUse = declared is { Count: > 0 } ? declared : inferred;
            var evidence = declared is { Count: > 0 } ? BoundaryEvidence.DeclaredMap : BoundaryEvidence.Inferred;
            foreach (var endpoint in endpointsToUse.OrderBy(static item => item.CallableId, StringComparer.Ordinal)) {
                if (!callableInfo.TryGetValue(endpoint.CallableId, out var info)) {
                    AddCoverage(CoverageEntryKind.ConstructNotWalked, "boundary-provider", "provider-missing",
                        candidate.Span, candidate.Member);
                    continue;
                }
                if (duplicatedCallables.Contains(endpoint.CallableId)) {
                    AddCoverage(CoverageEntryKind.ConstructNotWalked, $"boundary-provider:{info.Callable.Signature}",
                        "provider-duplicate", candidate.Span, candidate.Member);
                    continue;
                }
                if (!DeriveFacts(candidate, endpoint, info.Provider, info.Callable, evidence, facts, factKeys))
                    AddCoverage(CoverageEntryKind.ConstructNotWalked, $"boundary-provider:{info.Callable.Signature}",
                        "provider-overload-unattributed", candidate.Span, candidate.Member);
            }
        }

        var orderedFacts = facts
            .OrderBy(static fact => fact.Span.Document, StringComparer.Ordinal)
            .ThenBy(static fact => fact.Span.Line)
            .ThenBy(static fact => fact.Span.Column)
            .ThenBy(static fact => fact.Id, StringComparer.Ordinal)
            .ToList();
        var findings = orderedFacts.Select(AnalysisFinding.ForFailure).ToList();
        var orderedCoverage = coverage
            .OrderBy(static entry => entry.Document, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Span, Comparer<SourceSpan?>.Create(static (left, right) =>
                left is null ? right is null ? 0 : -1 : right is null ? 1 : SourceSpan.Compare(left, right)))
            .ThenBy(static entry => entry.Kind)
            .ThenBy(static entry => entry.Construct, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Code, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Member, StringComparer.Ordinal)
            .ToList();
        return new BoundaryJoinResult(orderedFacts, findings, orderedCoverage);
    }

    private static bool MatchesMapEdge(
        BoundaryMapEdge edge, BoundaryCandidateFact candidate, IReadOnlyDictionary<string, string> consumerCallableMembers) {
        if (edge.Site is not null && edge.Site != candidate.Site)
            return false;
        if (edge.Consumer is null)
            return true;
        if (edge.Consumer == candidate.Member || edge.Consumer == candidate.ConsumerCallableId)
            return true;
        return consumerCallableMembers.TryGetValue(candidate.ConsumerCallableId, out var member) && edge.Consumer == member;
    }

    private static bool SameEndpoints(IReadOnlyList<BoundaryEndpoint> left, IReadOnlyList<BoundaryEndpoint> right) =>
        left.Select(static endpoint => endpoint.CallableId).Order(StringComparer.Ordinal)
            .SequenceEqual(right.Select(static endpoint => endpoint.CallableId).Order(StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>Derives the boundary facts of one endpoint. Returns false when a provider failure path names the
    /// endpoint's member but cannot be told apart from another overload's; those paths are then claimed for no
    /// overload, and the caller ledgers the gap.</summary>
    private static bool DeriveFacts(
        BoundaryCandidateFact candidate, BoundaryEndpoint endpoint, IngestResult provider, CallableFact callable,
        BoundaryEvidence evidence, List<FailurePathFact> facts, HashSet<string> keys) {
        var providerFacts = new List<FailurePathFact>();
        var attributed = true;
        foreach (var fact in provider.Failures) {
            switch (OwnerOf(fact.Member, provider.Callables)) {
                case { } owner when owner.Id == callable.Id:
                    providerFacts.Add(fact);
                    break;
                case null when MatchesCallable(fact.Member, callable.Member):
                    attributed = false;
                    break;
            }
        }
        var anyProviderFact = providerFacts.FirstOrDefault();
        var category = $"{candidate.Language}.boundary";

        FailureProviderReference Reference(FailurePathFact? fact) => new(
            provider.Package.Language, provider.Package.Root,
            fact?.Span.Document, fact?.Span, callable.Member, callable.Id);

        void Add(string site, FailurePathSeverity severity, string message, FailureHandler? handler,
            FailurePropagation propagation, FailureCrossing crossing, FailurePathTraits traits,
            FailureTransaction? transaction, FailureProviderReference reference, string cause) {
            var key = $"{candidate.Id}\u001f{callable.Id}\u001f{site}\u001f{cause}";
            if (!keys.Add(key))
                return;
            var fact = new FailurePathFact(
                candidate.Language, candidate.Span, candidate.Member, FailurePathKind.BoundaryReachability, site,
                category, handler, propagation, crossing, traits, BoundaryCode, severity,
                string.Format(System.Globalization.CultureInfo.InvariantCulture, message, callable.Member),
                transaction, Occurrence: 0, Evidence: evidence, Provider: reference);
            facts.Add(fact);
        }

        var crossing = new FailureCrossing(true, Callee: callable.Id, Boundary: candidate.ConsumerCallableId, Condition: null);
        var traits = FailurePathTraits.Boundary | FailurePathTraits.Interprocedural;

        // A provider handler that swallows its failure: the consumer cannot see it. Keep the provider fact's severity.
        var swallowed = providerFacts.FirstOrDefault(static fact => fact.Kind == FailurePathKind.SwallowedFailure);
        if (swallowed is not null) {
            Add($"{candidate.Language}.boundary.provider-swallow", swallowed.Severity,
                ProviderSwallowMessage, swallowed.Handler, FailurePropagation.Swallowed, crossing, traits,
                null, Reference(swallowed), "provider-swallow");
        }

        // Transaction control in a provider failure handler, derived only from the provider's own handler fact.
        foreach (var providerFact in providerFacts.Where(static fact =>
                     fact.Kind == FailurePathKind.TransactionInHandler && fact.Transaction is not null)) {
            var transaction = providerFact.Transaction!;
            Add($"{candidate.Language}.boundary.provider-transaction", providerFact.Severity,
                ProviderTransactionMessage, providerFact.Handler, FailurePropagation.Swallowed, crossing, traits,
                transaction, Reference(providerFact),
                $"provider-transaction:{transaction.Action}:{transaction.Savepoint}");
        }

        var mayRaise = callable.AlwaysRaises || callable.ExceptionNames.Count > 0 || callable.Unknown
            || !callable.ReturnsNormally || providerFacts.Count > 0;
        if (!mayRaise)
            return attributed;

        if (candidate.CatchContext == BoundaryCatchContext.Swallows && candidate.Handler?.CatchesAll == true) {
            Add($"{candidate.Language}.boundary.consumer-catch-all", FailurePathSeverity.Warning,
                ConsumerCatchAllMessage, candidate.Handler, FailurePropagation.Swallowed, crossing, traits,
                null, Reference(anyProviderFact), "consumer-catch-all");
        }
        if (candidate.AsyncVoidEnclosing) {
            Add($"{candidate.Language}.boundary.consumer-async-void", FailurePathSeverity.Hint,
                ConsumerAsyncVoidMessage, null, FailurePropagation.Unobserved, crossing, traits,
                null, Reference(anyProviderFact), "consumer-async-void");
        }
        if (candidate.DiscardedTask) {
            Add($"{candidate.Language}.boundary.consumer-dropped-task", FailurePathSeverity.Hint,
                ConsumerDroppedTaskMessage, null, FailurePropagation.Unobserved, crossing, traits,
                null, Reference(anyProviderFact), "consumer-dropped-task");
        }
        return attributed;
    }

    /// <summary>The one provider callable a failure path belongs to: the callable whose signature it names, else the only
    /// callable whose member it names; null when it names none, or several overloads and no signature.</summary>
    private static CallableFact? OwnerOf(string? factMember, IReadOnlyList<CallableFact> callables) {
        if (factMember is null)
            return null;
        CallableFact? byName = null;
        var byNameCount = 0;
        foreach (var callable in callables) {
            if (callable.Signature == factMember)
                return callable;
            if (MatchesCallable(factMember, callable.Member)) {
                byName = callable;
                byNameCount++;
            }
        }
        return byNameCount == 1 ? byName : null;
    }

    private static bool MatchesCallable(string? factMember, string callableMember) =>
        factMember is not null
        && (factMember == callableMember
            || factMember.StartsWith(callableMember + "(", StringComparison.Ordinal)
            || factMember.StartsWith(callableMember + "<", StringComparison.Ordinal));
}
