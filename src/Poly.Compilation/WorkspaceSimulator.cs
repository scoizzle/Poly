using System.Globalization;
using System.Text;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Storage;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Compilation;

/// <summary>How a workspace simulator delivers observed subscription facts.</summary>
public enum WorkspaceDeliveryMode {
    /// <summary>Default: owned domains dispatch synchronously in the caller's execution context.</summary>
    Synchronous,
    /// <summary>Explicit external/cross-service relay simulation: hold facts until an explicit drain.</summary>
    DeferredExternalRelay,
}

/// <summary>One subscriber-only subscription fact observed at a producer stage-entry boundary (transition or create).</summary>
public sealed record WorkspaceSubscriptionFact(
    string FactId,
    string SubscriptionId,
    string ConsumerDomain,
    string ConsumerEntity,
    string? ConsumerStage,
    string RelationshipName,
    string ProducerDomain,
    string ProducerEntity,
    string ProducerKey,
    long Version,
    string ObservableKind,
    string ObservableName,
    IReadOnlyList<object?> CarriedValues,
    IReadOnlyDictionary<string, object?> CarriedFields,
    string IdempotencyKey,
    long Sequence,
    int Hop = 0) {
    /// <summary>The producer aggregate key.</summary>
    public string AggregateId => ProducerKey;
    /// <summary>The producer entity name.</summary>
    public string EntityName => ProducerEntity;
    /// <summary>True when this fact's commit group crosses a storage boundary and travels through the outbox relay.</summary>
    public bool IsBoundary { get; init; }
    /// <summary>Why this fact crosses a storage boundary, when <see cref="IsBoundary"/> is true.</summary>
    public string? BoundaryReason { get; init; }
}

/// <summary>One receiver delivery attempted for a subscriber-only subscription fact.</summary>
public sealed record WorkspaceSubscriptionDelivery(
    string FactId,
    string SubscriptionId,
    string ProducerDomain,
    string ProducerEntity,
    string ProducerKey,
    long Version,
    string ConsumerDomain,
    string ConsumerEntity,
    string? InstanceId,
    bool Succeeded,
    ModuleFailure? Failure,
    string? Message);

/// <summary>A read-only, cycle-free snapshot of one simulator instance: scalar properties plus related instance ids.</summary>
public sealed record WorkspaceInstanceSnapshot(
    string Domain,
    string Id,
    string EntityName,
    string? Stage,
    IReadOnlyDictionary<string, object?> Properties,
    IReadOnlyDictionary<string, IReadOnlyList<string>> RelatedInstanceIds);

/// <summary>The outcome of one simulator step, plus subscription facts recorded and deliveries attempted.</summary>
public sealed record WorkspaceSimStep(
    string Op,
    bool Succeeded,
    string Domain,
    string? InstanceId,
    ModuleFailure? Failure,
    string? Message,
    object? Value = null) {
    /// <summary>Subscription facts recorded by this step, in observation order.</summary>
    public IReadOnlyList<WorkspaceSubscriptionFact> SubscriptionFacts { get; init; } = [];

    /// <summary>Subscription deliveries attempted by this step, in delivery order.</summary>
    public IReadOnlyList<WorkspaceSubscriptionDelivery> SubscriptionDeliveries { get; init; } = [];

    /// <summary>True when a subscription receiver delivery failed and stopped the step.</summary>
    public bool HasSubscriptionDeliveryFailure => SubscriptionDeliveries.Any(delivery => !delivery.Succeeded);
}

/// <summary>
/// Deterministic multi-domain workspace simulator over per-domain lowered modules. Each domain
/// keeps its own <see cref="ModuleInstanceExecutor"/> and instance dictionary (no shared entity
/// graph). Owned-domain delivery is synchronous in the caller's execution context by default: a
/// producer stage entry (a stage transition performed by an action, or creation into an initial
/// stage) observed by a subscriber subscription is delivered
/// immediately to its receiver rows in deterministic consumer order (each receiver its own
/// domain run; dispatch stops at the first failed delivery and rolls the whole step back
/// atomically, producer and receiver mutations alike). <see cref="WorkspaceDeliveryMode.DeferredExternalRelay"/> is the
/// explicit external/cross-service relay simulation: facts wait in the deferred relay queue
/// until <see cref="Drain"/>. A direct cross-domain action invoke, field read, or policy read
/// lowered to a threaded access port dispatches to the producer domain's executor on the same
/// simulator; a producer failure is returned with its original kind, path and guard, and a failed
/// step rolls back every domain.</summary>
public sealed class WorkspaceSimulator {
    private readonly IReadOnlyList<DomainState> _domains;
    private readonly Dictionary<string, DomainState> _byId;
    private Dictionary<(string ProducerDomain, string ProducerEntity), List<SubscriptionPlanEntry>>?
        _subscriptionEntriesByProducer;
    private readonly Queue<WorkspaceSubscriptionFact> _externalSubscriptionRelayQueue = new();
    private Queue<WorkspaceSubscriptionFact>? _factDispatchQueue;
    private long _factSequence;
    private readonly List<WorkspaceSubscriptionFact> _recordedFacts = [];
    private readonly List<WorkspaceSubscriptionDelivery> _subscriptionDeliveries = [];
    private readonly List<WorkspaceSubscriptionFact> _pendingCrossDomainFacts = [];
    private readonly List<WorkspaceSubscriptionFact> _deadLetteredFacts = [];
    private readonly Dictionary<(string SubscriptionId, string ProducerKey, long Version), int> _subscriptionFactAttempts = [];
    private HashSet<string>? _activeFactKeys;
    private SubscriptionDispatchGroup? _activeSubscriptionGroup;
    private HashSet<string>? _relayDeliveredKeys;
    private const int SubscriptionCycleLimit = 1000;

    private WorkspaceDeliveryMode _deliveryMode = WorkspaceDeliveryMode.Synchronous;
    private Principal? _principal;

    /// <summary>
    /// Owned-domain delivery mode. <see cref="WorkspaceDeliveryMode.Synchronous"/> (default)
    /// delivers subscription facts in the caller's execution context immediately after the producer
    /// run; <see cref="WorkspaceDeliveryMode.DeferredExternalRelay"/> simulates an external/cross-service
    /// relay that holds facts until <see cref="Drain"/>. Changing modes mid-flight is refused so
    /// a pending external relay queue can never be mistaken for synchronous owned-domain state.
    /// </summary>
    public WorkspaceDeliveryMode DeliveryMode {
        get => _deliveryMode;
        set {
            if (!Enum.IsDefined(value))
                throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown workspace delivery mode.");
            if (_factDispatchQueue is not null)
                throw new InvalidOperationException("Cannot change workspace delivery mode during an active dispatch.");
            if (value == _deliveryMode)
                return;
            if (_externalSubscriptionRelayQueue.Count > 0)
                throw new InvalidOperationException(
                    "Cannot change workspace delivery mode while external relay subscription facts are pending; drain or reset first.");
            _deliveryMode = value;
        }
    }

    /// <summary>Subscription facts waiting in the explicit deferred external-relay queue.</summary>
    public int PendingSubscriptionFactCount => _externalSubscriptionRelayQueue.Count;

    /// <summary>Every subscription fact observed so far, in observation order.</summary>
    public IReadOnlyList<WorkspaceSubscriptionFact> RecordedSubscriptionFacts => _recordedFacts;

    /// <summary>Every subscription receiver delivery attempted so far, in delivery order.</summary>
    public IReadOnlyList<WorkspaceSubscriptionDelivery> SubscriptionDeliveries => _subscriptionDeliveries;

    /// <summary>Deferred-relay subscription facts that exceeded the hop cap and were not delivered.</summary>
    public IReadOnlyList<WorkspaceSubscriptionFact> DeadLetteredSubscriptionFacts => _deadLetteredFacts;

    public WorkspaceSimulator(WorkspaceCompileResult compiled) : this(RequireDocuments(compiled)) { }

    public WorkspaceSimulator(IReadOnlyList<CompileResult> documents) {
        ArgumentNullException.ThrowIfNull(documents);
        if (documents.Count == 0)
            throw new ArgumentException("A workspace simulator needs at least one compiled domain.", nameof(documents));
        var states = new List<DomainState>();
        foreach (var document in documents) {
            if (!document.Succeeded || document.Domain is null || document.Analysis is null)
                throw new InvalidOperationException(
                    $"Workspace simulation needs a clean compile for '{document.File}': " +
                    string.Join("; ", document.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
            var id = document.Domain.Name.ToLowerInvariant();
            if (states.Any(state => string.Equals(state.Id, id, StringComparison.Ordinal)))
                throw new InvalidOperationException($"Domain '{document.Domain.Name}' appears more than once in the workspace.");
            states.Add(new DomainState(document.Domain, document.Analysis, id, document.Session));
        }
        _domains = TopologicalOrder(states);
        _byId = _domains.ToDictionary(state => state.Id, state => state, StringComparer.Ordinal);
    }

    private T WithPrincipal<T>(Principal? principal, Func<T> run) {
        var previous = _principal;
        _principal = principal;
        try {
            return run();
        }
        finally {
            _principal = previous;
        }
    }

    private static IReadOnlyList<CompileResult> RequireDocuments(WorkspaceCompileResult compiled) {
        ArgumentNullException.ThrowIfNull(compiled);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(
                "Workspace simulation refused: " + string.Join("; ",
                    compiled.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        return compiled.Documents;
    }

    /// <summary>Domain ids in dependency (topological) order, deterministic ordinal tie-break.</summary>
    public IReadOnlyList<string> DomainIds => [.. _domains.Select(domain => domain.Id)];

    /// <summary>The domain's executor when one has been created, for tests that hold reset reuse to its identity.</summary>
    internal ModuleInstanceExecutor? ExecutorIfCreated(string domain) =>
        TryDomain(domain, out var state) ? state.ExecutorIfCreated : null;

    /// <summary>Creates an instance in one domain. Returns the created stable host instance id.</summary>
    public WorkspaceSimStep Create(
        string domain, string entityName, IReadOnlyDictionary<string, object?>? properties = null,
        Principal? principal = null) =>
        WithPrincipal(principal, () => CreateCore(domain, entityName, properties));

    private WorkspaceSimStep CreateCore(
        string domain, string entityName, IReadOnlyDictionary<string, object?>? properties) {
        if (!TryDomain(domain, out var state))
            return StepFailure("create", domain, null,
                new ModuleFailure(FailureKind.Argument, $"Domain '{domain}' is not in the workspace.", null, null),
                $"Domain '{domain}' is not in the workspace.");
        var snapshot = CaptureWorkspace();
        var previousFactKeys = _activeFactKeys;
        _activeFactKeys = new HashSet<string>(StringComparer.Ordinal);
        try {
            ModuleOutcome outcome;
            try {
                outcome = state.Executor.Create(entityName, properties ?? new Dictionary<string, object?>(), _principal);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) {
                return StepFailure("create", state.Id, null,
                    new ModuleFailure(FailureKind.Argument, ex.Message, $"{entityName}.Create", null), ex.Message);
            }
            if (!outcome.Succeeded || outcome.Instance is not { } instance)
                return StepFailure("create", state.Id, null, outcome.Failure, $"Failed to create '{entityName}'.");
            state.CreatedInstances[instance.Id] = ++state.CreatedCount;
            var stageAfter = StageOf(state.Domain, instance);
            var (observedFacts, factFailure) = ObserveCreateFacts(state, instance, stageAfter);
            if (factFailure is not null) {
                RestoreWorkspace(snapshot);
                return StepFailure("create", state.Id, null, factFailure, factFailure.Message);
            }
            var relayQueueCount = _externalSubscriptionRelayQueue.Count;
            var recordedFacts = RecordSubscriptionFacts(observedFacts, queue: true);
            var inlineFacts = recordedFacts.Where(fact => !fact.IsBoundary).ToList();
            var deliveries = DeliveryMode == WorkspaceDeliveryMode.Synchronous && inlineFacts.Count > 0
                ? DispatchSynchronously(inlineFacts)
                : new SynchronousDispatchResult([]);
            var step = new WorkspaceSimStep("create", true, state.Id, instance.Id, null,
                $"Instance '{instance.Id}' of '{entityName}' created.") {
                SubscriptionFacts = recordedFacts,
                SubscriptionDeliveries = deliveries.Facts,
            };
            var failedFact = deliveries.Facts.FirstOrDefault(delivery => !delivery.Succeeded);
            if (failedFact is not null) {
                RestoreWorkspace(snapshot);
                TrimRelayQueue(relayQueueCount);
                var failure = failedFact.Failure
                    ?? new ModuleFailure(FailureKind.Constraint, failedFact.Message ?? "Subscription handler failed.", null, null);
                return step with {
                    Succeeded = false,
                    InstanceId = null,
                    Failure = failure,
                    Message = failedFact.Message ?? "Subscription handler failed.",
                    SubscriptionFacts = [],
                };
            }
            return step;
        }
        finally {
            _activeFactKeys = previousFactKeys;
        }
    }

    /// <summary>
    /// Invokes one action on one domain instance. Direct cross-domain access ports reach producer
    /// domains through this simulator's shared instances; a failed action or handler restores every
    /// domain and the recorded traces to the pre-step snapshot. Observed event contracts are
    /// delivered in the caller's execution context before the step returns in the default
    /// synchronous mode; explicit deferred external-relay mode holds them for <see cref="Drain"/>.
    /// </summary>
    public WorkspaceSimStep Invoke(
        string domain, string instanceId, string actionName, IReadOnlyDictionary<string, object?>? args = null,
        Principal? principal = null) =>
        WithPrincipal(principal, () => InvokeEntry(domain, instanceId, actionName, args));

    private WorkspaceSimStep InvokeEntry(
        string domain, string instanceId, string actionName, IReadOnlyDictionary<string, object?>? args) {
        if (!TryDomain(domain, out var state))
            return StepFailure("invoke", domain, instanceId,
                new ModuleFailure(FailureKind.Argument, $"Domain '{domain}' is not in the workspace.", null, null),
                $"Domain '{domain}' is not in the workspace.");
        var snapshot = CaptureWorkspace();
        var relayQueueCount = _externalSubscriptionRelayQueue.Count;
        var previousFactKeys = _activeFactKeys;
        _activeFactKeys = new HashSet<string>(StringComparer.Ordinal);
        try {
            var step = InvokeCore(state, instanceId, actionName, args, triggerSubscriptions: true);
            if (!step.Succeeded) {
                RestoreWorkspace(snapshot);
                TrimRelayQueue(relayQueueCount);
                return step;
            }
            if (DeliveryMode != WorkspaceDeliveryMode.Synchronous || _factDispatchQueue is not null)
                return step;
            var inlineFacts = step.SubscriptionFacts.Where(fact => !fact.IsBoundary).ToList();
            if (inlineFacts.Count == 0)
                return step;
            var dispatched = DispatchSynchronously(inlineFacts);
            var factDeliveries = step.SubscriptionDeliveries.Concat(dispatched.Facts).ToList();
            var failedFact = factDeliveries.FirstOrDefault(delivery => !delivery.Succeeded);
            if (failedFact is null) {
                return step with {
                    SubscriptionDeliveries = factDeliveries,
                };
            }
            RestoreWorkspace(snapshot);
            TrimRelayQueue(relayQueueCount);
            return step with {
                Succeeded = false,
                Failure = failedFact.Failure
                    ?? new ModuleFailure(FailureKind.Constraint, failedFact.Message ?? "Subscription handler failed.", null, null),
                Message = failedFact.Message ?? "Subscription handler failed.",
                SubscriptionFacts = [],
                SubscriptionDeliveries = factDeliveries,
            };
        }
        finally {
            _activeFactKeys = previousFactKeys;
        }
    }

    private sealed record DomainSnapshot(
        Poly.DomainModeling.Runtime.ModuleExecutorSnapshot? Executor,
        long Revision,
        Dictionary<string, long> CreatedInstances,
        Dictionary<string, long> InstanceVersions,
        long CreatedCount);

    private sealed record WorkspaceSnapshot(
        DomainSnapshot[] Domains,
        int RecordedFactCount,
        int SubscriptionDeliveryCount,
        long FactSequence);

    private WorkspaceSnapshot CaptureWorkspace() => new(
        [.. _domains.Select(state => state.Capture())],
        _recordedFacts.Count,
        _subscriptionDeliveries.Count,
        _factSequence);

    private void RestoreWorkspace(WorkspaceSnapshot snapshot) {
        for (var index = 0; index < _domains.Count; index++)
            _domains[index].Restore(snapshot.Domains[index]);
        if (_recordedFacts.Count > snapshot.RecordedFactCount)
            _recordedFacts.RemoveRange(snapshot.RecordedFactCount, _recordedFacts.Count - snapshot.RecordedFactCount);
        if (_subscriptionDeliveries.Count > snapshot.SubscriptionDeliveryCount)
            _subscriptionDeliveries.RemoveRange(snapshot.SubscriptionDeliveryCount,
                _subscriptionDeliveries.Count - snapshot.SubscriptionDeliveryCount);
        _factSequence = snapshot.FactSequence;
    }

    private sealed record SynchronousDispatchResult(
        IReadOnlyList<WorkspaceSubscriptionDelivery> Facts);

    private SynchronousDispatchResult DispatchSynchronously(
        IEnumerable<WorkspaceSubscriptionFact> facts) {
        if (_factDispatchQueue is not null)
            throw new InvalidOperationException(
                "Workspace dispatch is already active; nested synchronous delivery must flow through the active dispatch queue.");
        _factDispatchQueue = new Queue<WorkspaceSubscriptionFact>();
        var previousGroup = _activeSubscriptionGroup;
        _activeSubscriptionGroup = new SubscriptionDispatchGroup();
        var factAttempts = new List<WorkspaceSubscriptionDelivery>();
        try {
            foreach (var fact in facts) {
                if (!DispatchFactDepthFirst(fact, factAttempts))
                    break;
            }
        }
        finally {
            _factDispatchQueue = null;
            _activeSubscriptionGroup = previousGroup;
        }
        return new SynchronousDispatchResult(factAttempts);
    }

    /// <summary>Delivers one subscription fact depth-first; returns false when a receiver failed.</summary>
    private bool DispatchFactDepthFirst(
        WorkspaceSubscriptionFact fact,
        List<WorkspaceSubscriptionDelivery> factAttempts) {
        foreach (var (trace, nestedFacts) in DeliverSubscription(fact)) {
            AddDeliveryAttempt(trace, factAttempts);
            if (!trace.Succeeded)
                return false;
            foreach (var nestedFact in nestedFacts) {
                if (nestedFact.IsBoundary) {
                    _externalSubscriptionRelayQueue.Enqueue(nestedFact);
                    continue;
                }
                if (!DispatchFactDepthFirst(nestedFact, factAttempts))
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Delivers one outbox/relay fact as its own dispatch group. Nested boundary facts enqueue
    /// for a later outbox transaction; nested inline facts run in the handler's group unless the
    /// global deferred relay defers every fact. Returns false on the first failed receiver.
    /// </summary>
    private bool DispatchOutboxFact(
        WorkspaceSubscriptionFact fact,
        List<WorkspaceSubscriptionDelivery> factAttempts) {
        foreach (var (trace, nestedFacts) in DeliverSubscription(fact)) {
            AddDeliveryAttempt(trace, factAttempts);
            if (!trace.Succeeded)
                return false;
            foreach (var nestedFact in nestedFacts) {
                if (DeliveryMode == WorkspaceDeliveryMode.DeferredExternalRelay || nestedFact.IsBoundary) {
                    _externalSubscriptionRelayQueue.Enqueue(nestedFact);
                    continue;
                }
                if (!DispatchOutboxFact(nestedFact, factAttempts))
                    return false;
            }
        }
        return true;
    }

    private void AddDeliveryAttempt(
        WorkspaceSubscriptionDelivery trace,
        List<WorkspaceSubscriptionDelivery> factAttempts) {
        _subscriptionDeliveries.Add(trace);
        factAttempts.Add(trace);
    }

    /// <summary>
    /// Delivers every pending outbox/relay subscription fact in FIFO order to its receiver rows
    /// in deterministic domain topological order with receiver deduplication and a hop cap;
    /// facts past the cap are dead-lettered with a loud failure. Each outbox fact delivery runs in
    /// its own new dispatch group and transaction: a failed delivery restores only that
    /// delivery's mutations, leaves the producer mutation committed, records the attempt and keeps
    /// the fact pending (with later versions of that producer key held back for this drain call) so
    /// a later drain retries it, matching the Host outbox. Facts a handler produces are enqueued:
    /// nested boundary facts always wait for a later outbox delivery, nested inline facts run in
    /// the handler's group unless global <see cref="WorkspaceDeliveryMode.DeferredExternalRelay"/>
    /// defers every fact. Returns an empty list when nothing is pending.
    /// </summary>
    public IReadOnlyList<WorkspaceSubscriptionDelivery> Drain() {
        if (_factDispatchQueue is not null)
            return [];
        if (_externalSubscriptionRelayQueue.Count == 0)
            return [];
        _factDispatchQueue = new Queue<WorkspaceSubscriptionFact>();
        var previousGroup = _activeSubscriptionGroup;
        var previousFactKeys = _activeFactKeys;
        _activeFactKeys = new HashSet<string>(StringComparer.Ordinal);
        var deliveredKeys = new HashSet<string>(StringComparer.Ordinal);
        _relayDeliveredKeys = deliveredKeys;
        var attempts = new List<WorkspaceSubscriptionDelivery>();
        var blockedProducerKeys = new HashSet<(string SubscriptionId, string ProducerKey)>();
        var deferred = new List<WorkspaceSubscriptionFact>();
        try {
            while (_externalSubscriptionRelayQueue.Count > 0) {
                var fact = _externalSubscriptionRelayQueue.Dequeue();
                if (blockedProducerKeys.Contains((fact.SubscriptionId, fact.ProducerKey))) {
                    deferred.Add(fact);
                    continue;
                }
                if (fact.Hop > SubscriptionOutboxFacts.HopLimit) {
                    _deadLetteredFacts.Add(fact);
                    var failure = new ModuleFailure(
                        FailureKind.Cascade,
                        $"subscription relay hop limit {SubscriptionOutboxFacts.HopLimit} exceeded for subscription '{fact.SubscriptionId}' on producer key '{fact.ProducerKey}'.",
                        $"{fact.ConsumerEntity}.{fact.RelationshipName}", null);
                    var deadTrace = new WorkspaceSubscriptionDelivery(
                        fact.FactId, fact.SubscriptionId, fact.ProducerDomain, fact.ProducerEntity,
                        fact.ProducerKey, fact.Version, fact.ConsumerDomain, fact.ConsumerEntity,
                        null, false, failure, failure.Message);
                    _subscriptionDeliveries.Add(deadTrace);
                    attempts.Add(deadTrace);
                    continue;
                }
                var relayQueueCount = _externalSubscriptionRelayQueue.Count;
                var snapshot = CaptureWorkspace();
                _activeSubscriptionGroup = new SubscriptionDispatchGroup();
                var factAttempts = new List<WorkspaceSubscriptionDelivery>();
                bool succeeded;
                try {
                    succeeded = DispatchOutboxFact(fact, factAttempts);
                }
                finally {
                    _activeSubscriptionGroup = previousGroup;
                }
                if (succeeded) {
                    attempts.AddRange(factAttempts);
                    continue;
                }
                RestoreWorkspace(snapshot);
                TrimRelayQueue(relayQueueCount);
                foreach (var attempt in factAttempts) {
                    _subscriptionDeliveries.Add(attempt);
                    attempts.Add(attempt);
                }
                var attemptKey = (fact.SubscriptionId, fact.ProducerKey, fact.Version);
                var attemptCount = _subscriptionFactAttempts.GetValueOrDefault(attemptKey) + 1;
                _subscriptionFactAttempts[attemptKey] = attemptCount;
                if (attemptCount >= SubscriptionOutboxFacts.MaxAttempts) {
                    _deadLetteredFacts.Add(fact);
                    var lastAttempt = factAttempts.LastOrDefault();
                    var lastFailure = lastAttempt?.Failure;
                    var lastMessage = lastAttempt?.Message ?? lastFailure?.Message ?? "Subscription delivery failed.";
                    var deadMessage = lastMessage + $" (dead-lettered after {attemptCount} attempts)";
                    var deadFailure = new ModuleFailure(
                        FailureKind.Cascade,
                        deadMessage,
                        lastFailure?.ElementPath ?? $"{fact.ConsumerEntity}.{fact.RelationshipName}",
                        lastFailure?.Guard);
                    var deadTrace = new WorkspaceSubscriptionDelivery(
                        fact.FactId, fact.SubscriptionId, fact.ProducerDomain, fact.ProducerEntity,
                        fact.ProducerKey, fact.Version, fact.ConsumerDomain, fact.ConsumerEntity,
                        null, false, deadFailure, deadMessage);
                    _subscriptionDeliveries.Add(deadTrace);
                    attempts.Add(deadTrace);
                    continue;
                }
                blockedProducerKeys.Add((fact.SubscriptionId, fact.ProducerKey));
                deferred.Add(fact);
            }
        }
        finally {
            foreach (var fact in deferred)
                _externalSubscriptionRelayQueue.Enqueue(fact);
            _factDispatchQueue = null;
            _activeSubscriptionGroup = previousGroup;
            _activeFactKeys = previousFactKeys;
            _relayDeliveredKeys = null;
        }
        return attempts;
    }

    /// <summary>Removes relay/outbox facts appended after <paramref name="count"/> while preserving queued order.</summary>
    private void TrimRelayQueue(int count) {
        if (_externalSubscriptionRelayQueue.Count <= count)
            return;
        var kept = new List<WorkspaceSubscriptionFact>(count);
        while (kept.Count < count)
            kept.Add(_externalSubscriptionRelayQueue.Dequeue());
        _externalSubscriptionRelayQueue.Clear();
        foreach (var fact in kept)
            _externalSubscriptionRelayQueue.Enqueue(fact);
    }

    /// <summary>Every instance currently held by one domain, in creation order.</summary>
    public IReadOnlyList<WorkspaceInstanceSnapshot> Instances(string domain) {
        if (!TryDomain(domain, out var state) || !state.HasExecutor)
            return [];
        return [.. state.Executor.Instances.Select(instance => Snapshot(state, instance))];
    }

    /// <summary>Reads one instance's safe snapshot, or null when the domain or instance is absent.</summary>
    public WorkspaceInstanceSnapshot? FindInstance(string domain, string instanceId) {
        if (!TryDomain(domain, out var state) || !state.HasExecutor
            || !state.Executor.TryGet(instanceId, out var instance) || instance is null)
            return null;
        return Snapshot(state, instance);
    }

    /// <summary>
    /// Projects an instance bag into JSON-safe scalars and related instance ids. Navigation bags and
    /// lists become ids, internal bookkeeping fields are dropped, and non-entity composite values are
    /// projected recursively with cycle protection.
    /// </summary>
    private static WorkspaceInstanceSnapshot Snapshot(DomainState state, ModuleInstance instance) {
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        var related = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (key, value) in instance.Bag) {
            if (IsInternalBagKey(key))
                continue;
            var isNavigation = IsNavigationField(state.Domain, instance.EntityName, key);
            if (TryNavigationIds(state.Executor, value, out var ids) || isNavigation) {
                if (ids.Count > 0)
                    related[RelatedKey(state.Domain, instance.EntityName, key)] = ids;
                continue;
            }
            properties[key] = ProjectValue(value, new HashSet<object>(ReferenceEqualityComparer.Instance));
        }
        if (state.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                string.Equals(candidate.Name, instance.EntityName, StringComparison.Ordinal)) is { } entity) {
            foreach (var navigation in entity.Navigations) {
                if (related.ContainsKey(navigation.Name))
                    continue;
                var ids = state.Executor.LinkedTargets(navigation.Name, instance)
                    .Select(target => target.Id)
                    .ToList();
                if (ids.Count > 0)
                    related[navigation.Name] = ids;
            }
        }
        return new WorkspaceInstanceSnapshot(
            state.Id, instance.Id, instance.EntityName, StageOf(state.Domain, instance),
            properties,
            related.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value, StringComparer.Ordinal));
    }

    private static bool IsInternalBagKey(string key) =>
        key.StartsWith("__", StringComparison.Ordinal)
        || (key.StartsWith("_", StringComparison.Ordinal) && key.EndsWith("Subscribers", StringComparison.Ordinal))
        || string.Equals(key, "_notifyDepth", StringComparison.Ordinal);

    private static bool IsNavigationField(Domain domain, string entityName, string field) {
        var entity = domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, entityName, StringComparison.Ordinal));
        if (entity is null)
            return false;
        foreach (var navigation in entity.Navigations) {
            var collection = navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
            var name = collection
                ? "_" + DomainTypeMapping.ToCamelCase(navigation.Name)
                : DomainTypeMapping.ToPascalCase(navigation.Name);
            if (string.Equals(name, field, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string RelatedKey(Domain domain, string entityName, string field) {
        var entity = domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, entityName, StringComparison.Ordinal));
        if (entity is not null) {
            foreach (var navigation in entity.Navigations) {
                var collection = navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
                var name = collection
                    ? "_" + DomainTypeMapping.ToCamelCase(navigation.Name)
                    : DomainTypeMapping.ToPascalCase(navigation.Name);
                if (string.Equals(name, field, StringComparison.Ordinal))
                    return navigation.Name;
            }
        }
        var trimmed = field.StartsWith("_", StringComparison.Ordinal) ? field[1..] : field;
        return DomainTypeMapping.ToCamelCase(trimmed);
    }

    private static bool TryNavigationIds(ModuleInstanceExecutor executor, object? value, out List<string> ids) {
        ids = [];
        if (value is IDictionary<string, object?> single) {
            if (executor.TryFind(single, out var peer) && peer is not null) {
                ids.Add(peer.Id);
                return true;
            }
            return false;
        }
        if (value is System.Collections.IEnumerable items and not string and not byte[]) {
            var sawBag = false;
            var allResolved = true;
            foreach (var item in items) {
                if (item is IDictionary<string, object?> bag && executor.TryFind(bag, out var peer) && peer is not null) {
                    sawBag = true;
                    ids.Add(peer.Id);
                }
                else {
                    allResolved = false;
                }
            }
            if (sawBag && allResolved)
                return true;
        }
        ids.Clear();
        return false;
    }

    private static object? ProjectValue(object? value, HashSet<object> seen) {
        switch (value) {
            case null:
            case string:
            case DateOnly:
            case DateTime:
            case DateTimeOffset:
            case TimeOnly:
            case Guid:
                return value;
            case IDictionary<string, object?> dictionary:
                if (!seen.Add(dictionary))
                    return "(cycle)";
                try {
                    var projected = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (key, item) in dictionary)
                        projected[key] = ProjectValue(item, seen);
                    return projected;
                }
                finally {
                    seen.Remove(dictionary);
                }
            case System.Collections.IEnumerable items and not byte[]:
                if (!seen.Add(items))
                    return "(cycle)";
                try {
                    var projected = new List<object?>();
                    foreach (var item in items)
                        projected.Add(ProjectValue(item, seen));
                    return projected;
                }
                finally {
                    seen.Remove(items);
                }
            default:
                return value;
        }
    }

    /// <summary>Clears all instances, deferred relay state and recorded traces, keeping the domains.</summary>
    public void Reset() {
        if (_factDispatchQueue is not null)
            throw new InvalidOperationException("Cannot reset a workspace simulator during an active dispatch.");
        foreach (var state in _domains) {
            state.Reset();
        }
        _externalSubscriptionRelayQueue.Clear();
        _recordedFacts.Clear();
        _subscriptionDeliveries.Clear();
        _deadLetteredFacts.Clear();
        _subscriptionFactAttempts.Clear();
        _pendingCrossDomainFacts.Clear();
        _activeFactKeys = null;
        _activeSubscriptionGroup = null;
        _relayDeliveredKeys = null;
        _factSequence = 0;
    }

    private WorkspaceSimStep InvokeCore(
        DomainState state,
        string instanceId,
        string actionName,
        IReadOnlyDictionary<string, object?>? args,
        bool triggerSubscriptions,
        bool queueFacts = true) {
        if (!state.HasExecutor || !state.Executor.TryGet(instanceId, out var target) || target is null)
            return StepFailure("invoke", state.Id, instanceId,
                new ModuleFailure(FailureKind.Argument,
                    $"Instance '{instanceId}' not found in domain '{state.Domain.Name}'.",
                    $"{state.Domain.Name}.{actionName}", null),
                $"Instance '{instanceId}' not found.");
        var declaredArgs = args is null
            ? new Dictionary<string, object?>(StringComparer.Ordinal)
            : new Dictionary<string, object?>(args, StringComparer.Ordinal);
        var stageBefore = StageOf(state.Domain, target);

        var crossFactBefore = _pendingCrossDomainFacts.Count;
        ModuleOutcome outcome;
        try {
            outcome = RunLocalAction(state, target, actionName, declaredArgs);
        }
        catch {
            _pendingCrossDomainFacts.RemoveRange(crossFactBefore, _pendingCrossDomainFacts.Count - crossFactBefore);
            throw;
        }
        var crossFacts = _pendingCrossDomainFacts.GetRange(
            crossFactBefore, _pendingCrossDomainFacts.Count - crossFactBefore);
        _pendingCrossDomainFacts.RemoveRange(crossFactBefore, _pendingCrossDomainFacts.Count - crossFactBefore);
        if (!outcome.Succeeded)
            return StepFailure("invoke", state.Id, instanceId, outcome.Failure, outcome.Error ?? "Action failed.");
        state.Revision++;
        var stageAfter = StageOf(state.Domain, target);
        var nextVersion = state.VersionOf(target.Id) + 1;
        List<WorkspaceSubscriptionFact> ownFacts = [];
        if (triggerSubscriptions) {
            var (observedFacts, factFailure) = ObserveStageEntryFacts(
                state, target, stageBefore, stageAfter, nextVersion, hop: 0);
            if (factFailure is not null)
                return StepFailure("invoke", state.Id, instanceId, factFailure, factFailure.Message);
            ownFacts = observedFacts;
            if (ownFacts.Count > 0)
                state.AdvanceVersion(target.Id);
        }
        var factsToRecord = new List<WorkspaceSubscriptionFact>();
        if (triggerSubscriptions)
            factsToRecord.AddRange(crossFacts);
        factsToRecord.AddRange(ownFacts);
        var recordedFacts = triggerSubscriptions
            ? RecordSubscriptionFacts(factsToRecord, queue: queueFacts)
            : [];
        return new WorkspaceSimStep("invoke", true, state.Id, target.Id, null,
            $"Action '{actionName}' succeeded on '{target.EntityName}'.", outcome.Instance) {
            SubscriptionFacts = recordedFacts,
        };
    }

    private static bool ActionDispatchesSubscription(
        DomainState state, ModuleInstance target, string actionName) {
        var entity = state.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, target.EntityName, StringComparison.Ordinal));
        return entity is not null
            && DomainModuleLowering.ActionDispatchesSubscriptionHook(state.Domain, entity, actionName);
    }

    private ModuleOutcome RunLocalAction(
        DomainState state, ModuleInstance target, string actionName, IReadOnlyDictionary<string, object?> args) {
        try {
            var callArgs = WithCrossDomainPorts(state, target.EntityName, actionName, args);
            return state.Executor.Invoke(target, actionName, callArgs, _principal);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) {
            return new ModuleOutcome(false,
                new ModuleFailure(FailureKind.Argument, ex.Message, $"{target.EntityName}.{actionName}", null),
                null, []);
        }
    }

    private DomainState? FindDomain(string id) =>
        _byId.TryGetValue(id, out var state) ? state : null;

    private sealed class CrossDomainPort {
        private readonly WorkspaceSimulator _simulator;
        private readonly DomainState _caller;
        private readonly ImportedContract _contract;
        private readonly ContractEntitySurface _surface;

        public CrossDomainPort(
            WorkspaceSimulator simulator,
            DomainState caller,
            ImportedContract contract,
            ContractEntitySurface surface) {
            _simulator = simulator;
            _caller = caller;
            _contract = contract;
            _surface = surface;
        }

        public object? InvokeNamed(string methodName, object?[] args) {
            var arguments = args ?? [];
            foreach (var action in _surface.Actions) {
                if (string.Equals(CrossDomainPorts.ActionMethodName(action.Name), methodName, StringComparison.Ordinal))
                    return _simulator.InvokeCrossDomainAction(_caller, _contract, _surface, action, arguments);
            }
            foreach (var field in _surface.Fields) {
                if (string.Equals(CrossDomainPorts.FieldMethodName(field.Name), methodName, StringComparison.Ordinal))
                    return _simulator.InvokeCrossDomainField(_caller, _contract, _surface, field, arguments);
            }
            foreach (var policy in _surface.Policies) {
                if (string.Equals(CrossDomainPorts.PolicyMethodName(policy), methodName, StringComparison.Ordinal))
                    return _simulator.InvokeCrossDomainPolicy(_caller, _contract, _surface, policy, arguments);
            }
            return CrossDomainFailure(
                FailureKind.MissingHandler,
                $"Cross-domain interface '{CrossDomainPorts.InterfaceName(_contract, _surface)}' has no method '{methodName}'.",
                null,
                null);
        }
    }

    private IReadOnlyDictionary<string, object?> WithCrossDomainPorts(
        DomainState state, string entityName, string actionName, IReadOnlyDictionary<string, object?> args) {
        var extras = state.Executor.ExtraParameters(entityName, actionName);
        if (extras.Count == 0)
            return args;
        Dictionary<string, object?>? copy = null;
        foreach (var extra in extras) {
            if (PortInterfaceName(extra.TypeReference) is not { } interfaceName)
                continue;
            if (FindCrossDomainInterface(state.Domain, interfaceName) is not { } target)
                continue;
            if (args.ContainsKey(extra.Name))
                continue;
            copy ??= new Dictionary<string, object?>(args, StringComparer.Ordinal);
            copy[extra.Name] = new CrossDomainPort(this, state, target.Contract, target.Surface);
        }
        return copy ?? args;
    }

    private static string? PortInterfaceName(Poly.AbstractSyntax.Node? typeReference) => typeReference switch {
        Poly.AbstractSyntax.Nodes.NamedTypeReference named => named.TypeName,
        Poly.AbstractSyntax.Nodes.OptionalTypeReference optional => PortInterfaceName(optional.InnerType),
        _ => null,
    };

    private static (ImportedContract Contract, ContractEntitySurface Surface)? FindCrossDomainInterface(
        Domain domain, string interfaceName) {
        foreach (var contract in domain.ImportedContracts) {
            foreach (var surface in contract.EntitySurfaces) {
                if (string.Equals(CrossDomainPorts.InterfaceName(contract, surface), interfaceName, StringComparison.Ordinal))
                    return (contract, surface);
            }
        }
        return null;
    }

    private object? InvokeCrossDomainAction(
        DomainState caller,
        ImportedContract contract,
        ContractEntitySurface surface,
        ContractEntityAction action,
        object?[] args) {
        if (ResolveCrossDomainProducer(contract) is not { } producer)
            return CrossDomainFailure(
                FailureKind.MissingTarget,
                $"Producer domain for contract '{contract.Name}' is not in the workspace.",
                $"{surface.Entity}.{action.Name}",
                null);
        if (!action.IsReadOnly && CrossesStoreBoundary(caller, producer, contract))
            return CrossDomainFailure(
                FailureKind.Constraint,
                $"Cannot commit cross-domain action '{surface.Entity}.{action.Name}' atomically across a storage boundary: " +
                $"caller domain '{caller.Id}' uses {VendorLabel(caller.StoreVendor)} but producer domain '{producer.Id}' uses {VendorLabel(producer.StoreVendor)}. " +
                "Deliver the change through an outbox boundary subscription or an independent flow instead.",
                $"{surface.Entity}.{action.Name}",
                null);
        var keyFields = CrossDomainKeyFields(contract, surface);
        var path = $"{surface.Entity}.{action.Name}";
        if (ResolveCrossDomainInstance(producer, surface, keyFields, args) is not { } instance)
            return CrossDomainFailure(FailureKind.MissingTarget, $"{surface.Entity} not found.",
                CrossDomainMissingTargetPath(contract, surface), null);
        var actionArgs = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < action.Parameters.Count; i++) {
            var index = keyFields.Count + i;
            actionArgs[action.Parameters[i].Name] = index < args.Length ? args[index] : null;
        }
        var stageBefore = StageOf(producer.Domain, instance);
        var outcome = RunLocalAction(producer, instance, action.Name, actionArgs);
        if (!outcome.Succeeded) {
            var failure = outcome.Failure ?? new ModuleFailure(
                FailureKind.Constraint,
                outcome.Error ?? "Cross-domain action failed.",
                path,
                null);
            return CrossDomainFailure(failure.Kind, failure.Message, failure.ElementPath ?? path, failure.Guard, failure.Code);
        }
        producer.Revision++;
        var stageAfter = StageOf(producer.Domain, instance);
        var nextVersion = producer.VersionOf(instance.Id) + 1;
        var (facts, factFailure) = ObserveStageEntryFacts(
            producer, instance, stageBefore, stageAfter, nextVersion, hop: 0);
        if (factFailure is not null)
            return CrossDomainFailure(factFailure.Kind, factFailure.Message,
                factFailure.ElementPath ?? path, factFailure.Guard, factFailure.Code);
        if (facts.Count > 0)
            producer.AdvanceVersion(instance.Id);
        foreach (var fact in facts)
            _pendingCrossDomainFacts.Add(fact);
        return action.ResultType is null
            ? CrossDomainSuccess()
            : CrossDomainSuccess(outcome.Instance?.Bag);
    }

    private object? InvokeCrossDomainField(
        DomainState caller,
        ImportedContract contract,
        ContractEntitySurface surface,
        ContractEntityField field,
        object?[] args) {
        if (ResolveCrossDomainProducer(contract) is not { } producer)
            return CrossDomainFailure(
                FailureKind.MissingTarget,
                $"Producer domain for contract '{contract.Name}' is not in the workspace.",
                $"{surface.Entity}.{field.Name}",
                null);
        var keyFields = CrossDomainKeyFields(contract, surface);
        if (ResolveCrossDomainInstance(producer, surface, keyFields, args) is not { } instance)
            return CrossDomainFailure(FailureKind.MissingTarget, $"{surface.Entity} not found.",
                CrossDomainMissingTargetPath(contract, surface), null);
        object? value;
        if (!instance.Bag.TryGetValue(field.Name, out value)
            && !TryGetIgnoreCase(instance.Bag, field.Name, out value))
            value = null;
        return CrossDomainSuccess(value);
    }

    private object? InvokeCrossDomainPolicy(
        DomainState caller,
        ImportedContract contract,
        ContractEntitySurface surface,
        string policy,
        object?[] args) {
        if (ResolveCrossDomainProducer(contract) is not { } producer)
            return CrossDomainFailure(
                FailureKind.MissingTarget,
                $"Producer domain for contract '{contract.Name}' is not in the workspace.",
                $"{surface.Entity}.{policy}",
                null);
        var keyFields = CrossDomainKeyFields(contract, surface);
        if (ResolveCrossDomainInstance(producer, surface, keyFields, args) is not { } instance)
            return CrossDomainFailure(FailureKind.MissingTarget, $"{surface.Entity} not found.",
                CrossDomainMissingTargetPath(contract, surface), null);
        return producer.Executor.TryEvaluatePolicy(instance, policy, _principal) switch {
            PolicyEvaluated evaluated => CrossDomainSuccess(evaluated.Value),
            PolicyRefused refused => CrossDomainFailure(refused.Kind, refused.Message,
                refused.ElementPath ?? CrossDomainMissingTargetPath(contract, surface), refused.Guard, refused.Code),
        };
    }

    private static bool CrossesStoreBoundary(
        DomainState caller, DomainState producer, ImportedContract contract) =>
        contract.SourceKind == ContractSourceKind.ExternalProvider
        || (caller.StoreVendor is { } callerVendor
            && producer.StoreVendor is { } producerVendor
            && !string.Equals(callerVendor, producerVendor, StringComparison.Ordinal));

    private static string VendorLabel(string? vendor) =>
        string.IsNullOrWhiteSpace(vendor) ? "provider-neutral persistence" : vendor;

    private DomainState? ResolveCrossDomainProducer(ImportedContract contract) {
        var id = (contract.UsesId ?? contract.SourceIdentifier).ToLowerInvariant();
        return FindDomain(id) ?? FindDomain(contract.SourceIdentifier.ToLowerInvariant());
    }

    private static IReadOnlyList<ContractKeyField> CrossDomainKeyFields(
        ImportedContract contract, ContractEntitySurface surface) =>
        contract.EntityKeys.FirstOrDefault(candidate =>
            string.Equals(candidate.Entity, surface.Entity, StringComparison.Ordinal))?.KeyFields ?? [];

    private static string CrossDomainMissingTargetPath(ImportedContract contract, ContractEntitySurface surface) =>
        contract.EntityKeys.FirstOrDefault(candidate =>
            string.Equals(candidate.Entity, surface.Entity, StringComparison.Ordinal)) is { } key
            ? CrossDomainPorts.MissingTargetPath(key)
            : surface.Entity;

    private static ModuleInstance? ResolveCrossDomainInstance(
        DomainState producer,
        ContractEntitySurface surface,
        IReadOnlyList<ContractKeyField> keyFields,
        object?[] args) {
        if (!producer.HasExecutor)
            return null;
        foreach (var instance in producer.Executor.Instances) {
            if (!string.Equals(instance.EntityName, surface.Entity, StringComparison.Ordinal))
                continue;
            var matches = true;
            for (var i = 0; i < keyFields.Count && matches; i++) {
                var expected = i < args.Length ? args[i] : null;
                if (!instance.Bag.TryGetValue(keyFields[i].Name, out var actual)
                    || !CrossDomainKeyEquals(expected, actual))
                    matches = false;
            }
            if (matches)
                return instance;
        }
        return null;
    }

    private static bool CrossDomainKeyEquals(object? expected, object? actual) {
        if (expected is null || actual is null)
            return expected is null && actual is null;
        if (Equals(expected, actual))
            return true;
        return string.Equals(
            Convert.ToString(expected, CultureInfo.InvariantCulture),
            Convert.ToString(actual, CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    private static Dictionary<string, object?> CrossDomainSuccess(object? value = null) {
        var bag = new Dictionary<string, object?>(StringComparer.Ordinal) { ["Error"] = null };
        if (value is not null)
            bag["_value"] = value;
        return bag;
    }

    private static Dictionary<string, object?> CrossDomainFailure(
        FailureKind kind, string message, string? elementPath, string? guard, string? code = null) =>
        new(StringComparer.Ordinal) {
            ["Error"] = new Dictionary<string, object?>(StringComparer.Ordinal) {
                ["Kind"] = kind.ToString(),
                ["Message"] = message,
                ["ElementPath"] = elementPath,
                ["Guard"] = guard,
                ["Code"] = code ?? kind.ToString(),
            },
        };

    private sealed record LocalInvocationCandidate(
        string ActionName,
        IReadOnlyList<(ModuleInstance Target, string Signature, string? StageBefore)> Targets);

    private sealed class SubscriptionDispatchGroup {
        private readonly Dictionary<(string SubscriptionId, string ReceiverKey), int> _counts = new();

        public bool TryEnter(string subscriptionId, string receiverKey, int limit, out string? message) {
            var key = (subscriptionId, receiverKey);
            _counts.TryGetValue(key, out var count);
            count++;
            _counts[key] = count;
            if (count > limit) {
                message = $"subscription cycle limit {limit} exceeded for subscription '{subscriptionId}' on receiver '{receiverKey}'.";
                return false;
            }
            message = null;
            return true;
        }
    }

    private DomainState? FindDomainStateByName(string name) {
        foreach (var state in _domains)
            if (string.Equals(state.Domain.Name, name, StringComparison.Ordinal))
                return state;
        return null;
    }

    private (List<WorkspaceSubscriptionFact> Facts, ModuleFailure? Failure) ObserveCreateFacts(
        DomainState producer, ModuleInstance target, string? stageAfter) =>
        ObserveFiredSubscriptionFacts(
            producer, target,
            entry => entry.FiresOnCreate
                && stageAfter is not null
                && string.Equals(entry.ObservableName, stageAfter, StringComparison.Ordinal),
            version: 0, hop: 0);

    private (List<WorkspaceSubscriptionFact> Facts, ModuleFailure? Failure) ObserveStageEntryFacts(
        DomainState producer,
        ModuleInstance target,
        string? stageBefore,
        string? stageAfter,
        long version,
        int hop) =>
        ObserveFiredSubscriptionFacts(
            producer, target,
            entry => stageAfter is not null
                && string.Equals(entry.ObservableName, stageAfter, StringComparison.Ordinal)
                && !string.Equals(stageBefore, stageAfter, StringComparison.Ordinal),
            version, hop);

    private (List<WorkspaceSubscriptionFact> Facts, ModuleFailure? Failure) ObserveFiredSubscriptionFacts(
        DomainState producer,
        ModuleInstance target,
        Func<SubscriptionPlanEntry, bool> fires,
        long version,
        int hop) {
        var facts = new List<WorkspaceSubscriptionFact>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (!SubscriptionEntriesByProducer.TryGetValue(
                (producer.Domain.Name, target.EntityName), out var candidates))
            return (facts, null);
        foreach (var entry in candidates) {
            if (!fires(entry))
                continue;
            var hasKey = TryResolveSubscriptionProducerKey(producer.Domain, target, out var key);
            if (!hasKey) {
                if (entry.ReceiverRelationshipRequired)
                    return ([], new ModuleFailure(
                        FailureKind.Required,
                        $"Producer key is required for subscription relationship '{entry.ConsumerEntityName}.{entry.RelationshipName}'.",
                        $"{entry.ConsumerEntityName}.{entry.RelationshipName}", null));
                key = "";
            }
            var dedupe = CanonicalKey(entry.SubscriptionId, key, version);
            if (!seen.Add(dedupe))
                continue;
            var carriedValues = new List<object?>(entry.CarriedFields.Count);
            var carriedFields = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var name in entry.CarriedFields) {
                var value = ReadBagValue(target.Bag, name);
                carriedValues.Add(value);
                carriedFields[name] = value;
            }
            var idempotencyKey = CanonicalKey(producer.Id, entry.SubscriptionId, target.EntityName, key, version);
            facts.Add(new WorkspaceSubscriptionFact(
                "",
                entry.SubscriptionId,
                entry.ConsumerDomainName,
                entry.ConsumerEntityName,
                entry.ConsumerStageName,
                entry.RelationshipName,
                entry.ProducerDomainName,
                entry.ProducerEntityName,
                key,
                version,
                entry.ObservableKind.ToString(),
                entry.ObservableName,
                carriedValues,
                carriedFields,
                idempotencyKey,
                0,
                hop) {
                IsBoundary = entry.IsBoundary,
                BoundaryReason = entry.BoundaryReason,
            });
        }
        return (facts, null);
    }

    /// <summary>
    /// Subscriber plan entries indexed once by producer domain and entity in deterministic consumer
    /// order, so each producer stage entry resolves its fired subscriptions without rescanning every
    /// consumer domain's plan. Same-domain stage observables stay on entity lowering's in-process path.
    /// </summary>
    private Dictionary<(string ProducerDomain, string ProducerEntity), List<SubscriptionPlanEntry>>
        SubscriptionEntriesByProducer {
        get {
            if (_subscriptionEntriesByProducer is { } cached)
                return cached;
            var built = new Dictionary<(string, string), List<SubscriptionPlanEntry>>();
            foreach (var consumer in _domains) {
                foreach (var entry in consumer.SubscriptionPlanEntries) {
                    if (string.Equals(entry.ConsumerDomainName, entry.ProducerDomainName, StringComparison.Ordinal))
                        continue;
                    var key = (entry.ProducerDomainName, entry.ProducerEntityName);
                    if (!built.TryGetValue(key, out var list))
                        built[key] = list = [];
                    list.Add(entry);
                }
            }
            return _subscriptionEntriesByProducer = built;
        }
    }

    private IReadOnlyList<WorkspaceSubscriptionFact> RecordSubscriptionFacts(
        IEnumerable<WorkspaceSubscriptionFact> facts, bool queue = true) {
        var recorded = new List<WorkspaceSubscriptionFact>();
        _activeFactKeys ??= new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in facts) {
            var dedupe = CanonicalKey(candidate.SubscriptionId, candidate.ProducerKey, candidate.Version);
            if (!_activeFactKeys.Add(dedupe))
                continue;
            var sequence = ++_factSequence;
            var factRecord = candidate with {
                FactId = $"{candidate.IdempotencyKey}#{sequence}",
                Sequence = sequence,
            };
            if (queue && (factRecord.IsBoundary || DeliveryMode == WorkspaceDeliveryMode.DeferredExternalRelay))
                _externalSubscriptionRelayQueue.Enqueue(factRecord);
            _recordedFacts.Add(factRecord);
            recorded.Add(factRecord);
        }
        return recorded;
    }

    private static bool TryResolveSubscriptionProducerKey(
        Domain domain, ModuleInstance target, out string key) {
        var entity = domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, target.EntityName, StringComparison.Ordinal));
        IReadOnlyList<string>? keyNames =
            entity is { KeyProperties.Count: > 0 } ? entity.KeyProperties
            : entity is not null && DirectRelationshipFacts.TryGetProperty(domain, entity, "Id", null, out _)
                ? ["Id"]
                : null;
        if (keyNames is null || keyNames.Count == 0) {
            key = "";
            return false;
        }
        var parts = new List<string>(keyNames.Count);
        foreach (var name in keyNames) {
            var value = ReadBagValue(target.Bag, name);
            var text = value is null ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            if (text.Length == 0) {
                key = "";
                return false;
            }
            parts.Add(text);
        }
        key = string.Join(",", parts);
        return key.Length > 0;
    }

    private static object? ReadBagValue(IDictionary<string, object?> bag, string name) {
        if (bag.TryGetValue(name, out var value))
            return value;
        foreach (var pair in bag) {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }
        return null;
    }

    private static string? BagText(IDictionary<string, object?> bag, string name) {
        var value = ReadBagValue(bag, name);
        return value is null ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static string ProducerKeyFromBag(Domain domain, string entityName, IDictionary<string, object?> bag) {
        var entity = domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, entityName, StringComparison.Ordinal));
        IReadOnlyList<string>? keyNames =
            entity is { KeyProperties.Count: > 0 } ? entity.KeyProperties
            : entity is not null && DirectRelationshipFacts.TryGetProperty(domain, entity, "Id", null, out _)
                ? ["Id"]
                : null;
        if (keyNames is null || keyNames.Count == 0)
            return "";
        return string.Join(",", keyNames.Select(name => BagText(bag, name) ?? ""));
    }

    private static List<ModuleInstance> ResolveSubscriptionReceivers(
        DomainState consumer, Entity entity, SubscriptionPlanEntry entry, string producerKey) {
        if (!consumer.HasExecutor)
            return [];
        var instances = consumer.Executor.Instances
            .Where(instance => string.Equals(instance.EntityName, entity.Name, StringComparison.Ordinal))
            .ToList();
        if (entry.ReceiverKeyPropertyName is { Length: > 0 } receiverKey) {
            return [.. instances.Where(instance =>
                string.Equals(BagText(instance.Bag, receiverKey), producerKey, StringComparison.Ordinal))];
        }
        var navigation = entity.Navigations.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, entry.RelationshipName, StringComparison.Ordinal));
        if (navigation is null)
            return [];
        return [.. instances.Where(instance =>
            NavigationMatchesProducer(consumer.Domain, entity, instance, navigation, producerKey))];
    }

    private static bool NavigationMatchesProducer(
        Domain domain,
        Entity entity,
        ModuleInstance instance,
        Relationship navigation,
        string producerKey) {
        var collection = navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
        var names = collection
            ? new[] { "_" + DomainTypeMapping.ToCamelCase(navigation.Name), DomainTypeMapping.ToPascalCase(navigation.Name) }
            : new[] { DomainTypeMapping.ToPascalCase(navigation.Name), DomainTypeMapping.ToCamelCase(navigation.Name) };
        object? raw = null;
        foreach (var name in names) {
            raw = ReadBagValue(instance.Bag, name);
            if (raw is not null)
                break;
        }
        return MatchesProducer(raw, domain, navigation.Target.TypeName, producerKey);
    }

    private static bool MatchesProducer(object? raw, Domain domain, string targetEntityName, string producerKey) {
        if (raw is IDictionary<string, object?> bag)
            return string.Equals(ProducerKeyFromBag(domain, targetEntityName, bag), producerKey, StringComparison.Ordinal);
        if (raw is System.Collections.IEnumerable items and not string and not byte[]) {
            foreach (var item in items)
                if (item is IDictionary<string, object?> itemBag
                    && string.Equals(ProducerKeyFromBag(domain, targetEntityName, itemBag), producerKey, StringComparison.Ordinal))
                    return true;
        }
        return false;
    }

    private void AddCrossDomainPortArguments(
        DomainState consumer, string entityName, string methodName, Dictionary<string, object?> args) {
        foreach (var extra in consumer.Executor.ExtraParameters(entityName, methodName)) {
            if (PortInterfaceName(extra.TypeReference) is not { } interfaceName)
                continue;
            if (FindCrossDomainInterface(consumer.Domain, interfaceName) is not { } target)
                continue;
            args[extra.Name] = new CrossDomainPort(this, consumer, target.Contract, target.Surface);
        }
    }

    private static bool SameDomainStage(SubscriptionPlanEntry entry) =>
        string.Equals(entry.ConsumerDomainName, entry.ProducerDomainName, StringComparison.Ordinal);

    private static IEnumerable<(string ActionName, string? TargetEntityName, string? RelationshipName)> InvokedActions(
        Effect effect,
        Domain domain,
        Entity consumer) {
        switch (effect) {
            case InvokeActionEffect invoke:
                yield return (invoke.ActionName, ResolveInvokeTargetEntity(domain, consumer, invoke.TargetRelationship), invoke.TargetRelationship);
                break;
            case ForEachInvokeEffect forEachInvoke:
                yield return (forEachInvoke.ActionName,
                    ResolveInvokeTargetEntity(domain, consumer, forEachInvoke.RelationshipName),
                    forEachInvoke.RelationshipName);
                break;
            case ConditionalEffect conditional:
                foreach (var nested in conditional.ThenEffects)
                    foreach (var item in InvokedActions(nested, domain, consumer))
                        yield return item;
                if (conditional.ElseEffects is not null)
                    foreach (var nested in conditional.ElseEffects)
                        foreach (var item in InvokedActions(nested, domain, consumer))
                            yield return item;
                break;
            case CompositeEffect composite:
                foreach (var nested in composite.Effects)
                    foreach (var item in InvokedActions(nested, domain, consumer))
                        yield return item;
                break;
            case ForEachEffect forEach:
                foreach (var nested in forEach.Body)
                    foreach (var item in InvokedActions(nested, domain, consumer))
                        yield return item;
                break;
        }
    }

    private static string? ResolveInvokeTargetEntity(Domain domain, Entity consumer, string? relationshipName) {
        if (string.IsNullOrEmpty(relationshipName))
            return consumer.Name;
        var navigation = consumer.Navigations.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal));
        if (navigation is null)
            return null;
        return domain.Types.OfType<Entity>().Any(candidate =>
            string.Equals(candidate.Name, navigation.Target.TypeName, StringComparison.Ordinal))
            ? navigation.Target.TypeName
            : null;
    }

    private static List<ModuleInstance> RelatedTargetInstances(
        DomainState state, ModuleInstance receiver, string relationshipName) {
        var entity = state.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, receiver.EntityName, StringComparison.Ordinal));
        var navigation = entity?.Navigations.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal));
        if (navigation is null || !state.HasExecutor)
            return [];
        var collection = navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
        var names = collection
            ? new[] { "_" + DomainTypeMapping.ToCamelCase(navigation.Name), DomainTypeMapping.ToPascalCase(navigation.Name) }
            : new[] { DomainTypeMapping.ToPascalCase(navigation.Name), DomainTypeMapping.ToCamelCase(navigation.Name) };
        object? raw = null;
        foreach (var name in names) {
            raw = ReadBagValue(receiver.Bag, name);
            if (raw is not null)
                break;
        }
        var targets = new List<ModuleInstance>();
        void Add(object? value) {
            if (value is IDictionary<string, object?> bag && state.Executor.TryFind(bag, out var instance) && instance is not null)
                targets.Add(instance);
        }
        if (raw is IDictionary<string, object?> single) {
            Add(single);
        }
        else if (raw is System.Collections.IEnumerable items and not string and not byte[]) {
            foreach (var item in items)
                Add(item);
        }
        return targets;
    }

    private static string BagSignature(ModuleInstance instance) =>
        string.Join("|", instance.Bag
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={Convert.ToString(pair.Value, CultureInfo.InvariantCulture)}"));

    private static List<LocalInvocationCandidate> CollectLocalInvocationCandidates(
        DomainState consumer, ModuleInstance receiver, Entity consumerEntity, SubscriptionPlanEntry entry) {
        var candidates = new List<LocalInvocationCandidate>();
        foreach (var action in InvokedActions(new CompositeEffect(entry.Effects), consumer.Domain, consumerEntity)) {
            if (action.TargetEntityName is null)
                continue;
            var targets = new List<ModuleInstance>();
            if (string.Equals(action.TargetEntityName, receiver.EntityName, StringComparison.Ordinal)) {
                targets.Add(receiver);
            }
            else if (action.RelationshipName is { Length: > 0 }) {
                targets.AddRange(RelatedTargetInstances(consumer, receiver, action.RelationshipName));
            }
            if (targets.Count == 0)
                continue;
            candidates.Add(new LocalInvocationCandidate(
                action.ActionName,
                [.. targets
                    .GroupBy(target => target.Id, StringComparer.Ordinal)
                    .Select(group => group.First())
                    .Select(target => (target, BagSignature(target), StageOf(consumer.Domain, target)))]));
        }
        return candidates;
    }

    private IEnumerable<(WorkspaceSubscriptionDelivery Trace, IReadOnlyList<WorkspaceSubscriptionFact> NestedFacts)> DeliverSubscription(
        WorkspaceSubscriptionFact fact) {
        var consumer = FindDomainStateByName(fact.ConsumerDomain);
        if (consumer is null) {
            var failure = new ModuleFailure(
                FailureKind.MissingTarget,
                $"Consumer domain '{fact.ConsumerDomain}' is not in the workspace.",
                $"{fact.ConsumerEntity}.{fact.RelationshipName}", null);
            yield return (FailureSubscriptionDelivery(fact, fact.ConsumerEntity, null, failure), []);
            yield break;
        }
        var entry = consumer.FindPlanEntry(fact.SubscriptionId);
        if (entry is null) {
            var failure = new ModuleFailure(
                FailureKind.MissingHandler,
                $"Subscription '{fact.SubscriptionId}' has no lowered consumer handler in domain '{fact.ConsumerDomain}'.",
                $"{fact.ConsumerEntity}.{fact.RelationshipName}", null);
            yield return (FailureSubscriptionDelivery(fact, fact.ConsumerEntity, null, failure), []);
            yield break;
        }
        var consumerEntity = consumer.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, entry.ConsumerEntityName, StringComparison.Ordinal));
        if (!consumer.HasExecutor) {
            yield return (SuccessSubscriptionDelivery(fact, entry.ConsumerEntityName, null,
                $"No '{entry.ConsumerEntityName}' instances exist in domain '{consumer.Id}' for subscription '{entry.SubscriptionId}'; delivery is a no-op."), []);
            yield break;
        }
        if (consumerEntity is null) {
            var failure = new ModuleFailure(
                FailureKind.MissingHandler,
                $"Consumer entity '{entry.ConsumerEntityName}' is not in domain '{fact.ConsumerDomain}'.",
                $"{fact.ConsumerEntity}.{fact.RelationshipName}", null);
            yield return (FailureSubscriptionDelivery(fact, fact.ConsumerEntity, null, failure), []);
            yield break;
        }
        if (string.IsNullOrEmpty(fact.ProducerKey)) {
            if (entry.ReceiverRelationshipRequired) {
                var failure = new ModuleFailure(
                    FailureKind.Required,
                    $"Producer key is required for subscription relationship '{entry.ConsumerEntityName}.{entry.RelationshipName}'.",
                    $"{entry.ConsumerEntityName}.{entry.RelationshipName}", null);
                yield return (FailureSubscriptionDelivery(fact, entry.ConsumerEntityName, null, failure), []);
                yield break;
            }
            yield return (SuccessSubscriptionDelivery(fact, entry.ConsumerEntityName, null,
                $"Empty producer key for optional subscription relationship '{entry.ConsumerEntityName}.{entry.RelationshipName}'; delivery is a no-op."), []);
            yield break;
        }
        var receivers = OrderSubscriberTargets(consumer, consumerEntity,
            ResolveSubscriptionReceivers(consumer, consumerEntity, entry, fact.ProducerKey));
        if (receivers.Count == 0) {
            yield return (SuccessSubscriptionDelivery(fact, entry.ConsumerEntityName, null,
                $"No related '{entry.ConsumerEntityName}' rows matching {entry.RelationshipName} == {fact.ProducerKey} in domain '{consumer.Id}' for subscription '{entry.SubscriptionId}'; delivery is a no-op."), []);
            yield break;
        }
        var applyMethodName = SubscriptionHookFacts.ApplyMethodName(entry.SubscriptionId);
        foreach (var receiver in receivers) {
            if (_relayDeliveredKeys is not null) {
                var deliveredKey = CanonicalKey(fact.SubscriptionId, fact.ProducerKey, fact.Version, receiver.Id);
                if (!_relayDeliveredKeys.Add(deliveredKey))
                    continue;
            }
            var group = _activeSubscriptionGroup;
            if (group is not null
                && !group.TryEnter(fact.SubscriptionId, receiver.Id, SubscriptionCycleLimit, out var cycleMessage)) {
                var failure = new ModuleFailure(FailureKind.Cascade, cycleMessage!,
                    $"{entry.ConsumerEntityName}.{entry.RelationshipName}", null);
                yield return (FailureSubscriptionDelivery(fact, receiver.EntityName, receiver.Id, failure), []);
                yield break;
            }
            var stageBefore = StageOf(consumer.Domain, receiver);
            var invocationCandidates = CollectLocalInvocationCandidates(consumer, receiver, consumerEntity, entry);
            var applyArgs = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var index = 0; index < entry.CarriedFields.Count; index++)
                applyArgs[SubscriptionHookFacts.CarriedParameterName(index)] =
                    index < fact.CarriedValues.Count ? fact.CarriedValues[index] : null;
            AddCrossDomainPortArguments(consumer, receiver.EntityName, applyMethodName, applyArgs);
            var crossFactBefore = _pendingCrossDomainFacts.Count;
            ModuleOutcome outcome;
            try {
                outcome = consumer.Executor.InvokeModuleMethod(receiver, applyMethodName, applyArgs, _principal);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) {
                outcome = new ModuleOutcome(false,
                    new ModuleFailure(FailureKind.Argument, ex.Message, $"{receiver.EntityName}.{applyMethodName}", null),
                    null, []);
            }
            var crossFacts = _pendingCrossDomainFacts.GetRange(
                crossFactBefore, _pendingCrossDomainFacts.Count - crossFactBefore);
            _pendingCrossDomainFacts.RemoveRange(crossFactBefore, _pendingCrossDomainFacts.Count - crossFactBefore);
            if (!outcome.Succeeded) {
                var failure = outcome.Failure ?? new ModuleFailure(
                    FailureKind.Constraint,
                    outcome.Error ?? "Subscription handler failed.",
                    $"{receiver.EntityName}.{applyMethodName}", null);
                yield return (FailureSubscriptionDelivery(fact, receiver.EntityName, receiver.Id, failure), []);
                yield break;
            }
            consumer.Revision++;
            var nestedRawFacts = new List<WorkspaceSubscriptionFact>();
            foreach (var crossFact in crossFacts)
                nestedRawFacts.Add(NestedFact(fact, crossFact));

            var stageAfter = StageOf(consumer.Domain, receiver);
            ModuleFailure? nestedFailure = null;
            if (stageAfter is not null && !string.Equals(stageBefore, stageAfter, StringComparison.Ordinal)) {
                var nextVersion = consumer.VersionOf(receiver.Id) + 1;
                var (selfFacts, selfFailure) = ObserveStageEntryFacts(
                    consumer, receiver, stageBefore, stageAfter, nextVersion, fact.Hop);
                if (selfFailure is not null) {
                    nestedFailure = selfFailure;
                }
                else {
                    if (selfFacts.Count > 0)
                        consumer.AdvanceVersion(receiver.Id);
                    nestedRawFacts.AddRange(selfFacts.Select(nested => NestedFact(fact, nested)));
                }
            }
            if (nestedFailure is null) {
                foreach (var candidate in invocationCandidates) {
                    foreach (var item in candidate.Targets) {
                        var target = item.Target;
                        if (ReferenceEquals(target, receiver))
                            continue;
                        var targetStageAfter = StageOf(consumer.Domain, target);
                        if (targetStageAfter is null
                            || string.Equals(item.StageBefore, targetStageAfter, StringComparison.Ordinal))
                            continue;
                        var nextVersion = consumer.VersionOf(target.Id) + 1;
                        var (stageFacts, stageFailure) = ObserveStageEntryFacts(
                            consumer, target, item.StageBefore, targetStageAfter, nextVersion, fact.Hop);
                        if (stageFailure is not null) {
                            nestedFailure = stageFailure;
                            break;
                        }
                        if (stageFacts.Count > 0) {
                            consumer.AdvanceVersion(target.Id);
                            nestedRawFacts.AddRange(stageFacts.Select(nested => NestedFact(fact, nested)));
                        }
                    }
                    if (nestedFailure is not null)
                        break;
                }
            }
            if (nestedFailure is null) {
                foreach (var created in outcome.CreatedChildren) {
                    var createdStage = StageOf(consumer.Domain, created);
                    var (createFacts, createFailure) = ObserveCreateFacts(consumer, created, createdStage);
                    if (createFailure is not null) {
                        nestedFailure = createFailure;
                        break;
                    }
                    nestedRawFacts.AddRange(createFacts.Select(factRecord => NestedFact(fact, factRecord)));
                }
            }
            if (nestedFailure is not null) {
                yield return (FailureSubscriptionDelivery(fact, receiver.EntityName, receiver.Id, nestedFailure), []);
                yield break;
            }
            var recordedNested = nestedRawFacts.Count == 0
                ? []
                : RecordSubscriptionFacts(nestedRawFacts, queue: false);
            yield return (SuccessSubscriptionDelivery(fact, receiver.EntityName, receiver.Id,
                $"Subscription '{entry.SubscriptionId}' applied to '{receiver.EntityName}' '{receiver.Id}'."),
                recordedNested);
        }
    }

    /// <summary>
    /// A nested subscription fact advances the delivery hop only when it crosses a boundary
    /// outbox write (or every fact in explicit deferred external-relay simulation, where each
    /// delivery is a relay hop); an inline nested fact stays at its parent's hop, matching the
    /// Host outbox.
    /// </summary>
    private WorkspaceSubscriptionFact NestedFact(
        WorkspaceSubscriptionFact parent,
        WorkspaceSubscriptionFact nested) =>
        nested with {
            Hop = nested.IsBoundary || DeliveryMode == WorkspaceDeliveryMode.DeferredExternalRelay
                ? parent.Hop + 1
                : parent.Hop,
        };

    private static WorkspaceSubscriptionDelivery SuccessSubscriptionDelivery(
        WorkspaceSubscriptionFact fact, string consumerEntity, string? instanceId, string message) =>
        new(fact.FactId, fact.SubscriptionId, fact.ProducerDomain, fact.ProducerEntity, fact.ProducerKey,
            fact.Version, fact.ConsumerDomain, consumerEntity, instanceId, true, null, message);

    private static WorkspaceSubscriptionDelivery FailureSubscriptionDelivery(
        WorkspaceSubscriptionFact fact, string consumerEntity, string? instanceId, ModuleFailure failure) =>
        new(fact.FactId, fact.SubscriptionId, fact.ProducerDomain, fact.ProducerEntity, fact.ProducerKey,
            fact.Version, fact.ConsumerDomain, consumerEntity, instanceId, false, failure, failure.Message);

    /// <summary>Length-prefixed canonical key, matching the generated runtime's <c>KeyCodec.Canonical</c>.</summary>
    private static string CanonicalKey(params object?[] parts) {
        var builder = new StringBuilder();
        foreach (var part in parts) {
            if (part is null) {
                builder.Append('~');
                continue;
            }
            var text = part as string ?? Convert.ToString(part, CultureInfo.InvariantCulture) ?? "";
            builder.Append(text.Length.ToString(CultureInfo.InvariantCulture));
            builder.Append(':');
            builder.Append(text);
        }
        return builder.ToString();
    }

    private static bool TryGetIgnoreCase(
        IEnumerable<KeyValuePair<string, object?>> values, string name, out object? value) {
        foreach (var pair in values) {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) {
                value = pair.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static bool TryGetIgnoreCase(
        IReadOnlyDictionary<string, object?> values, string name, out object? value) {
        foreach (var pair in values) {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) {
                value = pair.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static List<ModuleInstance> OrderSubscriberTargets(
        DomainState consumer, Entity owner, List<ModuleInstance> targets) {
        if (targets.Count < 2)
            return targets;
        var keyProperty = SubscriberRouteKeyProperty(consumer.Domain, consumer.Analysis, owner);
        if (keyProperty is not null) {
            return targets
                .OrderBy(instance => instance.Bag.TryGetValue(keyProperty.Name, out var value) ? value : null,
                    RouteKeyValueComparer.Instance)
                .ToList();
        }
        return targets
            .OrderBy(instance => consumer.CreatedInstances.TryGetValue(instance.Id, out var ordinal)
                ? ordinal
                : long.MaxValue)
            .ToList();
    }

    /// <summary>Mirrors <c>MinimalApiGenerator.RouteKeyFor</c> for a workspace domain's subscriber entity:</summary>
    /// the declared single <c>key(...)</c> property when declared, else <c>Id</c> when the store has no
    /// natural key, else the store's legacy unique key property, else null for a shadow key.
    private static Property? SubscriberRouteKeyProperty(Domain domain, AnalysisResult analysis, Entity entity) {
        var store = analysis.GetMetadata<StorageMappingMetadata>(domain)?.Storage.Entities
            .FirstOrDefault(candidate => string.Equals(candidate.Name, entity.Name, StringComparison.Ordinal));
        if (DomainAccess.WorkspaceDomainApi(domain)) {
            if (entity.KeyProperties.Count == 1
                && DirectRelationshipFacts.TryGetProperty(domain, entity, entity.KeyProperties[0], analysis, out var declared))
                return declared;
            if (store?.KeyProperty is null
                && DirectRelationshipFacts.TryGetProperty(domain, entity, "Id", analysis, out var id))
                return id;
        }
        return store?.KeyProperty;
    }

    /// <summary>Compares natural route-key values the way the generated Host's SQLite query orders
    /// them: CLR comparison for equal comparable types, ordinal string comparison otherwise (SQLite's
    /// default binary collation for text). Null sorts first, matching SQLite ascending order.</summary>
    private sealed class RouteKeyValueComparer : IComparer<object?> {
        public static readonly RouteKeyValueComparer Instance = new();

        public int Compare(object? x, object? y) {
            if (ReferenceEquals(x, y))
                return 0;
            if (x is null)
                return -1;
            if (y is null)
                return 1;
            if (x is string leftText && y is string rightText)
                return string.CompareOrdinal(leftText, rightText);
            if (x.GetType() == y.GetType() && x is IComparable comparable)
                return comparable.CompareTo(y);
            var left = Convert.ToString(x, CultureInfo.InvariantCulture) ?? "";
            var right = Convert.ToString(y, CultureInfo.InvariantCulture) ?? "";
            return string.CompareOrdinal(left, right);
        }
    }

    private static string? StageOf(Domain domain, ModuleInstance target) {
        if (target.Bag.TryGetValue("CurrentStage", out var stage) && stage is not null)
            return Convert.ToString(stage, CultureInfo.InvariantCulture);
        return domain.Types.OfType<Entity>()
            .FirstOrDefault(entity => string.Equals(entity.Name, target.EntityName, StringComparison.Ordinal))
            ?.InitialStage?.Name;
    }

    private WorkspaceSimStep StepFailure(
        string op, string domain, string? instanceId, ModuleFailure? failure, string message) =>
        new(op, false, domain, instanceId, failure, message);

    private bool TryDomain(string domain, out DomainState state) {
        state = null!;
        if (string.IsNullOrWhiteSpace(domain))
            return false;
        return _byId.TryGetValue(domain.ToLowerInvariant(), out state!);
    }

    private static IReadOnlyList<DomainState> TopologicalOrder(IReadOnlyList<DomainState> states) {
        var byId = states.ToDictionary(state => state.Id, state => state, StringComparer.Ordinal);
        var ordered = new List<DomainState>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var state in states.OrderBy(candidate => candidate.Id, StringComparer.Ordinal))
            Visit(state);
        return ordered;

        void Visit(DomainState state) {
            if (!visited.Add(state.Id))
                return;
            var dependencies = state.Domain.ImportedContracts
                .Select(contract => contract.UsesId)
                .Where(id => id is not null && byId.ContainsKey(id))
                .Select(id => id!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal);
            foreach (var dependency in dependencies)
                Visit(byId[dependency]);
            ordered.Add(state);
        }
    }

    private sealed class DomainState(Domain domain, AnalysisResult analysis, string id, DomainSession? session) {
        private ModuleInstanceExecutor? _executor;
        public Domain Domain { get; } = domain;
        public AnalysisResult Analysis { get; } = analysis;
        public string Id { get; } = id;
        public string? StoreVendor { get; } = ResolveStoreVendor(session, domain);

        private static string? ResolveStoreVendor(DomainSession? session, Domain domain) {
            if (session is null)
                return null;
            var catalog = session.Options.Catalog;
            foreach (var extension in session.Extensions.Concat(domain.Extensions).Distinct(StringComparer.Ordinal)) {
                var library = catalog.TryResolve(extension) switch {
                    LibraryLookup lookup => lookup.Library,
                    LibraryResolveFailure => null,
                };
                if (library is IStoreVendorLibrary vendor)
                    return vendor.StoreVendorId;
            }
            return null;
        }
        public ModuleInstanceExecutor Executor => _executor ??= new ModuleInstanceExecutor(Domain);
        public bool HasExecutor => _executor is not null;
        public ModuleInstanceExecutor? ExecutorIfCreated => _executor;
        public long Revision { get; set; }
        public Dictionary<string, long> CreatedInstances { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> InstanceVersions { get; } = new(StringComparer.Ordinal);
        public long CreatedCount { get; set; }
        private IReadOnlyList<SubscriptionPlanEntry>? _planEntries;
        private Dictionary<string, SubscriptionPlanEntry>? _planEntriesById;
        public IReadOnlyList<SubscriptionPlanEntry> SubscriptionPlanEntries => _planEntries ??= BuildPlanEntries();

        public SubscriptionPlanEntry? FindPlanEntry(string subscriptionId) {
            if (_planEntriesById is null) {
                var byId = new Dictionary<string, SubscriptionPlanEntry>(StringComparer.Ordinal);
                foreach (var entry in SubscriptionPlanEntries)
                    byId.TryAdd(entry.SubscriptionId, entry);
                _planEntriesById = byId;
            }
            return _planEntriesById.TryGetValue(subscriptionId, out var found) ? found : null;
        }

        private IReadOnlyList<SubscriptionPlanEntry> BuildPlanEntries() {
            var metadata = Analysis.GetMetadata<DomainSubscriptionPlanMetadata>(Domain);
            if (metadata is null || metadata.Entries.Count == 0)
                return [];
            return [.. metadata.Entries.Where(entry =>
                DomainModuleLowering.SubscriptionPlanEntryLowerable(Domain, entry))];
        }

        public void Reset() {
            Revision = 0;
            CreatedInstances.Clear();
            InstanceVersions.Clear();
            CreatedCount = 0;
            _executor?.Reset();
        }

        public long VersionOf(string instanceId) =>
            InstanceVersions.TryGetValue(instanceId, out var version) ? version : 0;

        public void AdvanceVersion(string instanceId) =>
            InstanceVersions[instanceId] = VersionOf(instanceId) + 1;

        public DomainSnapshot Capture() => new(
            _executor?.CaptureSnapshot(),
            Revision,
            new Dictionary<string, long>(CreatedInstances, StringComparer.Ordinal),
            new Dictionary<string, long>(InstanceVersions, StringComparer.Ordinal),
            CreatedCount);

        public void Restore(DomainSnapshot snapshot) {
            if (snapshot.Executor is null) {
                _executor = null;
            }
            else {
                _executor?.RestoreSnapshot(snapshot.Executor);
            }
            Revision = snapshot.Revision;
            CreatedInstances.Clear();
            foreach (var (id, ordinal) in snapshot.CreatedInstances)
                CreatedInstances[id] = ordinal;
            InstanceVersions.Clear();
            foreach (var (id, version) in snapshot.InstanceVersions)
                InstanceVersions[id] = version;
            CreatedCount = snapshot.CreatedCount;
        }
    }
}