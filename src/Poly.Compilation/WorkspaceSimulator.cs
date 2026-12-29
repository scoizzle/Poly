using System.Globalization;
using System.Text;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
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

/// <summary>How a workspace simulator delivers observed contract events.</summary>
public enum WorkspaceDeliveryMode {
    /// <summary>Default: owned domains dispatch synchronously in the caller's execution context.</summary>
    Synchronous,
    /// <summary>Explicit external/cross-service relay simulation: hold events until an explicit drain.</summary>
    DeferredExternalRelay,
}

/// <summary>One producer event observable recorded at the producer mutation boundary.</summary>
public sealed record WorkspaceEvent(
    string EventId,
    string ProducerDomain,
    string EventName,
    string PayloadType,
    IReadOnlyDictionary<string, object?> Payload,
    string IdempotencyKey,
    string EntityName,
    string ObservableName,
    long Sequence) {
    /// <summary>The producer aggregate key (<c>Id</c> when declared).</summary>
    public string AggregateId { get; init; } = "";
}

/// <summary>One bound consumer handler delivery attempted for an outbox event.</summary>
public sealed record WorkspaceDeliveryTrace(
    string EventId,
    string ProducerDomain,
    string EventName,
    string ConsumerDomain,
    string Binding,
    string HandlerAction,
    string? InstanceId,
    bool Succeeded,
    ModuleFailure? Failure,
    string? Message);

/// <summary>One subscriber-only subscription fact observed at a producer action/stage/creation boundary.</summary>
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

/// <summary>The outcome of one simulator step, plus events recorded and deliveries attempted.</summary>
public sealed record WorkspaceSimStep(
    string Op,
    bool Succeeded,
    string Domain,
    string? InstanceId,
    ModuleFailure? Failure,
    string? Message,
    IReadOnlyList<WorkspaceEvent> Events,
    IReadOnlyList<WorkspaceDeliveryTrace> Deliveries,
    object? Value = null) {
    /// <summary>True when the synchronous fail-fast handler fan-out stopped on a failed delivery (surface this on the step).</summary>
    public bool HasDeliveryFailure => Deliveries.Any(delivery => !delivery.Succeeded);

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
/// successful producer action or stage entry observed by a contract-surface event is delivered
/// immediately to bound local handler actions in deterministic consumer/binding order (each
/// handler its own domain run; dispatch stops at the first failed handler and rolls the whole step
/// back atomically (producer and handler mutations alike). <see cref="WorkspaceDeliveryMode.DeferredExternalRelay"/> is the
/// explicit external/cross-service relay simulation: events wait in the deferred relay queue
/// until <see cref="Drain"/>. A direct cross-domain action invoke, field read, or policy read
/// lowered to a threaded access port dispatches to the producer domain's executor on the same
/// simulator; a producer failure is returned with its original kind, path and guard, and a failed
/// step rolls back every domain.</summary>
public sealed class WorkspaceSimulator {
    private readonly IReadOnlyList<DomainState> _domains;
    private readonly Dictionary<string, DomainState> _byId;
    private readonly Queue<WorkspaceEvent> _externalRelayQueue = new();
    private readonly Queue<WorkspaceSubscriptionFact> _externalSubscriptionRelayQueue = new();
    private Queue<WorkspaceEvent>? _dispatchQueue;
    private Queue<WorkspaceSubscriptionFact>? _factDispatchQueue;
    private long _sequence;
    private long _eventSequence;
    private long _factSequence;
    private readonly List<WorkspaceSubscriptionFact> _recordedFacts = [];
    private readonly List<WorkspaceSubscriptionDelivery> _subscriptionDeliveries = [];
    private readonly List<WorkspaceSubscriptionFact> _pendingCrossDomainFacts = [];
    private readonly List<WorkspaceSubscriptionFact> _deadLetteredFacts = [];
    private HashSet<string>? _activeFactKeys;
    private SubscriptionDispatchGroup? _activeSubscriptionGroup;
    private HashSet<string>? _relayDeliveredKeys;
    private const int SubscriptionCycleLimit = 1000;
    private const int DeferredHopLimit = 64;

    private WorkspaceDeliveryMode _deliveryMode = WorkspaceDeliveryMode.Synchronous;

    /// <summary>
    /// Owned-domain delivery mode. <see cref="WorkspaceDeliveryMode.Synchronous"/> (default)
    /// delivers events in the caller's execution context immediately after the producer run;
    /// <see cref="WorkspaceDeliveryMode.DeferredExternalRelay"/> simulates an external/cross-service
    /// relay that holds events until <see cref="Drain"/>. Changing modes mid-flight is refused so
    /// a pending external relay queue can never be mistaken for synchronous owned-domain state.
    /// </summary>
    public WorkspaceDeliveryMode DeliveryMode {
        get => _deliveryMode;
        set {
            if (!Enum.IsDefined(value))
                throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown workspace delivery mode.");
            if (_dispatchQueue is not null)
                throw new InvalidOperationException("Cannot change workspace delivery mode during an active dispatch.");
            if (value == _deliveryMode)
                return;
            if (_externalRelayQueue.Count > 0)
                throw new InvalidOperationException(
                    "Cannot change workspace delivery mode while external relay events are pending; drain or reset first.");
            _deliveryMode = value;
        }
    }

    /// <summary>Events waiting in the explicit deferred external-relay queue (zero in synchronous mode).</summary>
    public int PendingEventCount => _externalRelayQueue.Count;

    /// <summary>Subscription facts waiting in the explicit deferred external-relay queue.</summary>
    public int PendingSubscriptionFactCount => _externalSubscriptionRelayQueue.Count;

    /// <summary>Every event observed so far, in observation order.</summary>
    public IReadOnlyList<WorkspaceEvent> RecordedEvents { get; }

    private readonly List<WorkspaceEvent> _recorded = [];
    private readonly List<WorkspaceDeliveryTrace> _deliveries = [];
    private readonly List<WorkspaceEvent> _pendingCrossDomainEvents = [];

    /// <summary>Every delivery attempted so far, in delivery order.</summary>
    public IReadOnlyList<WorkspaceDeliveryTrace> Deliveries => _deliveries;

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
            states.Add(new DomainState(document.Domain, document.Analysis, id));
        }
        _domains = TopologicalOrder(states);
        _byId = _domains.ToDictionary(state => state.Id, state => state, StringComparer.Ordinal);
        RecordedEvents = _recorded;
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

    /// <summary>Creates an instance in one domain. Returns the created stable host instance id.</summary>
    public WorkspaceSimStep Create(string domain, string entityName, IReadOnlyDictionary<string, object?>? properties = null) {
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
                outcome = state.Executor.Create(entityName, properties ?? new Dictionary<string, object?>());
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
            var recordedFacts = RecordSubscriptionFacts(observedFacts, queue: DeliveryMode == WorkspaceDeliveryMode.DeferredExternalRelay);
            var events = RecordEvents(ObserveEvents(state, instance, "Create", new Dictionary<string, object?>(), stageBefore: null));
            var deliveries = DeliveryMode == WorkspaceDeliveryMode.Synchronous
                ? DispatchSynchronously(events, recordedFacts)
                : new SynchronousDispatchResult([], []);
            var step = new WorkspaceSimStep("create", true, state.Id, instance.Id, null,
                $"Instance '{instance.Id}' of '{entityName}' created.", events, deliveries.Events, null) {
                SubscriptionFacts = recordedFacts,
                SubscriptionDeliveries = deliveries.Facts,
            };
            var failedEvent = deliveries.Events.FirstOrDefault(delivery => !delivery.Succeeded);
            var failedFact = deliveries.Facts.FirstOrDefault(delivery => !delivery.Succeeded);
            if (failedEvent is not null || failedFact is not null) {
                RestoreWorkspace(snapshot);
                var failure = failedEvent?.Failure
                    ?? failedFact?.Failure
                    ?? new ModuleFailure(FailureKind.Constraint, failedEvent?.Message ?? failedFact?.Message ?? "Event handler failed.", null, null);
                return step with {
                    Succeeded = false,
                    InstanceId = null,
                    Failure = failure,
                    Message = failedEvent?.Message ?? failedFact?.Message ?? "Event handler failed.",
                    Events = [],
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
        string domain, string instanceId, string actionName, IReadOnlyDictionary<string, object?>? args = null) {
        if (!TryDomain(domain, out var state))
            return StepFailure("invoke", domain, instanceId,
                new ModuleFailure(FailureKind.Argument, $"Domain '{domain}' is not in the workspace.", null, null),
                $"Domain '{domain}' is not in the workspace.");
        var snapshot = CaptureWorkspace();
        var previousFactKeys = _activeFactKeys;
        _activeFactKeys = new HashSet<string>(StringComparer.Ordinal);
        try {
            var step = InvokeCore(state, instanceId, actionName, args, triggerEvents: true);
            if (!step.Succeeded) {
                RestoreWorkspace(snapshot);
                return step;
            }
            if (DeliveryMode != WorkspaceDeliveryMode.Synchronous || _dispatchQueue is not null)
                return step;
            if (step.Events.Count == 0 && step.SubscriptionFacts.Count == 0)
                return step;
            var dispatched = DispatchSynchronously(step.Events, step.SubscriptionFacts);
            var eventDeliveries = step.Deliveries.Concat(dispatched.Events).ToList();
            var factDeliveries = step.SubscriptionDeliveries.Concat(dispatched.Facts).ToList();
            var failedEvent = eventDeliveries.FirstOrDefault(delivery => !delivery.Succeeded);
            var failedFact = factDeliveries.FirstOrDefault(delivery => !delivery.Succeeded);
            if (failedEvent is null && failedFact is null) {
                return step with {
                    Deliveries = eventDeliveries,
                    SubscriptionDeliveries = factDeliveries,
                };
            }
            RestoreWorkspace(snapshot);
            return step with {
                Succeeded = false,
                Failure = failedEvent?.Failure
                    ?? failedFact?.Failure
                    ?? new ModuleFailure(FailureKind.Constraint, failedEvent?.Message ?? failedFact?.Message ?? "Event handler failed.", null, null),
                Message = failedEvent?.Message ?? failedFact?.Message ?? "Event handler failed.",
                Events = [],
                SubscriptionFacts = [],
                Deliveries = eventDeliveries,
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
        int RecordedCount,
        int DeliveryCount,
        int RecordedFactCount,
        int SubscriptionDeliveryCount,
        long Sequence,
        long EventSequence,
        long FactSequence);

    private WorkspaceSnapshot CaptureWorkspace() => new(
        [.. _domains.Select(state => state.Capture())],
        _recorded.Count,
        _deliveries.Count,
        _recordedFacts.Count,
        _subscriptionDeliveries.Count,
        _sequence,
        _eventSequence,
        _factSequence);

    private void RestoreWorkspace(WorkspaceSnapshot snapshot) {
        for (var index = 0; index < _domains.Count; index++)
            _domains[index].Restore(snapshot.Domains[index]);
        if (_recorded.Count > snapshot.RecordedCount)
            _recorded.RemoveRange(snapshot.RecordedCount, _recorded.Count - snapshot.RecordedCount);
        if (_deliveries.Count > snapshot.DeliveryCount)
            _deliveries.RemoveRange(snapshot.DeliveryCount, _deliveries.Count - snapshot.DeliveryCount);
        if (_recordedFacts.Count > snapshot.RecordedFactCount)
            _recordedFacts.RemoveRange(snapshot.RecordedFactCount, _recordedFacts.Count - snapshot.RecordedFactCount);
        if (_subscriptionDeliveries.Count > snapshot.SubscriptionDeliveryCount)
            _subscriptionDeliveries.RemoveRange(snapshot.SubscriptionDeliveryCount,
                _subscriptionDeliveries.Count - snapshot.SubscriptionDeliveryCount);
        _sequence = snapshot.Sequence;
        _eventSequence = snapshot.EventSequence;
        _factSequence = snapshot.FactSequence;
    }

    private sealed record SynchronousDispatchResult(
        IReadOnlyList<WorkspaceDeliveryTrace> Events,
        IReadOnlyList<WorkspaceSubscriptionDelivery> Facts);

    private SynchronousDispatchResult DispatchSynchronously(
        IEnumerable<WorkspaceEvent> events,
        IEnumerable<WorkspaceSubscriptionFact> facts) {
        if (_dispatchQueue is not null || _factDispatchQueue is not null)
            throw new InvalidOperationException(
                "Workspace dispatch is already active; nested synchronous delivery must flow through the active dispatch queue.");
        _dispatchQueue = new Queue<WorkspaceEvent>();
        _factDispatchQueue = new Queue<WorkspaceSubscriptionFact>();
        var previousGroup = _activeSubscriptionGroup;
        _activeSubscriptionGroup = new SubscriptionDispatchGroup();
        var eventAttempts = new List<WorkspaceDeliveryTrace>();
        var factAttempts = new List<WorkspaceSubscriptionDelivery>();
        try {
            var ok = true;
            foreach (var workspaceEvent in events) {
                if (!DispatchEventDepthFirst(workspaceEvent, eventAttempts, factAttempts)) {
                    ok = false;
                    break;
                }
            }
            if (ok) {
                foreach (var fact in facts) {
                    if (!DispatchFactDepthFirst(fact, eventAttempts, factAttempts))
                        break;
                }
            }
        }
        finally {
            _dispatchQueue = null;
            _factDispatchQueue = null;
            _activeSubscriptionGroup = previousGroup;
        }
        return new SynchronousDispatchResult(eventAttempts, factAttempts);
    }

    /// <summary>Delivers one event depth-first; returns false when a handler failed so the fan-out stops.</summary>
    private bool DispatchEventDepthFirst(
        WorkspaceEvent workspaceEvent,
        List<WorkspaceDeliveryTrace> eventAttempts,
        List<WorkspaceSubscriptionDelivery> factAttempts) {
        foreach (var (trace, nestedEvents, nestedFacts) in Deliver(workspaceEvent)) {
            _deliveries.Add(trace);
            eventAttempts.Add(trace);
            if (!trace.Succeeded)
                return false;
            foreach (var nestedEvent in nestedEvents) {
                if (!DispatchEventDepthFirst(nestedEvent, eventAttempts, factAttempts))
                    return false;
            }
            foreach (var nestedFact in nestedFacts) {
                if (!DispatchFactDepthFirst(nestedFact, eventAttempts, factAttempts))
                    return false;
            }
        }
        return true;
    }

    /// <summary>Delivers one subscription fact depth-first; returns false when a receiver failed.</summary>
    private bool DispatchFactDepthFirst(
        WorkspaceSubscriptionFact fact,
        List<WorkspaceDeliveryTrace> eventAttempts,
        List<WorkspaceSubscriptionDelivery> factAttempts) {
        foreach (var (trace, nestedEvents, nestedFacts) in DeliverSubscription(fact)) {
            _subscriptionDeliveries.Add(trace);
            factAttempts.Add(trace);
            if (!trace.Succeeded)
                return false;
            foreach (var nestedEvent in nestedEvents) {
                if (!DispatchEventDepthFirst(nestedEvent, eventAttempts, factAttempts))
                    return false;
            }
            foreach (var nestedFact in nestedFacts) {
                if (!DispatchFactDepthFirst(nestedFact, eventAttempts, factAttempts))
                    return false;
            }
        }
        return true;
    }

    private IReadOnlyList<WorkspaceDeliveryTrace> DispatchQueue(
        Queue<WorkspaceEvent> queue,
        Queue<WorkspaceSubscriptionFact> factQueue) {
        _dispatchQueue = queue;
        _factDispatchQueue = factQueue;
        var previousGroup = _activeSubscriptionGroup;
        _activeSubscriptionGroup = new SubscriptionDispatchGroup();
        var previousFactKeys = _activeFactKeys;
        _activeFactKeys = new HashSet<string>(StringComparer.Ordinal);
        var deliveredKeys = new HashSet<string>(StringComparer.Ordinal);
        _relayDeliveredKeys = deliveredKeys;
        var attempts = new List<WorkspaceDeliveryTrace>();
        try {
            while (queue.Count > 0 || factQueue.Count > 0) {
                while (queue.Count > 0) {
                    var workspaceEvent = queue.Dequeue();
                    foreach (var (trace, nestedEvents, nestedFacts) in Deliver(workspaceEvent)) {
                        _deliveries.Add(trace);
                        attempts.Add(trace);
                        foreach (var nestedEvent in nestedEvents)
                            queue.Enqueue(nestedEvent);
                        foreach (var nestedFact in nestedFacts) {
                            var record = recordedOrFact(nestedFact, hop: 1);
                            factQueue.Enqueue(record);
                        }
                    }
                }
                if (factQueue.Count == 0)
                    continue;
                var fact = factQueue.Dequeue();
                if (fact.Hop > DeferredHopLimit) {
                    _deadLetteredFacts.Add(fact);
                    var failure = new ModuleFailure(
                        FailureKind.Cascade,
                        $"subscription relay hop limit {DeferredHopLimit} exceeded for subscription '{fact.SubscriptionId}' on producer key '{fact.ProducerKey}'.",
                        $"{fact.ConsumerEntity}.{fact.RelationshipName}", null);
                    var deadTrace = new WorkspaceSubscriptionDelivery(
                        fact.FactId, fact.SubscriptionId, fact.ProducerDomain, fact.ProducerEntity,
                        fact.ProducerKey, fact.Version, fact.ConsumerDomain, fact.ConsumerEntity,
                        null, false, failure, failure.Message);
                    _subscriptionDeliveries.Add(deadTrace);
                    continue;
                }
                foreach (var (trace, nestedEvents, nestedFacts) in DeliverSubscription(fact)) {
                    _subscriptionDeliveries.Add(trace);
                    foreach (var nestedEvent in nestedEvents)
                        queue.Enqueue(nestedEvent);
                    foreach (var nestedFact in nestedFacts) {
                        var record = recordedOrFact(nestedFact, hop: fact.Hop + 1);
                        factQueue.Enqueue(record);
                    }
                }
            }
        }
        finally {
            _dispatchQueue = null;
            _factDispatchQueue = null;
            _activeSubscriptionGroup = previousGroup;
            _activeFactKeys = previousFactKeys;
            _relayDeliveredKeys = null;
        }
        return attempts;

        WorkspaceSubscriptionFact recordedOrFact(WorkspaceSubscriptionFact candidate, int hop) {
            var adjusted = candidate with { Hop = hop };
            if (adjusted.FactId.Length == 0) {
                var recorded = RecordSubscriptionFacts([adjusted], queue: false);
                return recorded.Count > 0 ? recorded[0] : adjusted;
            }
            return adjusted;
        }
    }

    /// <summary>
    /// Delivers every event in the explicit deferred external-relay queue in FIFO order to
    /// matching consumer bindings in deterministic domain topological order then binding
    /// declaration order. Events a handler produces join the same dispatch and drain in the same
    /// call. Subscription facts in the relay queue expand to their receiver rows with receiver
    /// deduplication and a hop cap; facts past the cap are dead-lettered with a loud failure.
    /// Only valid in <see cref="WorkspaceDeliveryMode.DeferredExternalRelay"/>; owned-domain
    /// synchronous mode has no relay queue and refuses this call.
    /// </summary>
    public IReadOnlyList<WorkspaceDeliveryTrace> Drain() {
        if (DeliveryMode != WorkspaceDeliveryMode.DeferredExternalRelay)
            throw new InvalidOperationException(
                "Synchronous workspace delivery has no external relay queue; owned domains dispatch in context. " +
                "Set DeliveryMode to DeferredExternalRelay to simulate an external/cross-service outbox relay.");
        if (_dispatchQueue is not null || _factDispatchQueue is not null)
            return [];
        var queue = new Queue<WorkspaceEvent>();
        while (_externalRelayQueue.Count > 0)
            queue.Enqueue(_externalRelayQueue.Dequeue());
        var factQueue = new Queue<WorkspaceSubscriptionFact>();
        while (_externalSubscriptionRelayQueue.Count > 0)
            factQueue.Enqueue(_externalSubscriptionRelayQueue.Dequeue());
        return DispatchQueue(queue, factQueue);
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
        if (_dispatchQueue is not null)
            throw new InvalidOperationException("Cannot reset a workspace simulator during an active dispatch.");
        foreach (var state in _domains) {
            state.Reset();
        }
        _externalRelayQueue.Clear();
        _externalSubscriptionRelayQueue.Clear();
        _recorded.Clear();
        _deliveries.Clear();
        _recordedFacts.Clear();
        _subscriptionDeliveries.Clear();
        _deadLetteredFacts.Clear();
        _pendingCrossDomainEvents.Clear();
        _pendingCrossDomainFacts.Clear();
        _sequence = 0;
        _eventSequence = 0;
        _factSequence = 0;
    }

    private WorkspaceSimStep InvokeCore(
        DomainState state,
        string instanceId,
        string actionName,
        IReadOnlyDictionary<string, object?>? args,
        bool triggerEvents,
        bool queueEvents = true) {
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

        var crossBefore = _pendingCrossDomainEvents.Count;
        var crossFactBefore = _pendingCrossDomainFacts.Count;
        ModuleOutcome outcome;
        try {
            outcome = RunLocalAction(state, target, actionName, declaredArgs);
        }
        catch {
            _pendingCrossDomainEvents.RemoveRange(crossBefore, _pendingCrossDomainEvents.Count - crossBefore);
            _pendingCrossDomainFacts.RemoveRange(crossFactBefore, _pendingCrossDomainFacts.Count - crossFactBefore);
            throw;
        }
        var crossEvents = _pendingCrossDomainEvents.GetRange(
            crossBefore, _pendingCrossDomainEvents.Count - crossBefore);
        _pendingCrossDomainEvents.RemoveRange(crossBefore, _pendingCrossDomainEvents.Count - crossBefore);
        var crossFacts = _pendingCrossDomainFacts.GetRange(
            crossFactBefore, _pendingCrossDomainFacts.Count - crossFactBefore);
        _pendingCrossDomainFacts.RemoveRange(crossFactBefore, _pendingCrossDomainFacts.Count - crossFactBefore);
        if (!outcome.Succeeded)
            return StepFailure("invoke", state.Id, instanceId, outcome.Failure, outcome.Error ?? "Action failed.");
        state.Revision++;
        if (ActionDispatchesContractEvent(state, target, actionName))
            state.AdvanceVersion(target.Id);
        var stageAfter = StageOf(state.Domain, target);
        var version = state.VersionOf(target.Id);
        List<WorkspaceSubscriptionFact> ownFacts = [];
        if (triggerEvents) {
            var (observedFacts, factFailure) = ObserveActionFacts(
                state, target, actionName, stageBefore, stageAfter, version, hop: 0);
            if (factFailure is not null)
                return StepFailure("invoke", state.Id, instanceId, factFailure, factFailure.Message);
            ownFacts = observedFacts;
        }
        var factsToRecord = new List<WorkspaceSubscriptionFact>();
        if (triggerEvents)
            factsToRecord.AddRange(crossFacts);
        factsToRecord.AddRange(ownFacts);
        var recordedFacts = triggerEvents
            ? RecordSubscriptionFacts(factsToRecord, queue: queueEvents)
            : [];
        var observed = triggerEvents
            ? RecordEvents(crossEvents.Concat(ObserveEvents(state, target, actionName, declaredArgs, stageBefore)), queueEvents)
            : [];
        return new WorkspaceSimStep("invoke", true, state.Id, target.Id, null,
            $"Action '{actionName}' succeeded on '{target.EntityName}'.",
            observed, [], outcome.Instance) {
            SubscriptionFacts = recordedFacts,
        };
    }

    private static bool ActionDispatchesContractEvent(
        DomainState state, ModuleInstance target, string actionName) {
        var entity = state.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, target.EntityName, StringComparison.Ordinal));
        return entity is not null
            && DomainModuleLowering.ActionDispatchesContractEventHook(state.Domain, entity, actionName);
    }

    private ModuleOutcome RunLocalAction(
        DomainState state, ModuleInstance target, string actionName, IReadOnlyDictionary<string, object?> args) {
        try {
            var callArgs = WithCrossDomainPorts(state, target.EntityName, actionName, args);
            return state.Executor.Invoke(target, actionName, callArgs);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) {
            return new ModuleOutcome(false,
                new ModuleFailure(FailureKind.Argument, ex.Message, $"{target.EntityName}.{actionName}", null),
                null, []);
        }
    }

    private sealed record EventDeliveryPlan(
        DomainState Consumer,
        ContractBinding Binding,
        ContractEventSubscriberPlan SubscriberPlan,
        IReadOnlyList<ModuleInstance> Targets,
        IReadOnlyDictionary<string, object?> Payload,
        string OwnerEntity);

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
            return CrossDomainFailure(failure.Kind, failure.Message, failure.ElementPath ?? path, failure.Guard);
        }
        producer.Revision++;
        if (ActionDispatchesContractEvent(producer, instance, action.Name))
            producer.AdvanceVersion(instance.Id);
        var stageAfter = StageOf(producer.Domain, instance);
        var version = producer.VersionOf(instance.Id);
        var (facts, factFailure) = ObserveActionFacts(
            producer, instance, action.Name, stageBefore, stageAfter, version, hop: 0);
        if (factFailure is not null)
            return CrossDomainFailure(factFailure.Kind, factFailure.Message,
                factFailure.ElementPath ?? path, factFailure.Guard);
        foreach (var fact in facts)
            _pendingCrossDomainFacts.Add(fact);
        foreach (var observed in ObserveEvents(producer, instance, action.Name, actionArgs, stageBefore))
            _pendingCrossDomainEvents.Add(observed);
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
        return producer.Executor.TryEvaluatePolicy(instance, policy) switch {
            PolicyEvaluated evaluated => CrossDomainSuccess(evaluated.Value),
            PolicyRefused refused => CrossDomainFailure(FailureKind.Constraint, refused.Message,
                CrossDomainMissingTargetPath(contract, surface), null),
        };
    }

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
        FailureKind kind, string message, string? elementPath, string? guard) =>
        new(StringComparer.Ordinal) {
            ["Error"] = new Dictionary<string, object?>(StringComparer.Ordinal) {
                ["Kind"] = kind.ToString(),
                ["Message"] = message,
                ["ElementPath"] = elementPath,
                ["Guard"] = guard,
            },
        };

    private sealed record LocalInvocationCandidate(
        string ActionName,
        IReadOnlyList<(ModuleInstance Target, string Signature)> Targets);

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
            entry => entry.ObservableKind == SubscriptionObservableKind.Stage
                && entry.FiresOnCreate
                && stageAfter is not null
                && string.Equals(entry.ObservableName, stageAfter, StringComparison.Ordinal),
            version: 0, hop: 0);

    private (List<WorkspaceSubscriptionFact> Facts, ModuleFailure? Failure) ObserveActionFacts(
        DomainState producer,
        ModuleInstance target,
        string actionName,
        string? stageBefore,
        string? stageAfter,
        long version,
        int hop) =>
        ObserveFiredSubscriptionFacts(
            producer, target,
            entry => (entry.ObservableKind == SubscriptionObservableKind.Action
                    && string.Equals(entry.ObservableName, actionName, StringComparison.Ordinal))
                || (entry.ObservableKind == SubscriptionObservableKind.Stage
                    && stageAfter is not null
                    && string.Equals(entry.ObservableName, stageAfter, StringComparison.Ordinal)
                    && !string.Equals(stageBefore, stageAfter, StringComparison.Ordinal)),
            version, hop);

    private (List<WorkspaceSubscriptionFact> Facts, ModuleFailure? Failure) ObserveFiredSubscriptionFacts(
        DomainState producer,
        ModuleInstance target,
        Func<SubscriptionPlanEntry, bool> fires,
        long version,
        int hop) {
        var facts = new List<WorkspaceSubscriptionFact>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var consumer in _domains) {
            foreach (var entry in consumer.SubscriptionPlanEntries) {
                if (!string.Equals(entry.ProducerDomainName, producer.Domain.Name, StringComparison.Ordinal)
                    || !string.Equals(entry.ProducerEntityName, target.EntityName, StringComparison.Ordinal))
                    continue;
                // Same-domain stage observables are still fired in-process by entity lowering.
                if (entry.ObservableKind == SubscriptionObservableKind.Stage
                    && string.Equals(entry.ConsumerDomainName, producer.Domain.Name, StringComparison.Ordinal))
                    continue;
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
                    hop));
            }
        }
        return (facts, null);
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
            if (queue && DeliveryMode == WorkspaceDeliveryMode.DeferredExternalRelay)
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
        entry.ObservableKind == SubscriptionObservableKind.Stage
        && string.Equals(entry.ConsumerDomainName, entry.ProducerDomainName, StringComparison.Ordinal);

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
                    .Select(target => (target, BagSignature(target)))]));
        }
        return candidates;
    }

    private IEnumerable<(WorkspaceSubscriptionDelivery Trace, IReadOnlyList<WorkspaceEvent> NestedEvents, IReadOnlyList<WorkspaceSubscriptionFact> NestedFacts)> DeliverSubscription(
        WorkspaceSubscriptionFact fact) {
        var consumer = FindDomainStateByName(fact.ConsumerDomain);
        if (consumer is null) {
            var failure = new ModuleFailure(
                FailureKind.MissingTarget,
                $"Consumer domain '{fact.ConsumerDomain}' is not in the workspace.",
                $"{fact.ConsumerEntity}.{fact.RelationshipName}", null);
            yield return (FailureSubscriptionDelivery(fact, fact.ConsumerEntity, null, failure), [], []);
            yield break;
        }
        var entry = consumer.SubscriptionPlanEntries.FirstOrDefault(candidate =>
            string.Equals(candidate.SubscriptionId, fact.SubscriptionId, StringComparison.Ordinal));
        if (entry is null) {
            var failure = new ModuleFailure(
                FailureKind.MissingHandler,
                $"Subscription '{fact.SubscriptionId}' has no lowered consumer handler in domain '{fact.ConsumerDomain}'.",
                $"{fact.ConsumerEntity}.{fact.RelationshipName}", null);
            yield return (FailureSubscriptionDelivery(fact, fact.ConsumerEntity, null, failure), [], []);
            yield break;
        }
        var consumerEntity = consumer.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, entry.ConsumerEntityName, StringComparison.Ordinal));
        if (!consumer.HasExecutor) {
            yield return (SuccessSubscriptionDelivery(fact, entry.ConsumerEntityName, null,
                $"No '{entry.ConsumerEntityName}' instances exist in domain '{consumer.Id}' for subscription '{entry.SubscriptionId}'; delivery is a no-op."), [], []);
            yield break;
        }
        if (consumerEntity is null) {
            var failure = new ModuleFailure(
                FailureKind.MissingHandler,
                $"Consumer entity '{entry.ConsumerEntityName}' is not in domain '{fact.ConsumerDomain}'.",
                $"{fact.ConsumerEntity}.{fact.RelationshipName}", null);
            yield return (FailureSubscriptionDelivery(fact, fact.ConsumerEntity, null, failure), [], []);
            yield break;
        }
        if (string.IsNullOrEmpty(fact.ProducerKey)) {
            if (entry.ReceiverRelationshipRequired) {
                var failure = new ModuleFailure(
                    FailureKind.Required,
                    $"Producer key is required for subscription relationship '{entry.ConsumerEntityName}.{entry.RelationshipName}'.",
                    $"{entry.ConsumerEntityName}.{entry.RelationshipName}", null);
                yield return (FailureSubscriptionDelivery(fact, entry.ConsumerEntityName, null, failure), [], []);
                yield break;
            }
            yield return (SuccessSubscriptionDelivery(fact, entry.ConsumerEntityName, null,
                $"Empty producer key for optional subscription relationship '{entry.ConsumerEntityName}.{entry.RelationshipName}'; delivery is a no-op."), [], []);
            yield break;
        }
        var receivers = OrderSubscriberTargets(consumer, consumerEntity,
            ResolveSubscriptionReceivers(consumer, consumerEntity, entry, fact.ProducerKey));
        if (receivers.Count == 0) {
            yield return (SuccessSubscriptionDelivery(fact, entry.ConsumerEntityName, null,
                $"No related '{entry.ConsumerEntityName}' rows matching {entry.RelationshipName} == {fact.ProducerKey} in domain '{consumer.Id}' for subscription '{entry.SubscriptionId}'; delivery is a no-op."), [], []);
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
                yield return (FailureSubscriptionDelivery(fact, receiver.EntityName, receiver.Id, failure), [], []);
                yield break;
            }
            var stageBefore = StageOf(consumer.Domain, receiver);
            var invocationCandidates = CollectLocalInvocationCandidates(consumer, receiver, consumerEntity, entry);
            var applyArgs = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var index = 0; index < entry.CarriedFields.Count; index++)
                applyArgs[SubscriptionHookFacts.CarriedParameterName(index)] =
                    index < fact.CarriedValues.Count ? fact.CarriedValues[index] : null;
            AddCrossDomainPortArguments(consumer, receiver.EntityName, applyMethodName, applyArgs);
            var crossEventBefore = _pendingCrossDomainEvents.Count;
            var crossFactBefore = _pendingCrossDomainFacts.Count;
            ModuleOutcome outcome;
            try {
                outcome = consumer.Executor.InvokeModuleMethod(receiver, applyMethodName, applyArgs);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) {
                outcome = new ModuleOutcome(false,
                    new ModuleFailure(FailureKind.Argument, ex.Message, $"{receiver.EntityName}.{applyMethodName}", null),
                    null, []);
            }
            var crossEvents = _pendingCrossDomainEvents.GetRange(
                crossEventBefore, _pendingCrossDomainEvents.Count - crossEventBefore);
            _pendingCrossDomainEvents.RemoveRange(crossEventBefore, _pendingCrossDomainEvents.Count - crossEventBefore);
            var crossFacts = _pendingCrossDomainFacts.GetRange(
                crossFactBefore, _pendingCrossDomainFacts.Count - crossFactBefore);
            _pendingCrossDomainFacts.RemoveRange(crossFactBefore, _pendingCrossDomainFacts.Count - crossFactBefore);
            if (!outcome.Succeeded) {
                var failure = outcome.Failure ?? new ModuleFailure(
                    FailureKind.Constraint,
                    outcome.Error ?? "Subscription handler failed.",
                    $"{receiver.EntityName}.{applyMethodName}", null);
                yield return (FailureSubscriptionDelivery(fact, receiver.EntityName, receiver.Id, failure), [], []);
                yield break;
            }
            consumer.Revision++;
            var nestedEvents = crossEvents.Count == 0 ? [] : RecordEvents(crossEvents, queue: false);
            var nestedRawFacts = new List<WorkspaceSubscriptionFact>();
            foreach (var crossFact in crossFacts)
                nestedRawFacts.Add(crossFact with { Hop = fact.Hop + 1 });

            var stageAfter = StageOf(consumer.Domain, receiver);
            var invoked = new List<(string ActionName, List<ModuleInstance> Targets)>();
            foreach (var candidate in invocationCandidates) {
                var changed = candidate.Targets
                    .Where(item => !string.Equals(item.Signature, BagSignature(item.Target), StringComparison.Ordinal))
                    .Select(item => item.Target)
                    .ToList();
                if (changed.Count > 0)
                    invoked.Add((candidate.ActionName, changed));
            }
            var selfActions = invoked
                .Where(item => item.Targets.Count == 1 && ReferenceEquals(item.Targets[0], receiver))
                .Select(item => item.ActionName)
                .ToHashSet(StringComparer.Ordinal);
            ModuleFailure? nestedFailure = null;
            if (stageAfter != stageBefore || selfActions.Count > 0) {
                var nextVersion = consumer.VersionOf(receiver.Id) + 1;
                var (selfFacts, selfFailure) = ObserveFiredSubscriptionFacts(
                    consumer, receiver,
                    candidate => (candidate.ObservableKind == SubscriptionObservableKind.Action
                            && selfActions.Contains(candidate.ObservableName))
                        || (candidate.ObservableKind == SubscriptionObservableKind.Stage
                            && stageAfter is not null
                            && !string.Equals(stageBefore, stageAfter, StringComparison.Ordinal)
                            && string.Equals(candidate.ObservableName, stageAfter, StringComparison.Ordinal)),
                    nextVersion, fact.Hop + 1);
                if (selfFailure is not null) {
                    nestedFailure = selfFailure;
                }
                else {
                    if (selfFacts.Count > 0)
                        consumer.AdvanceVersion(receiver.Id);
                    nestedRawFacts.AddRange(selfFacts);
                }
            }
            if (nestedFailure is null) {
                foreach (var groupInvoke in invoked) {
                    foreach (var target in groupInvoke.Targets) {
                        if (ReferenceEquals(target, receiver))
                            continue;
                        var nextVersion = consumer.VersionOf(target.Id) + 1;
                        var (actionFacts, actionFailure) = ObserveFiredSubscriptionFacts(
                            consumer, target,
                            candidate => candidate.ObservableKind == SubscriptionObservableKind.Action
                                && string.Equals(candidate.ObservableName, groupInvoke.ActionName, StringComparison.Ordinal),
                            nextVersion, fact.Hop + 1);
                        if (actionFailure is not null) {
                            nestedFailure = actionFailure;
                            break;
                        }
                        if (actionFacts.Count > 0) {
                            consumer.AdvanceVersion(target.Id);
                            nestedRawFacts.AddRange(actionFacts);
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
                    nestedRawFacts.AddRange(createFacts.Select(factRecord => factRecord with { Hop = fact.Hop + 1 }));
                }
            }
            if (nestedFailure is not null) {
                yield return (FailureSubscriptionDelivery(fact, receiver.EntityName, receiver.Id, nestedFailure), [], []);
                yield break;
            }
            var recordedNested = nestedRawFacts.Count == 0
                ? []
                : RecordSubscriptionFacts(nestedRawFacts, queue: false);
            yield return (SuccessSubscriptionDelivery(fact, receiver.EntityName, receiver.Id,
                $"Subscription '{entry.SubscriptionId}' applied to '{receiver.EntityName}' '{receiver.Id}'."),
                nestedEvents, recordedNested);
        }
    }

    private static WorkspaceSubscriptionDelivery SuccessSubscriptionDelivery(
        WorkspaceSubscriptionFact fact, string consumerEntity, string? instanceId, string message) =>
        new(fact.FactId, fact.SubscriptionId, fact.ProducerDomain, fact.ProducerEntity, fact.ProducerKey,
            fact.Version, fact.ConsumerDomain, consumerEntity, instanceId, true, null, message);

    private static WorkspaceSubscriptionDelivery FailureSubscriptionDelivery(
        WorkspaceSubscriptionFact fact, string consumerEntity, string? instanceId, ModuleFailure failure) =>
        new(fact.FactId, fact.SubscriptionId, fact.ProducerDomain, fact.ProducerEntity, fact.ProducerKey,
            fact.Version, fact.ConsumerDomain, consumerEntity, instanceId, false, failure, failure.Message);

    private IReadOnlyList<WorkspaceEvent> ObserveEvents(
        DomainState producer,
        ModuleInstance target,
        string actionName,
        IReadOnlyDictionary<string, object?> args,
        string? stageBefore) {
        if (producer.Domain.ContractEvents.Count == 0)
            return [];
        var events = new List<WorkspaceEvent>();
        var stageAfter = StageOf(producer.Domain, target);
        foreach (var declaration in producer.Domain.ContractEvents) {
            var observed = ContractEventDeclaration.Resolve(producer.Domain, declaration);
            if (observed is not { } observable)
                continue;
            var fires = observable.Kind switch {
                ContractEventObservableKind.Action =>
                    string.Equals(observable.Entity.Name, target.EntityName, StringComparison.Ordinal)
                    && string.Equals(declaration.ObservableName, actionName, StringComparison.Ordinal),
                ContractEventObservableKind.Stage =>
                    string.Equals(observable.Entity.Name, target.EntityName, StringComparison.Ordinal)
                    && string.Equals(stageAfter, declaration.ObservableName, StringComparison.Ordinal)
                    && !string.Equals(stageBefore, declaration.ObservableName, StringComparison.Ordinal),
                _ => false,
            };
            if (!fires)
                continue;
            var payload = BuildPayload(producer.Domain, declaration, target, args);
            var key = ProducerKey(producer.Domain, target, producer);
            var version = producer.VersionOf(target.Id);
            var idempotencyKey = CanonicalKey(
                producer.Id, declaration.Name, target.EntityName, key, version);
            events.Add(new WorkspaceEvent(
                "",
                producer.Id,
                declaration.Name,
                declaration.PayloadTypeName,
                payload,
                idempotencyKey,
                target.EntityName,
                declaration.ObservableName,
                0) { AggregateId = key });
        }
        return events;
    }

    private IReadOnlyList<WorkspaceEvent> RecordEvents(IEnumerable<WorkspaceEvent> events, bool queue = true) {
        var recorded = new List<WorkspaceEvent>();
        foreach (var candidate in events) {
            var eventRecord = candidate with {
                EventId = $"{candidate.IdempotencyKey}#{++_eventSequence}",
                Sequence = ++_sequence,
            };
            if (queue) {
                if (_dispatchQueue is not null)
                    _dispatchQueue.Enqueue(eventRecord);
                else if (DeliveryMode == WorkspaceDeliveryMode.DeferredExternalRelay)
                    _externalRelayQueue.Enqueue(eventRecord);
            }
            _recorded.Add(eventRecord);
            recorded.Add(eventRecord);
        }
        return recorded;
    }

    private static string ProducerKey(Domain domain, ModuleInstance target, DomainState state) {
        var entity = domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, target.EntityName, StringComparison.Ordinal));
        var keyNames = entity is { KeyProperties.Count: > 0 }
            ? entity.KeyProperties
            : entity is not null && DirectRelationshipFacts.TryGetProperty(domain, entity, "Id", null, out _)
                ? ["Id"]
                : null;
        if (keyNames is not null) {
            var values = keyNames
                .Select(key => target.Bag.TryGetValue(key, out var value)
                    ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
                    : "")
                .ToArray();
            if (values.Any(value => value.Length > 0))
                return string.Join(",", values);
        }
        return state.CreatedInstances.TryGetValue(target.Id, out var ordinal)
            ? ordinal.ToString(CultureInfo.InvariantCulture)
            : target.Id;
    }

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

    private static IReadOnlyDictionary<string, object?> BuildPayload(
        Domain domain,
        ContractEventDeclaration declaration,
        ModuleInstance target,
        IReadOnlyDictionary<string, object?> args) {
        var valueType = domain.Types.OfType<ValueType>().FirstOrDefault(type =>
            string.Equals(type.Name, declaration.PayloadTypeName, StringComparison.Ordinal));
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (valueType is null)
            return payload;
        foreach (var property in valueType.Properties) {
            var value = LookupPayloadField(args, property.Name);
            if (value is MissingValue) {
                value = target.Bag.TryGetValue(property.Name, out var entityValue) ? entityValue : null;
            }
            payload[property.Name] = ReferenceEquals(value, MissingValue.Instance) ? null : value;
        }
        return payload;
    }

    private sealed class MissingValue {
        public static readonly MissingValue Instance = new();
    }

    private static object? LookupPayloadField(IReadOnlyDictionary<string, object?> args, string name) {
        if (TryGetIgnoreCase(args, name, out var direct))
            return direct;
        foreach (var value in args.Values) {
            if (value is IReadOnlyDictionary<string, object?> nested && TryGetIgnoreCase(nested, name, out var found))
                return found;
            if (value is IDictionary<string, object?> mutable && TryGetIgnoreCase(mutable, name, out var foundMutable))
                return foundMutable;
        }
        return MissingValue.Instance;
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

    /// <summary>
    /// Resolves every matching consumer binding, subscriber plan, and related receiver rows before
    /// invoking any handler. A binding whose action is missing or whose stateful handler has no
    /// direct relationship fails the event without running an earlier handler (fail-fast preflight,
    /// matching the generated Host dispatcher and #1548). Zero related rows is a successful no-op.
    /// Only once every handler is present are the resolved plans delivered in order.
    /// </summary>
    private IEnumerable<(WorkspaceDeliveryTrace Trace, IReadOnlyList<WorkspaceEvent> NestedEvents, IReadOnlyList<WorkspaceSubscriptionFact> NestedFacts)> Deliver(WorkspaceEvent workspaceEvent) {
        var plans = new List<EventDeliveryPlan>();
        var failures = new List<WorkspaceDeliveryTrace>();
        foreach (var consumer in _domains) {
            if (string.Equals(consumer.Id, workspaceEvent.ProducerDomain, StringComparison.Ordinal))
                continue;
            foreach (var binding in consumer.Domain.ContractBindings) {
                var fact = consumer.Analysis.GetMetadata<ContractBindingMetadata>(binding);
                if (fact is null || fact.Status != ContractBindingStatus.Bound
                    || fact.EndpointKind != ContractEndpointKind.Event || fact.Endpoint is null)
                    continue;
                var contract = consumer.Domain.ImportedContracts.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, binding.ContractName, StringComparison.Ordinal));
                var endpoint = contract?.Endpoints.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, fact.Endpoint, StringComparison.Ordinal));
                if (contract is null || endpoint is null)
                    continue;
                var sourceId = (contract.UsesId ?? contract.SourceIdentifier).ToLowerInvariant();
                if (!string.Equals(sourceId, workspaceEvent.ProducerDomain, StringComparison.Ordinal)
                    && !string.Equals(contract.SourceIdentifier, workspaceEvent.ProducerDomain, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.Equals(endpoint.Name, workspaceEvent.EventName, StringComparison.Ordinal))
                    continue;
                var found = FindActionVariants(consumer.Domain, binding.ActionName);
                if (found is null) {
                    failures.Add(DeliveryFailure(workspaceEvent, consumer, binding, ownerName: null, instanceId: null,
                        new ModuleFailure(FailureKind.Argument,
                            $"Consumer action '{binding.ActionName}' was not found in domain '{consumer.Domain.Name}'.",
                            $"{consumer.Domain.Name}.{binding.ActionName}", null)));
                    continue;
                }
                var (owner, actionVariants) = found.Value;
                ContractEventSubscriberPlan subscriberPlan;
                try {
                    subscriberPlan = ContractEventSubscriberAnalysis.Analyze(
                        consumer.Domain, binding, owner, actionVariants, consumer.Analysis);
                }
                catch (InvalidOperationException ex) {
                    failures.Add(DeliveryFailure(workspaceEvent, consumer, binding, owner.Name, instanceId: null,
                        new ModuleFailure(FailureKind.Argument, ex.Message,
                            $"{owner.Name}.{binding.ActionName}", null)));
                    continue;
                }
                if (!subscriberPlan.IsStateless && subscriberPlan.Relationship is null) {
                    failures.Add(DeliveryFailure(workspaceEvent, consumer, binding, owner.Name, instanceId: null,
                        new ModuleFailure(FailureKind.Argument,
                            subscriberPlan.RelationshipError
                                ?? $"Consumer handler '{owner.Name}.{binding.ActionName}' has no direct relationship to the event producer.",
                            $"{owner.Name}.{binding.ActionName}", null)));
                    continue;
                }
                var deliveredPayload = BuildSubscriberPayload(subscriberPlan, binding, workspaceEvent.Payload);
                if (subscriberPlan.IsStateless) {
                    plans.Add(new EventDeliveryPlan(
                        consumer, binding, subscriberPlan, [], deliveredPayload, owner.Name));
                    continue;
                }
                var instances = consumer.HasExecutor
                    ? consumer.Executor.Instances
                        .Where(instance => string.Equals(instance.EntityName, owner.Name, StringComparison.Ordinal))
                        .ToList()
                    : [];
                var relationship = subscriberPlan.Relationship!;
                var targets = instances
                    .Where(instance => instance.Bag.TryGetValue(relationship.ConsumerPropertyName, out var key)
                        && key is not null
                        && string.Equals(
                            Convert.ToString(key, CultureInfo.InvariantCulture),
                            workspaceEvent.AggregateId,
                            StringComparison.Ordinal))
                    .ToList();
                targets = OrderSubscriberTargets(consumer, owner, targets);
                plans.Add(new EventDeliveryPlan(
                    consumer, binding, subscriberPlan, targets, deliveredPayload, owner.Name));
            }
        }
        if (failures.Count > 0) {
            foreach (var failure in failures)
                yield return (failure, [], []);
            yield break;
        }
        foreach (var plan in plans) {
            if (plan.SubscriberPlan.IsStateless) {
                var handlerArgs = HandlerArguments(plan);
                var outcome = InvokeStatelessAction(plan.Consumer, plan.OwnerEntity, plan.Binding.ActionName, handlerArgs);
                if (outcome.Succeeded) {
                    plan.Consumer.Revision++;
                    yield return (new WorkspaceDeliveryTrace(
                        workspaceEvent.EventId, workspaceEvent.ProducerDomain, workspaceEvent.EventName,
                        plan.Consumer.Id, plan.Binding.Name, plan.Binding.ActionName, null, true, null,
                        $"Action '{plan.Binding.ActionName}' succeeded on '{plan.OwnerEntity}'."),
                        [], []);
                }
                else {
                    yield return (DeliveryFailure(workspaceEvent, plan.Consumer, plan.Binding, plan.OwnerEntity, null,
                        outcome.Failure ?? new ModuleFailure(FailureKind.Constraint,
                            outcome.Error ?? "Handler failed.", $"{plan.OwnerEntity}.{plan.Binding.ActionName}", null)),
                        [], []);
                    yield break;
                }
                continue;
            }
            if (plan.Targets.Count == 0) {
                var relationshipProperty = plan.SubscriberPlan.Relationship?.ConsumerPropertyName ?? "";
                yield return (new WorkspaceDeliveryTrace(
                    workspaceEvent.EventId, workspaceEvent.ProducerDomain, workspaceEvent.EventName,
                    plan.Consumer.Id, plan.Binding.Name, plan.Binding.ActionName, null, true, null,
                    $"No related '{plan.OwnerEntity}' rows matching {relationshipProperty} == {workspaceEvent.AggregateId} in domain '{plan.Consumer.Id}' for event '{workspaceEvent.EventName}'; delivery is a no-op."),
                    [], []);
                continue;
            }
            foreach (var target in plan.Targets) {
                var handlerArgs = HandlerArguments(plan);
                var step = InvokeCore(plan.Consumer, target.Id, plan.Binding.ActionName, handlerArgs,
                    triggerEvents: true, queueEvents: false);
                if (step.Succeeded) {
                    yield return (new WorkspaceDeliveryTrace(
                        workspaceEvent.EventId, workspaceEvent.ProducerDomain, workspaceEvent.EventName,
                        plan.Consumer.Id, plan.Binding.Name, plan.Binding.ActionName, target.Id, true, null, step.Message),
                        step.Events, step.SubscriptionFacts);
                }
                else {
                    yield return (DeliveryFailure(workspaceEvent, plan.Consumer, plan.Binding, target.EntityName, target.Id,
                        step.Failure ?? new ModuleFailure(FailureKind.Constraint, step.Message ?? "Handler failed.", null, null)),
                        step.Events, step.SubscriptionFacts);
                    yield break;
                }
            }
        }
    }

    private static Dictionary<string, object?> HandlerArguments(EventDeliveryPlan plan) =>
        new(StringComparer.Ordinal) {
            [plan.Binding.LocalParameterName] = new Dictionary<string, object?>(plan.Payload, StringComparer.Ordinal),
        };

    private static IReadOnlyDictionary<string, object?> BuildSubscriberPayload(
        ContractEventSubscriberPlan plan,
        ContractBinding binding,
        IReadOnlyDictionary<string, object?> sourcePayload) {
        // The subscriber plan names the fields the handler reads (and routes on). The lowered
        // handler action still validates every declared value-payload member where it enters the
        // action, so the simulator carries the event's declared payload values projected onto the
        // consumer's local names, matching generated action semantics. Unused fields the event did
        // not carry stay absent.
        var localNameBySource = plan.Fields
            .GroupBy(field => field.SourceMemberName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().DomainName, StringComparer.Ordinal);
        var fieldMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var map in binding.FieldMaps)
            fieldMap.TryAdd(map.RemoteFieldName, map.LocalFieldName);
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in sourcePayload) {
            var localName = localNameBySource.TryGetValue(name, out var mappedName)
                ? mappedName
                : fieldMap.TryGetValue(name, out var fieldMappedName)
                    ? fieldMappedName
                    : name;
            payload[localName] = value;
        }
        foreach (var field in plan.Fields) {
            if (payload.ContainsKey(field.DomainName))
                continue;
            if (TryGetIgnoreCase(sourcePayload, field.SourceMemberName, out var value)
                || TryGetIgnoreCase(sourcePayload, field.DomainName, out value))
                payload[field.DomainName] = value;
            else
                payload[field.DomainName] = null;
        }
        return payload;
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

    private static WorkspaceDeliveryTrace DeliveryFailure(
        WorkspaceEvent workspaceEvent,
        DomainState consumer,
        ContractBinding binding,
        string? ownerName,
        string? instanceId,
        ModuleFailure failure) =>
        new(workspaceEvent.EventId, workspaceEvent.ProducerDomain, workspaceEvent.EventName,
            consumer.Id, binding.Name, binding.ActionName, instanceId, false, failure, failure.Message);

    private static (Entity Entity, IReadOnlyList<Action> Actions)? FindActionVariants(Domain domain, string actionName) {
        foreach (var entity in domain.Types.OfType<Entity>()) {
            var actions = new List<Action>();
            actions.AddRange(entity.Actions.Where(candidate =>
                string.Equals(candidate.Name, actionName, StringComparison.Ordinal)));
            foreach (var stage in entity.Stages)
                actions.AddRange(stage.Actions.Where(candidate =>
                    string.Equals(candidate.Name, actionName, StringComparison.Ordinal)));
            if (actions.Count > 0)
                return (entity, actions);
        }
        return null;
    }

    private ModuleOutcome InvokeStatelessAction(
        DomainState state, string entityName, string actionName, IReadOnlyDictionary<string, object?> args) {
        try {
            var callArgs = WithCrossDomainPorts(state, entityName, actionName, args);
            return state.Executor.InvokeStateless(entityName, actionName, callArgs);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) {
            return new ModuleOutcome(false,
                new ModuleFailure(FailureKind.Argument, ex.Message, $"{entityName}.{actionName}", null),
                null, []);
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
        new(op, false, domain, instanceId, failure, message, [], [], null);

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

    private sealed class DomainState(Domain domain, AnalysisResult analysis, string id) {
        private ModuleInstanceExecutor? _executor;
        public Domain Domain { get; } = domain;
        public AnalysisResult Analysis { get; } = analysis;
        public string Id { get; } = id;
        public ModuleInstanceExecutor Executor => _executor ??= new ModuleInstanceExecutor(Domain);
        public bool HasExecutor => _executor is not null;
        public long Revision { get; set; }
        public Dictionary<string, long> CreatedInstances { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> InstanceVersions { get; } = new(StringComparer.Ordinal);
        public long CreatedCount { get; set; }
        private IReadOnlyList<SubscriptionPlanEntry>? _planEntries;
        public IReadOnlyList<SubscriptionPlanEntry> SubscriptionPlanEntries => _planEntries ??= BuildPlanEntries();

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
            _executor = null;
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