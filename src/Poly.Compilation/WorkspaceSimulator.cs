using System.Globalization;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Runtime;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Compilation;

/// <summary>One producer event observable recorded at the host commit boundary.</summary>
public sealed record WorkspaceOutboxEvent(
    string EventId,
    string ProducerDomain,
    string EventName,
    string PayloadType,
    IReadOnlyDictionary<string, object?> Payload,
    string IdempotencyKey,
    string EntityName,
    string ObservableName,
    long Sequence);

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

/// <summary>A read-only snapshot of one simulator instance's bag and stage.</summary>
public sealed record WorkspaceInstanceSnapshot(
    string Domain,
    string Id,
    string EntityName,
    string? Stage,
    IReadOnlyDictionary<string, object?> Properties);

/// <summary>The outcome of one simulator step, plus events recorded and deliveries attempted.</summary>
public sealed record WorkspaceSimStep(
    string Op,
    bool Succeeded,
    string Domain,
    string? InstanceId,
    ModuleFailure? Failure,
    string? Message,
    IReadOnlyList<WorkspaceOutboxEvent> Events,
    IReadOnlyList<WorkspaceDeliveryTrace> Deliveries,
    object? Value = null);

/// <summary>
/// Deterministic multi-domain workspace simulator over per-domain lowered modules. Each domain
/// keeps its own <see cref="ModuleInstanceExecutor"/> and instance dictionary (no shared entity
/// graph). A successful producer action or stage entry observed by a contract-surface event
/// enqueues an outbox intent after the producer run commits; <see cref="Drain"/> (or
/// <see cref="AutoDeliver"/>) delivers it in deterministic consumer/binding order to bound local
/// handler actions. A failed consumer handler is a failed delivery trace and never rolls back the
/// producer. A bind targeting a read-only operation endpoint dispatches to the producer domain's
/// executor on the same simulator before the consumer local body runs; a producer failure is
/// returned with its original kind, path and guard.
/// </summary>
public sealed class WorkspaceSimulator {
    private readonly IReadOnlyList<DomainState> _domains;
    private readonly Dictionary<string, DomainState> _byId;
    private readonly Queue<WorkspaceOutboxEvent> _outbox = new();
    private long _sequence;
    private bool _delivering;
    private long _eventSequence;

    /// <summary>When true (default), a step immediately drains events it enqueued.</summary>
    public bool AutoDeliver { get; set; } = true;

    /// <summary>Events currently waiting to be delivered.</summary>
    public int PendingEventCount => _outbox.Count;

    /// <summary>Every outbox event recorded so far, in enqueue order.</summary>
    public IReadOnlyList<WorkspaceOutboxEvent> RecordedEvents { get; }

    private readonly List<WorkspaceOutboxEvent> _recorded = [];
    private readonly List<WorkspaceDeliveryTrace> _deliveries = [];

    /// <summary>Every delivery attempted so far, in delivery order.</summary>
    public IReadOnlyList<WorkspaceDeliveryTrace> Deliveries => _deliveries;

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
        var events = EnqueueEvents(ObserveEvents(state, instance, "Create", new Dictionary<string, object?>(), stageBefore: null));
        var deliveries = AutoDeliver && events.Count > 0 ? Drain() : [];
        return new WorkspaceSimStep("create", true, state.Id, instance.Id, null,
            $"Instance '{instance.Id}' of '{entityName}' created.", events, deliveries, null);
    }

    /// <summary>
    /// Invokes one action on one domain instance. A bound read-only operation endpoint is
    /// dispatched to the producer domain first (with field maps applied), then the local body
    /// runs; a producer failure returns without running the local body. Observed event contracts
    /// enqueue outbox intents after the producer run succeeds. With <see cref="AutoDeliver"/>
    /// the enqueued events drain before the step returns.
    /// </summary>
    public WorkspaceSimStep Invoke(
        string domain, string instanceId, string actionName, IReadOnlyDictionary<string, object?>? args = null) {
        if (!TryDomain(domain, out var state))
            return StepFailure("invoke", domain, instanceId,
                new ModuleFailure(FailureKind.Argument, $"Domain '{domain}' is not in the workspace.", null, null),
                $"Domain '{domain}' is not in the workspace.");
        var step = InvokeCore(state, instanceId, actionName, args, triggerEvents: true);
        if (!step.Succeeded || !AutoDeliver || step.Events.Count == 0)
            return step;
        var deliveries = Drain();
        return step with { Deliveries = [.. step.Deliveries, .. deliveries] };
    }

    /// <summary>
    /// Delivers every queued outbox event in FIFO order to matching consumer bindings in
    /// deterministic domain topological order then binding declaration order. Events a handler
    /// enqueues join the same queue and drain in the same call.
    /// </summary>
    public IReadOnlyList<WorkspaceDeliveryTrace> Drain() {
        if (_delivering)
            return [];
        _delivering = true;
        var attempts = new List<WorkspaceDeliveryTrace>();
        try {
            while (_outbox.Count > 0) {
                var outboxEvent = _outbox.Dequeue();
                foreach (var trace in Deliver(outboxEvent)) {
                    _deliveries.Add(trace);
                    attempts.Add(trace);
                }
            }
        }
        finally {
            _delivering = false;
        }
        return attempts;
    }

    /// <summary>Every instance currently held by one domain, in creation order.</summary>
    public IReadOnlyList<WorkspaceInstanceSnapshot> Instances(string domain) {
        if (!TryDomain(domain, out var state) || !state.HasExecutor)
            return [];
        return [.. state.Executor.Instances.Select(instance => new WorkspaceInstanceSnapshot(
            state.Id, instance.Id, instance.EntityName, StageOf(state.Domain, instance),
            new Dictionary<string, object?>(instance.Bag, StringComparer.Ordinal)))];
    }

    /// <summary>Reads one instance's bag snapshot, or null when the domain or instance is absent.</summary>
    public WorkspaceInstanceSnapshot? FindInstance(string domain, string instanceId) {
        if (!TryDomain(domain, out var state) || !state.HasExecutor
            || !state.Executor.TryGet(instanceId, out var instance) || instance is null)
            return null;
        return new WorkspaceInstanceSnapshot(
            state.Id, instance.Id, instance.EntityName, StageOf(state.Domain, instance),
            new Dictionary<string, object?>(instance.Bag, StringComparer.Ordinal));
    }

    /// <summary>Clears all instances, outbox state and recorded traces, keeping the domains.</summary>
    public void Reset() {
        foreach (var state in _domains) {
            state.Reset();
        }
        _outbox.Clear();
        _recorded.Clear();
        _deliveries.Clear();
        _sequence = 0;
        _eventSequence = 0;
    }

    private WorkspaceSimStep InvokeCore(
        DomainState state,
        string instanceId,
        string actionName,
        IReadOnlyDictionary<string, object?>? args,
        bool triggerEvents) {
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

        // Sync read-only operation bind: dispatch producer first; producer failure translates
        // without losing kind/path/guard and skips the consumer local body.
        if (FindOperationBinding(state, actionName) is { } operation) {
            var dispatched = DispatchOperation(state, operation, declaredArgs, out var producerEvents);
            if (dispatched is { } failure)
                return StepFailure("invoke", state.Id, instanceId, failure, failure.Message);
            var local = RunLocalAction(state, target, actionName, declaredArgs);
            if (!local.Succeeded)
                return StepFailure("invoke", state.Id, instanceId, local.Failure, local.Error ?? "Action failed.");
            state.Revision++;
            var events = triggerEvents
                ? EnqueueEvents(producerEvents.Concat(ObserveEvents(state, target, actionName, declaredArgs, stageBefore)))
                : [];
            return new WorkspaceSimStep("invoke", true, state.Id, target.Id, null,
                $"Action '{actionName}' succeeded on '{target.EntityName}'.",
                events, [], local.Instance);
        }

        var outcome = RunLocalAction(state, target, actionName, declaredArgs);
        if (!outcome.Succeeded)
            return StepFailure("invoke", state.Id, instanceId, outcome.Failure, outcome.Error ?? "Action failed.");
        state.Revision++;
        var observed = triggerEvents
            ? EnqueueEvents(ObserveEvents(state, target, actionName, declaredArgs, stageBefore))
            : [];
        return new WorkspaceSimStep("invoke", true, state.Id, target.Id, null,
            $"Action '{actionName}' succeeded on '{target.EntityName}'.",
            observed, [], outcome.Instance);
    }

    private ModuleOutcome RunLocalAction(
        DomainState state, ModuleInstance target, string actionName, IReadOnlyDictionary<string, object?> args) {
        try {
            return state.Executor.Invoke(target, actionName, args);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) {
            return new ModuleOutcome(false,
                new ModuleFailure(FailureKind.Argument, ex.Message, $"{target.EntityName}.{actionName}", null),
                null, []);
        }
    }

    private sealed record OperationBindingInfo(
        DomainState Consumer,
        ContractBinding Binding,
        DomainState Producer,
        ContractEndpoint Endpoint,
        Action ProducerAction,
        string ProducerParameterName,
        IReadOnlyDictionary<string, string> FieldMap);

    private OperationBindingInfo? FindOperationBinding(DomainState consumer, string actionName) {
        foreach (var binding in consumer.Domain.ContractBindings) {
            if (!string.Equals(binding.ActionName, actionName, StringComparison.Ordinal))
                continue;
            var fact = consumer.Analysis.GetMetadata<ContractBindingMetadata>(binding);
            if (fact is null || fact.Status != ContractBindingStatus.Bound
                || fact.EndpointKind != ContractEndpointKind.Operation || fact.Endpoint is null)
                continue;
            var contract = consumer.Domain.ImportedContracts.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, binding.ContractName, StringComparison.Ordinal));
            var endpoint = contract?.Endpoints.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, fact.Endpoint, StringComparison.Ordinal));
            if (contract is null || endpoint is null)
                continue;
            var producerId = (contract.UsesId ?? contract.SourceIdentifier).ToLowerInvariant();
            var producer = FindDomain(producerId)
                ?? FindDomain(contract.SourceIdentifier.ToLowerInvariant());
            if (producer is null)
                continue;
            var sourceActionName = endpoint.SourceName ?? endpoint.Name;
            var producerAction = producer.Domain.Types.OfType<Entity>()
                .SelectMany(entity => entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions)))
                .FirstOrDefault(action => string.Equals(action.Name, sourceActionName, StringComparison.Ordinal)
                    && (endpoint.TargetEntity is null
                        || producer.Domain.Types.OfType<Entity>().Any(entity =>
                            string.Equals(entity.Name, endpoint.TargetEntity, StringComparison.Ordinal)
                            && (entity.Actions.Contains(action)
                                || entity.Stages.Any(stage => stage.Actions.Contains(action))))));
            if (producerAction is null || producerAction.Parameters.Count != 1)
                continue;
            var fieldMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var map in binding.FieldMaps) {
                // Remote is the producer payload field; local is the consumer payload field.
                fieldMap[map.LocalFieldName] = map.RemoteFieldName;
            }
            return new OperationBindingInfo(
                consumer, binding, producer, endpoint, producerAction,
                producerAction.Parameters[0].Name, fieldMap);
        }
        return null;
    }

    private DomainState? FindDomain(string id) =>
        _byId.TryGetValue(id, out var state) ? state : null;

    private ModuleFailure? DispatchOperation(
        DomainState consumer,
        OperationBindingInfo info,
        IReadOnlyDictionary<string, object?> localArgs,
        out IReadOnlyList<WorkspaceOutboxEvent> producerEvents) {
        producerEvents = [];
        var producer = info.Producer;
        var localParameter = info.Binding.LocalParameterName;
        var payload = LookupArgument(localArgs, localParameter) ?? FindSoleParameterValue(localArgs);
        var mapped = MapPayload(payload, info.FieldMap);
        var targetEntityName = info.Endpoint.TargetEntity;
        if (targetEntityName is null) {
            // Derive the owning entity of the exported action.
            var entity = producer.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                candidate.Actions.Contains(info.ProducerAction)
                || candidate.Stages.Any(stage => stage.Actions.Contains(info.ProducerAction)));
            targetEntityName = entity?.Name;
        }
        if (targetEntityName is null)
            return new ModuleFailure(FailureKind.Argument,
                $"Contract operation '{info.Endpoint.Name}' has no producer entity to dispatch to.", null, null);
        var entityType = producer.Domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, targetEntityName, StringComparison.Ordinal));
        if (entityType is null)
            return new ModuleFailure(FailureKind.Argument,
                $"Producer entity '{targetEntityName}' for operation '{info.Endpoint.Name}' was not found.", null, null);
        if (!producer.HasExecutor)
            return new ModuleFailure(FailureKind.Argument,
                $"Producer domain '{producer.Domain.Name}' has no instances for operation '{info.Endpoint.Name}'.",
                $"{targetEntityName}.{info.ProducerAction.Name}", null);
        var target = ResolveProducerTarget(producer, entityType, mapped);
        if (target is null)
            return new ModuleFailure(FailureKind.Argument,
                $"No '{entityType.Name}' instance in domain '{producer.Domain.Name}' can receive operation '{info.Endpoint.Name}'.",
                $"{targetEntityName}.{info.ProducerAction.Name}", null);
        var producerArgs = new Dictionary<string, object?>(StringComparer.Ordinal) {
            [info.ProducerParameterName] = mapped,
        };
        var stageBefore = StageOf(producer.Domain, target);
        var outcome = RunLocalAction(producer, target, info.ProducerAction.Name, producerArgs);
        if (!outcome.Succeeded)
            return outcome.Failure ?? new ModuleFailure(FailureKind.Constraint,
                outcome.Error ?? "Producer operation failed.", $"{targetEntityName}.{info.ProducerAction.Name}", null);
        producer.Revision++;
        producerEvents = ObserveEvents(producer, target, info.ProducerAction.Name, producerArgs, stageBefore);
        return null;
    }

    private static ModuleInstance? ResolveProducerTarget(
        DomainState producer, Entity entityType, object? payload) {
        var instances = producer.Executor.Instances
            .Where(instance => string.Equals(instance.EntityName, entityType.Name, StringComparison.Ordinal))
            .ToList();
        if (instances.Count == 0)
            return null;
        IEnumerable<KeyValuePair<string, object?>>? payloadFields = payload switch {
            IReadOnlyDictionary<string, object?> readOnly => readOnly,
            IDictionary<string, object?> mutable => mutable,
            _ => null,
        };
        if (entityType.KeyProperties.Count > 0 && payloadFields is not null) {
            var carriesWholeKey = entityType.KeyProperties.All(key =>
                TryGetIgnoreCase(payloadFields, key, out _));
            if (carriesWholeKey) {
                var match = instances.FirstOrDefault(instance =>
                    entityType.KeyProperties.All(key =>
                        TryGetIgnoreCase(payloadFields, key, out var expected)
                        && TryGetIgnoreCase(instance.Bag, key, out var actual)
                        && string.Equals(Convert.ToString(expected, CultureInfo.InvariantCulture),
                            Convert.ToString(actual, CultureInfo.InvariantCulture), StringComparison.Ordinal)));
                return match;
            }
        }
        return instances.Count == 1 ? instances[0] : null;
    }

    private static object? MapPayload(object? payload, IReadOnlyDictionary<string, string> fieldMap) {
        if (fieldMap.Count == 0)
            return payload;
        if (payload is not IReadOnlyDictionary<string, object?> source)
            return payload;
        var mapped = new Dictionary<string, object?>(source, StringComparer.Ordinal);
        foreach (var (local, remote) in fieldMap) {
            if (mapped.Remove(local, out var value))
                mapped[remote] = value;
        }
        return mapped;
    }

    private IReadOnlyList<WorkspaceOutboxEvent> ObserveEvents(
        DomainState producer,
        ModuleInstance target,
        string actionName,
        IReadOnlyDictionary<string, object?> args,
        string? stageBefore) {
        if (producer.Domain.ContractEvents.Count == 0)
            return [];
        var events = new List<WorkspaceOutboxEvent>();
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
            var revision = producer.Revision;
            var idempotencyKey =
                $"{producer.Id}:{declaration.Name}:{target.EntityName}:{key}:{revision.ToString(CultureInfo.InvariantCulture)}";
            events.Add(new WorkspaceOutboxEvent(
                "",
                producer.Id,
                declaration.Name,
                declaration.PayloadTypeName,
                payload,
                idempotencyKey,
                target.EntityName,
                declaration.ObservableName,
                0));
        }
        return events;
    }

    private IReadOnlyList<WorkspaceOutboxEvent> EnqueueEvents(IEnumerable<WorkspaceOutboxEvent> events) {
        var enqueued = new List<WorkspaceOutboxEvent>();
        foreach (var candidate in events) {
            var eventRecord = candidate with {
                EventId = $"{candidate.IdempotencyKey}#{++_eventSequence}",
                Sequence = ++_sequence,
            };
            _outbox.Enqueue(eventRecord);
            _recorded.Add(eventRecord);
            enqueued.Add(eventRecord);
        }
        return enqueued;
    }

    private static string ProducerKey(Domain domain, ModuleInstance target, DomainState state) {
        var entity = domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, target.EntityName, StringComparison.Ordinal));
        if (entity is { KeyProperties.Count: > 0 }) {
            var values = entity.KeyProperties
                .Select(key => target.Bag.TryGetValue(key, out var value)
                    ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
                    : "")
                .ToArray();
            if (values.All(value => value.Length > 0))
                return string.Join(",", values);
        }
        return state.CreatedInstances.TryGetValue(target.Id, out var ordinal)
            ? ordinal.ToString(CultureInfo.InvariantCulture)
            : target.Id;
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

    private static object? LookupArgument(IReadOnlyDictionary<string, object?> args, string name) =>
        TryGetIgnoreCase(args, name, out var value) ? value : null;

    private static object? FindSoleParameterValue(IReadOnlyDictionary<string, object?> args) =>
        args.Count == 1 ? args.Values.First() : args;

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

    private IEnumerable<WorkspaceDeliveryTrace> Deliver(WorkspaceOutboxEvent outboxEvent) {
        foreach (var consumer in _domains) {
            if (string.Equals(consumer.Id, outboxEvent.ProducerDomain, StringComparison.Ordinal))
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
                if (!string.Equals(sourceId, outboxEvent.ProducerDomain, StringComparison.Ordinal)
                    && !string.Equals(contract.SourceIdentifier, outboxEvent.ProducerDomain, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.Equals(endpoint.Name, outboxEvent.EventName, StringComparison.Ordinal))
                    continue;
                var owner = FindActionOwner(consumer.Domain, binding.ActionName);
                if (owner is null) {
                    yield return DeliveryFailure(outboxEvent, consumer, binding, ownerName: null, instanceId: null,
                        new ModuleFailure(FailureKind.Argument,
                            $"Consumer action '{binding.ActionName}' was not found in domain '{consumer.Domain.Name}'.",
                            $"{consumer.Domain.Name}.{binding.ActionName}", null));
                    continue;
                }
                if (!consumer.HasExecutor) {
                    yield return DeliveryFailure(outboxEvent, consumer, binding, owner.Name, instanceId: null,
                        new ModuleFailure(FailureKind.Argument,
                            $"Consumer domain '{consumer.Domain.Name}' has no instance of '{owner.Name}' to handle event '{outboxEvent.EventName}'.",
                            $"{owner.Name}.{binding.ActionName}", null));
                    continue;
                }
                var targets = consumer.Executor.Instances
                    .Where(instance => string.Equals(instance.EntityName, owner.Name, StringComparison.Ordinal))
                    .ToList();
                if (targets.Count == 0) {
                    yield return DeliveryFailure(outboxEvent, consumer, binding, owner.Name, instanceId: null,
                        new ModuleFailure(FailureKind.Argument,
                            $"Consumer domain '{consumer.Domain.Name}' has no instance of '{owner.Name}' to handle event '{outboxEvent.EventName}'.",
                            $"{owner.Name}.{binding.ActionName}", null));
                    continue;
                }
                var eventFieldMap = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var map in binding.FieldMaps)
                    eventFieldMap[map.RemoteFieldName] = map.LocalFieldName;
                var deliveredPayload = eventFieldMap.Count == 0
                    ? new Dictionary<string, object?>(outboxEvent.Payload, StringComparer.Ordinal)
                    : MapPayload(outboxEvent.Payload, eventFieldMap) as IReadOnlyDictionary<string, object?>
                        ?? new Dictionary<string, object?>(outboxEvent.Payload, StringComparer.Ordinal);
                foreach (var target in targets) {
                    var handlerArgs = new Dictionary<string, object?>(StringComparer.Ordinal) {
                        [binding.LocalParameterName] = new Dictionary<string, object?>(deliveredPayload, StringComparer.Ordinal),
                    };
                    var step = InvokeCore(consumer, target.Id, binding.ActionName, handlerArgs, triggerEvents: true);
                    if (step.Succeeded) {
                        yield return new WorkspaceDeliveryTrace(
                            outboxEvent.EventId, outboxEvent.ProducerDomain, outboxEvent.EventName,
                            consumer.Id, binding.Name, binding.ActionName, target.Id, true, null, step.Message);
                    }
                    else {
                        yield return DeliveryFailure(outboxEvent, consumer, binding, target.EntityName, target.Id,
                            step.Failure ?? new ModuleFailure(FailureKind.Constraint, step.Message ?? "Handler failed.", null, null));
                    }
                }
            }
        }
    }

    private static WorkspaceDeliveryTrace DeliveryFailure(
        WorkspaceOutboxEvent outboxEvent,
        DomainState consumer,
        ContractBinding binding,
        string? ownerName,
        string? instanceId,
        ModuleFailure failure) =>
        new(outboxEvent.EventId, outboxEvent.ProducerDomain, outboxEvent.EventName,
            consumer.Id, binding.Name, binding.ActionName, instanceId, false, failure, failure.Message);

    private static Entity? FindActionOwner(Domain domain, string actionName) {
        foreach (var entity in domain.Types.OfType<Entity>()) {
            if (entity.Actions.Any(action => string.Equals(action.Name, actionName, StringComparison.Ordinal))
                || entity.Stages.Any(stage => stage.Actions.Any(action =>
                    string.Equals(action.Name, actionName, StringComparison.Ordinal))))
                return entity;
        }
        return null;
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
        public long CreatedCount { get; set; }

        public void Reset() {
            Revision = 0;
            CreatedInstances.Clear();
            CreatedCount = 0;
            _executor = null;
        }
    }
}
