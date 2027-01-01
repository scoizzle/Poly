using System.Diagnostics;

using Poly.AbstractSyntax;
using Poly.Diagnostics;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Runtime.Support;
using Poly.Interpretation;
using Poly.Interpretation.Analysis;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Vm;
using Poly.Introspection;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Runtime;

/// <summary>
/// Host seam that runs the lowered operation module on dictionary instances, with no
/// scratch-bind instance wrapper and no instance store. The
/// instance <i>is</i> the module's dictionary; the executor only tracks which bag
/// belongs to which entity and id. Meaning stays in the module: Create, actions and
/// policies are the bodies <see cref="RuntimeAnalysisCache"/> cached at lowering.
/// The executor adds what a host owns: argument coercion, a session storage port,
/// snapshot/rollback around every operation, discovery of
/// children an action created, and link/unlink over the relationship fields.
/// Bind the domain with <see cref="RuntimeAnalysisCache.GetOrLower(Domain, DomainSession, CleanAnalysis)"/>
/// (the lowering session that carries the storage library) before constructing.
/// </summary>
public sealed partial class ModuleInstanceExecutor {
    private readonly object _gate = new();
    private readonly Domain _domain;
    private readonly IActorResolver _actorResolver;
    private Principal? _principal;
    private readonly ITypeSystem _moduleTypeSystem;
    private readonly AnalysisResult _analysis;
    private IReadOnlyList<TypeDefinitionNode> _module;
    private Dictionary<TypeDefinitionNode, string> _moduleEntities = null!;
    private IReadOnlyList<ITypeSource> _types;
    private AstTypeRegistry _declarations;
    private readonly VmStaticScope _staticScope = new();
    private readonly VmTraceOptions _traceOptions;
    private readonly ModuleStoragePort _port;
    private readonly Dictionary<string, ModuleInstance> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<object, ModuleInstance> _byBag = new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
    private readonly List<ModuleInstance> _order = [];
    private readonly Dictionary<(string Entity, string Name), CompiledBody> _compiled = new();
    private int _compiles;

    /// <summary>
    /// The tree a parameterised method's body binds to, per lowered method node. Binding builds a
    /// fresh tree, and <see cref="Compile"/> hits its cache on the body reference: binding per call
    /// made every parameterised invoke re-analyze and re-compile (#793). A re-lowered module hands
    /// out new method nodes, so this drops with the compile cache.
    /// </summary>
    private readonly Dictionary<MethodDefinitionNode, MethodDefinitionNode> _bound =
        new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
    private readonly List<IDictionary<string, object?>> _born = [];
    private Poly.Interpretation.Vm.VmManagedObjectHeap? _activeHeap;

    private sealed record CompiledBody(Node Body, VmProgram Program, IReadOnlyList<Parameter> Parameters);

    /// <summary>The compiled body, or the compile refusal. One case per refusal kind, so a new kind
    /// breaks every switch here at compile time.</summary>
    private union CompileOutcome(CompiledBody, InvokeChainTooDeep, StackBudgetSpent, CompileRejected);

    /// <summary>The value a run produced, or the compile refusal that stopped it. A run's value may be
    /// <see langword="null"/>, so success is its own case rather than a nullable payload.</summary>
    private union RunOutcome(Ran, InvokeChainTooDeep, StackBudgetSpent, CompileRejected);

    private sealed record Ran(object? Value);

    /// <summary>
    /// Slots the simulator's value stack starts with. A live VM frame caches its backing array, so a legal invoke
    /// chain's frames have to fit before execution rather than grow the array under the frames already running.
    /// One link costs about seven slots, so this carries a chain of roughly five hundred and eighty actions —
    /// seventeen times the 34 links #1115 reported. The depth guard refuses a chain past the buffer with the
    /// typed failure, and never aborts the process.
    /// </summary>
    private const int SimulatorValueStackSlots = 4096;

    public ModuleInstanceExecutor(Domain domain) : this(domain, new VmTraceOptions(), OrdinalKeyActorResolver.Instance) { }

    /// <summary>
    /// Creates an executor with a host-supplied actor resolver (#1504 D3); the default is
    /// <see cref="OrdinalKeyActorResolver"/>.
    /// </summary>
    public ModuleInstanceExecutor(Domain domain, IActorResolver actorResolver)
        : this(domain, new VmTraceOptions(), actorResolver) { }

    /// <summary>
    /// Creates an executor with explicit trace options for every VM execution it runs.
    /// Structure-only by default; <see cref="VmTraceOptions.IncludeValues"/> opts this
    /// host in to raw trace values and messages.
    /// </summary>
    internal ModuleInstanceExecutor(Domain domain, VmTraceOptions traceOptions)
        : this(domain, traceOptions, OrdinalKeyActorResolver.Instance) { }

    internal ModuleInstanceExecutor(Domain domain, VmTraceOptions traceOptions, IActorResolver actorResolver) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(traceOptions);
        ArgumentNullException.ThrowIfNull(actorResolver);
        using var span = PolyTracing.Start("simulate.executor");
        span?.SetTag("domain", domain.Name);
        try {
            _domain = domain;
            _traceOptions = traceOptions;
            _actorResolver = actorResolver;
            _module = [.. RuntimeAnalysisCache.GetOrLower(domain).Select(BindParameterBodies)];
            span?.SetTag("module.types", _module.Count);
            _moduleEntities = MapModuleEntities(_module);
            _analysis = RuntimeAnalysisCache.Analysis(domain);
            _moduleTypeSystem = RuntimeAnalysisCache.Session(domain).ModuleTypeSystem;
            (_types, _declarations) = BuildTypes(_module, _moduleTypeSystem);
            _port = new ModuleStoragePort(_staticScope, _moduleTypeSystem, _declarations, _traceOptions) {
                LiveKeyExists = LiveUniqueKeyExists,
            };
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private static Activity? BeginOperationTrace(string kind, string entity, string method) {
        if (!VmTracer.Source.HasListeners())
            return null;
        var activity = VmTracer.Source.StartActivity($"module.{kind}", ActivityKind.Internal);
        if (activity is null)
            return null;
        if (!activity.IsAllDataRequested) {
            activity.Dispose();
            return null;
        }
        activity.SetTag("kind", kind);
        activity.SetTag("entity", entity);
        activity.SetTag("method", method);
        activity.SetTag("element.path", $"{entity}.{method}");
        return activity;
    }

    private ModuleOutcome TracedOperation(
        string kind, string entity, string method, Func<ModuleOutcome> operation,
        bool constraintThrows = false, bool keepConstraintMutations = false,
        ModuleInstance? affected = null) {
        var trace = BeginOperationTrace(kind, entity, method);
        try {
            var outcome = Transact(operation, constraintThrows, keepConstraintMutations, affected);
            FinishOperationTrace(trace, outcome);
            return outcome;
        }
        catch (Exception ex) {
            FailOperationTrace(trace, ex);
            throw;
        }
        finally {
            trace?.Dispose();
        }
    }

    private void FinishOperationTrace(Activity? activity, ModuleOutcome outcome) {
        if (activity is null)
            return;
        var includeValues = _traceOptions.IncludeValues;
        if (!outcome.Succeeded && outcome.Failure is { } failure) {
            activity.SetTag("outcome", "failure");
            if (includeValues)
                activity.SetStatus(ActivityStatusCode.Error, failure.Message);
            else
                activity.SetStatus(ActivityStatusCode.Error);
            var tags = new ActivityTagsCollection {
                ["failure.kind"] = failure.Kind.ToString(),
                ["failure.path"] = failure.ElementPath ?? "",
                ["failure.guard"] = failure.Guard ?? "",
                ["failure.code"] = failure.Code,
            };
            if (includeValues)
                tags["failure.message"] = failure.Message;
            activity.AddEvent(new ActivityEvent("failure", tags: tags));
        }
        else {
            activity.SetTag("outcome", "ok");
        }
    }

    private void FailOperationTrace(Activity? activity, Exception exception) {
        if (activity is null)
            return;
        activity.SetTag("outcome", "exception");
        VmTracer.RecordException(activity, exception, _traceOptions);
    }

    private static (IReadOnlyList<ITypeSource> Sources, AstTypeRegistry Declarations) BuildTypes(
        IReadOnlyList<TypeDefinitionNode> module, ITypeSystem typeSystem) {
        using var span = PolyTracing.Start("simulate.analyze");
        span?.SetTag("module.types", module.Count);
        try {
            // The module and the single-source support scaffold are one compilation unit with the
            // Poly.Runtime using, so a module's short DomainResult/DomainFailure/IStoragePort names
            // bind the support nodes.
            var unit = new CompilationUnitNode(
                ["Poly.Runtime"], null, [.. module, .. RuntimeSupport.Types], null);
            var analysis = Interpreter.Analyze(unit, typeSystem);
            var declarations = analysis.TypeSystem.Sources
                .OfType<AstTypeRegistry>()
                .FirstOrDefault()
                ?? throw new InvalidOperationException("the module's declarations were not registered");
            return ([declarations], declarations);
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    /// <summary>
    /// Swaps each parameterised method's name-only <see cref="Parameter"/> uses for the
    /// declared, typed ones. The bound body is both the type definition's body and the
    /// root the VM runs, so one analysis sees one set of nodes. A body the binder cannot
    /// rewrite stays as lowered and fails closed when it is run.
    /// </summary>
    private static TypeDefinitionNode BindParameterBodies(TypeDefinitionNode type) {
        if (type.Methods is null)
            return type;
        var methods = new List<MethodDefinitionNode>(type.Methods.Count);
        foreach (var method in type.Methods) {
            if (method.Body is null || (method.Parameters?.Count ?? 0) == 0) {
                methods.Add(method);
                continue;
            }
            switch (ModuleMethodBinding.TryBindTypedParameters(type.Name, method)) {
                case ModuleParametersBound parameters:
                    methods.Add(method with { Body = parameters.Tree });
                    break;
                case ModuleParametersUnbound:
                    // A body the binder cannot rewrite stays as lowered and fails closed when it is run.
                    methods.Add(method);
                    break;
            }
        }
        return type with { Methods = methods };
    }

    /// <summary>The executor's journaled session storage port.</summary>
    internal ModuleStoragePort Port => _port;

    /// <summary>
    /// The principal supplied to the operation currently running on this executor, or null.
    /// Host entry points set it for the duration of one operation and restore the previous
    /// value, so nested module calls see the same principal without ambient static state.
    /// </summary>
    internal Principal? CurrentPrincipal => _principal;

    /// <summary>Runs <paramref name="run"/> with <paramref name="principal"/> as the operation principal.</summary>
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

    /// <summary>
    /// Resolves a principal to one registered actor instance of <paramref name="actorEntityName"/>
    /// (#1504 D3): ordinal equality on the actor's <c>PrincipalKeyProperty</c>; zero or more than
    /// one match fails closed. A null principal never resolves an actor. When
    /// <paramref name="principal"/> is omitted the operation's current principal is used.
    /// </summary>
    public ActorResolution ResolveActor(string actorEntityName, Principal? principal = null) {
        ArgumentException.ThrowIfNullOrEmpty(actorEntityName);
        lock (_gate) {
            var entity = _domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                string.Equals(candidate.Name, actorEntityName, StringComparison.Ordinal))
                ?? throw new ArgumentException($"Entity '{actorEntityName}' not found in domain '{_domain.Name}'.", nameof(actorEntityName));
            if (entity.Actor is not { } actor)
                throw new ArgumentException($"Entity '{actorEntityName}' is not an actor.", nameof(actorEntityName));
            var effective = principal ?? _principal;
            if (effective is null)
                return ActorResolution.NoPrincipal;
            // Principal-only actors have no stored row: identity comes from the principal itself,
            // never from scanning registered instances (#1504 D3).
            var mode = _analysis.GetMetadata<EntityStructureMetadata>(entity)?.ActorStorage
                ?? actor.ClassifyStorage(entity, ActorMetadata.IsReferencedAsEntity(entity, _domain));
            if (mode == ActorStorageMode.PrincipalOnly)
                return ActorResolution.Missing;
            var candidates = _order
                .Where(instance => string.Equals(instance.EntityName, entity.Name, StringComparison.Ordinal))
                .ToList();
            return _actorResolver.Resolve(new ActorResolutionRequest(
                effective,
                entity.Name,
                actor.PrincipalKeyProperty,
                actor.ClaimProperties,
                candidates));
        }
    }

    /// <summary>
    /// The VM-side value of a contributed <c>principal</c> parameter: a bag tagged with the
    /// declared <c>Poly.Runtime.Principal</c> type, or null when this operation has no principal.
    /// </summary>
    private object? PrincipalArgument() {
        if (_principal is not { } principal)
            return null;
        if (_declarations.GetTypeDefinition(RuntimeSupport.Type("Principal")) is not AstTypeDefinition type)
            throw new InvalidOperationException("The support scaffold declares no Poly.Runtime.Principal type.");
        return SyntaxBagTypes.CreateBag(type, new Dictionary<string, object?>(StringComparer.Ordinal) {
            ["Id"] = principal.Id,
            ["Roles"] = principal.Roles,
            ["Claims"] = principal.Claims,
        });
    }

    /// <summary>A supplied storage-port argument is honoured only when this host can dispatch
    /// it: the executor's own <see cref="IPort"/>, or a Syntax bag tagged as implementing
    /// <c>Poly.Runtime.IStoragePort</c>. Anything else falls back to the session port.</summary>
    private bool IsRecognizedStoragePort(object? value) {
        if (value is IPort)
            return true;
        return value is IDictionary<string, object?> bag && SyntaxBagTypes.IsStoragePort(bag);
    }

    /// <summary>
    /// The body this executor compiled for a module method, or null when it has not run
    /// that method. Lets a test hold the executed tree against the lowered artifact.
    /// </summary>
    internal Node? CompiledBodyFor(string entityName, string methodName) {
        lock (_gate)
            return _compiled.TryGetValue((entityName, methodName), out var compiled) ? compiled.Body : null;
    }

    /// <summary>
    /// The non-authored seam parameters of one lowered action method (threaded cross-domain
    /// access ports, event handlers, and the storage port), in declaration order. A host uses this
    /// to supply the parameter objects a caller action's body invokes.
    /// </summary>
    public IReadOnlyList<Parameter> ExtraParameters(string entityName, string actionName) {
        ArgumentException.ThrowIfNullOrEmpty(entityName);
        ArgumentException.ThrowIfNullOrEmpty(actionName);
        lock (_gate) {
            var method = FindMethod(entityName, actionName, isStatic: false);
            if (method?.Parameters is not { Count: > 0 } parameters)
                return [];
            var entity = _domain.Types.OfType<Entity>()
                .FirstOrDefault(candidate => string.Equals(candidate.Name, entityName, StringComparison.Ordinal));
            if (entity is null)
                return [];
            var authored = new HashSet<string>(StringComparer.Ordinal);
            foreach (var action in entity.Actions)
                if (string.Equals(action.Name, actionName, StringComparison.Ordinal))
                    foreach (var parameter in action.Parameters)
                        authored.Add(parameter.Name);
            foreach (var stage in entity.Stages)
                foreach (var action in stage.Actions)
                    if (string.Equals(action.Name, actionName, StringComparison.Ordinal))
                        foreach (var parameter in action.Parameters)
                            authored.Add(parameter.Name);
            return [.. parameters.Where(parameter => !authored.Contains(parameter.Name))];
        }
    }

    /// <summary>
    /// How many method bodies this executor has analyzed and compiled. Lets a test hold the
    /// per-(entity, action) cache to one compile without timing the invoke.
    /// </summary>
    internal int CompileCount {
        get { lock (_gate) return _compiles; }
    }

    /// <summary>
    /// Clears every registered instance, its bag and the storage-port keys this executor reserved,
    /// while keeping the lowered module analysis, bound parameter bodies, compiled action bodies and
    /// the VM static scope so the next simulation run does not lower, analyze or compile them again.
    /// </summary>
    public void Reset() {
        lock (_gate) {
            _port.Reset();
            _byId.Clear();
            _byBag.Clear();
            _order.Clear();
            _born.Clear();
            _activeHeap = null;
        }
    }

    /// <summary>Opaque snapshot of this executor's registered instances, bags and storage-port journal.</summary>
    public ModuleExecutorSnapshot CaptureSnapshot() {
        lock (_gate) return new ModuleExecutorSnapshot(Capture());
    }

    /// <summary>Restores the state captured by <see cref="CaptureSnapshot"/>: registrations, bag entries, lists and port keys.</summary>
    public void RestoreSnapshot(ModuleExecutorSnapshot snapshot) {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate) Restore((ExecutorState)snapshot.State);
    }

    /// <summary>Registered instances in creation order.</summary>
    public IReadOnlyList<ModuleInstance> Instances {
        get { lock (_gate) return [.. _order]; }
    }

    public bool TryGet(string id, out ModuleInstance? instance) {
        lock (_gate) return _byId.TryGetValue(id, out instance);
    }

    /// <summary>The registered instance whose dictionary is <paramref name="bag"/>, if any.</summary>
    public bool TryFind(object bag, out ModuleInstance? instance) {
        lock (_gate) return _byBag.TryGetValue(bag, out instance);
    }

    /// <summary>
    /// The throwing form of <see cref="TryEvaluatePolicy"/>: a policy whose body raises
    /// <see cref="ConstraintFailureException"/> rethrows it with the same text, as the executor did before the
    /// Try form existed. A test oracle reaches it by name.
    /// </summary>
    public bool EvaluatePolicy(ModuleInstance instance, string policyName, Principal? principal = null) =>
        TryEvaluatePolicy(instance, policyName, principal) switch {
            PolicyEvaluated evaluated => evaluated.Value,
            PolicyRefused refusal => throw new ConstraintFailureException(refusal.Message),
        };

    /// <summary>
    /// Evaluates a named policy: the policy body the lowering cached, run on the
    /// instance's dictionary. Links are read from the bag's relationship fields.
    /// Fail closed when the policy has no cached body, which stays an invariant throw.
    /// A body that raises <see cref="ConstraintFailureException"/> (the module's own refusal) is the
    /// failure state, with that exception's text.
    /// </summary>
    public PolicyEvaluationResult TryEvaluatePolicy(
        ModuleInstance instance, string policyName, Principal? principal = null) {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentException.ThrowIfNullOrEmpty(policyName);
        lock (_gate) {
            RequireRegisteredArgument(instance);
            return WithPrincipal(principal, () => {
                if (!RuntimeAnalysisCache.TryGetPolicyBody(_domain, instance.EntityName, policyName, out var body)
                    || body is null)
                    throw new InvalidOperationException(
                        $"Policy body '{policyName}' is missing on entity '{instance.EntityName}'.");
                if (TryActorPolicyMethod(instance.EntityName, policyName, out var actorMethod)) {
                    var seamArgs = BindSeamArguments(actorMethod.Parameters ?? []);
                    var actorRun = RequireRan(
                        TryRun(instance.EntityName, actorMethod, instance.Bag, seamArgs),
                        $"Policy '{policyName}' has an invoke chain too deep for the simulator to compile or run.");
                    if (actorRun.Value is not IDictionary<string, object?> actorResultBag)
                        throw new InvalidOperationException(
                            $"Policy '{policyName}' on '{instance.EntityName}' did not return a DomainResult.");
                    if (ReadResultFailure(actorResultBag) is { } actorFailure)
                        return new PolicyRefused(actorFailure.Message) {
                            Kind = actorFailure.Kind,
                            Code = actorFailure.Code,
                            ElementPath = actorFailure.ElementPath,
                            Guard = actorFailure.Guard,
                        };
                    return new PolicyEvaluated(ReadResultValue(actorResultBag) is true);
                }
                var outcome = TryCompile(instance.EntityName, $"policy:{policyName}", body, []);
                return outcome switch {
                    CompiledBody compiled => EvaluateCompiled(instance, policyName, compiled),
                    InvokeChainTooDeep refusal =>
                        // LOCAL: a policy compile refusal unwinds to this entry; the caller sees the exception it always did.
                        throw Rethrown(refusal.Exception),
                    StackBudgetSpent refusal => throw Rethrown(refusal.Exception),
                    CompileRejected refusal => throw Rethrown(refusal.Exception),
                };
            });
        }
    }

    private bool TryActorPolicyMethod(string entityName, string policyName, out MethodDefinitionNode method) {
        method = null!;
        var candidate = FindMethod(entityName, DomainModuleLowering.PolicyResultMethodName(policyName), isStatic: false);
        if (candidate?.Parameters is not { Count: > 0 } parameters)
            return false;
        var usesActor = parameters.Any(static parameter =>
            string.Equals(parameter.Name, ActorRuntimeNames.PrincipalParameter, StringComparison.Ordinal)
            || ActorRuntimeNames.TryActorEntity(parameter.Name, out _));
        if (!usesActor)
            return false;
        method = candidate;
        return true;
    }

    private object?[] BindSeamArguments(IReadOnlyList<Parameter> parameters) {
        var args = new object?[parameters.Count];
        for (var i = 0; i < parameters.Count; i++) {
            var parameter = parameters[i];
            if (RuntimeSupport.IsStoragePort(parameter.TypeReference)) {
                args[i] = _port;
                continue;
            }
            if (RuntimeSupport.IsPrincipal(parameter.TypeReference)) {
                args[i] = PrincipalArgument();
                continue;
            }
            if (ActorRuntimeNames.TryActorEntity(parameter.Name, out var actorEntity)) {
                args[i] = ResolveActor(actorEntity).Instance?.Bag;
                continue;
            }
            args[i] = null;
        }
        return args;
    }

    private PolicyEvaluationResult EvaluateCompiled(
        ModuleInstance instance, string policyName, CompiledBody compiled) {
        try {
            using var exec = Interpreter.Execute(compiled.Program, s => {
                s.TraceOptions = _traceOptions;
                s.SetArgs([instance.Bag]);
            });
            var result = exec.Result.GetValue<object>() switch {
                bool b => b,
                long l => l != 0L,
                int i => i != 0,
                null => false,
                var other => throw new InvalidOperationException(
                    $"Policy '{policyName}' produced {other.GetType().Name}, not a boolean.")
            };
            return new PolicyEvaluated(result);
        }
        catch (ConstraintFailureException ex) {
            // BOUNDARY: the module's own body raises this to refuse the policy; report its text.
            return new PolicyRefused(ex.Message);
        }
    }

    /// <summary>Throws <paramref name="exception"/> with its original stack. The return keeps a
    /// <c>throw Rethrown(...)</c> expression's type without changing the thrown exception.</summary>
    private static Exception Rethrown(Exception exception) {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();
        return exception;
    }

    /// <summary>
    /// Host write that enforces <c>unique</c> and declared <c>key(...)</c> before the bag changes.
    /// The module's assign path checks the port itself; a direct write has no body to do it.
    /// </summary>
    public void SetProperty(ModuleInstance instance, string name, object? value) {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentException.ThrowIfNullOrEmpty(name);
        lock (_gate) {
            RequireRegisteredArgument(instance);
            var entity = RequireEntity(instance.EntityName);
            if (!DirectRelationshipFacts.TryGetProperty(_domain, entity, name, _analysis, out var property))
                throw new ArgumentException(
                    $"Property '{name}' does not exist on entity '{instance.EntityName}'.");
            var entityKey = $"{_domain.Name}.{instance.EntityName}";
            if (property.Constraints.Any(c => c is UniqueConstraint)) {
                var text = value is null ? "" : CanonicalKeyText(value);
                if (instance.Bag.TryGetValue(name, out var current)
                    && string.Equals(current is null ? "" : CanonicalKeyText(current), text, StringComparison.Ordinal)) {
                    instance.Bag[name] = value;
                    return;
                }
                if (_port.Exists(entityKey, name, text))
                    throw new InvalidOperationException(
                        $"Unique constraint violated: '{name}' value is already used on another '{instance.EntityName}'.");
            }
            var effectiveProperties = DirectRelationshipFacts.GetProperties(_domain, entity, _analysis);
            if (entity.KeyProperties.Count > 0
                && entity.KeyProperties.All(key => effectiveProperties.Any(p => string.Equals(p.Name, key, StringComparison.Ordinal)))) {
                var keyProps = entity.KeyProperties;
                var oldTexts = new string?[keyProps.Count];
                var newTexts = new string?[keyProps.Count];
                for (var i = 0; i < keyProps.Count; i++) {
                    var keyProp = keyProps[i];
                    if (string.Equals(keyProp, name, StringComparison.Ordinal)) {
                        oldTexts[i] = instance.Bag.TryGetValue(keyProp, out var oldRaw) && oldRaw is not null
                            ? CanonicalKeyText(oldRaw) : null;
                        newTexts[i] = value is not null ? CanonicalKeyText(value) : null;
                    }
                    else {
                        instance.Bag.TryGetValue(keyProp, out var raw);
                        var text = raw is not null ? CanonicalKeyText(raw) : null;
                        oldTexts[i] = text;
                        newTexts[i] = text;
                    }
                }
                if (oldTexts.SequenceEqual(newTexts, StringComparer.Ordinal)) {
                    instance.Bag[name] = value;
                    return;
                }
                if (!newTexts.Any(text => text is null)) {
                    var values = newTexts.Select(static text => text!).ToList();
                    var exists = keyProps.Count == 1
                        ? _port.Exists(entityKey, keyProps[0], values[0])
                        : _port.ExistsKey(entityKey, keyProps, values);
                    if (exists)
                        throw new InvalidOperationException(
                            $"Unique constraint violated: '{string.Join(", ", keyProps)}' value is already used on another '{instance.EntityName}'.");
                }
            }
            instance.Bag[name] = value;
        }
    }

    // ── transactions ──────────────────────────────────────────────────────────

    private sealed class HostException(ModuleFailure failure, ModuleDepthStop? depthStop = null)
        : Exception(failure.Message) {
        public ModuleFailure Failure { get; } = failure;
        public ModuleDepthStop? DepthStop { get; } = depthStop;
    }

    /// <summary>A host-input refusal: typed <see cref="FailureKind.Argument"/> with the domain
    /// element path where one exists, or null when no domain element describes the refusal.</summary>
    private static HostException HostArgument(string message, string? elementPath = null) =>
        new(new ModuleFailure(FailureKind.Argument, message, elementPath, Guard: null));

    /// <summary>A depth-stop refusal keeps its existing <see cref="FailureKind.Constraint"/> kind
    /// and carries the <see cref="ModuleDepthStop"/> fact.</summary>
    private static HostException HostDepthStop(string message, ModuleDepthStop depthStop) =>
        new(new ModuleFailure(FailureKind.Constraint, message, ElementPath: null, Guard: null), depthStop);

    /// <param name="constraintThrows">
    /// Void contexts throw <see cref="ConstraintFailureException"/> instead of returning
    /// a failed <see cref="Poly.Runtime.DomainResult"/>. Create rolls the partial factory back and
    /// rethrows. Invoke from a subscription keeps the transition that fired it.
    /// </param>
    /// <summary>
    /// The first unique-column or declared-key duplicate across the executor's registered
    /// instances, or null. Runs at the end of a successful unit of work so duplicates made in
    /// the same unit and against existing rows fail with the same typed Unique failure the
    /// database index maps to; a failure restores the whole transaction state.
    /// </summary>
    private ModuleFailure? UniqueFailure(ExecutorState state, ModuleInstance? affected = null) {
        var affectedNames = new HashSet<string>(StringComparer.Ordinal);
        for (var i = state.Registered; i < _order.Count; i++)
            affectedNames.Add(_order[i].EntityName);
        if (affected is not null && IsRegistered(affected))
            affectedNames.Add(affected.EntityName);
        if (affectedNames.Count == 0)
            return null;
        foreach (var entityName in affectedNames.OrderBy(name => name, StringComparer.Ordinal)) {
            var entity = RequireEntity(entityName);
            var effectiveProperties = DirectRelationshipFacts.GetProperties(_domain, entity, _analysis);
            var instances = new List<ModuleInstance>();
            foreach (var instance in _order)
                if (string.Equals(instance.EntityName, entity.Name, StringComparison.Ordinal))
                    instances.Add(instance);
            foreach (var property in effectiveProperties) {
                if (!property.Constraints.Any(static c => c is UniqueConstraint))
                    continue;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var instance in instances) {
                    if (!instance.Bag.TryGetValue(property.Name, out var raw) || raw is null)
                        continue;
                    var text = CanonicalKeyText(raw);
                    if (seen.Add(text))
                        continue;
                    var uniquePath = $"{entity.Name}.{property.Name}";
                    return new ModuleFailure(
                        FailureKind.Unique,
                        $"Unique constraint violated: '{property.Name}' value is already used on another '{entity.Name}'.",
                        uniquePath,
                        Guard: null) {
                        Code = FailureCodes.At(_domain.Name, uniquePath, FailureKind.Unique),
                    };
                }
            }
            if (entity.KeyProperties.Count == 0
                || !entity.KeyProperties.All(key => effectiveProperties.Any(p => string.Equals(p.Name, key, StringComparison.Ordinal))))
                continue;
            var keyProps = entity.KeyProperties;
            if (keyProps.Count == 1 && effectiveProperties.Any(p =>
                    string.Equals(p.Name, keyProps[0], StringComparison.Ordinal)
                    && p.Constraints.Any(static c => c is UniqueConstraint)))
                continue;
            var keySeen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var instance in instances) {
                if (!keyProps.All(key => instance.Bag.TryGetValue(key, out var raw) && raw is not null))
                    continue;
                var values = new List<string>(keyProps.Count);
                foreach (var key in keyProps)
                    values.Add(CanonicalKeyText(instance.Bag[key]!));
                var canonical = string.Join("\u0001", values);
                if (keySeen.Add(canonical))
                    continue;
                var names = string.Join(", ", keyProps);
                var path = keyProps.Count == 1 ? $"{entity.Name}.{keyProps[0]}" : entity.Name;
                return new ModuleFailure(
                    FailureKind.Unique,
                    $"Unique constraint violated: '{names}' value is already used on another '{entity.Name}'.",
                    path,
                    Guard: null) {
                    Code = FailureCodes.At(_domain.Name, path, FailureKind.Unique),
                };
            }
        }
        return null;
    }

    private ModuleOutcome Transact(
        Func<ModuleOutcome> operation, bool constraintThrows = false, bool keepConstraintMutations = false,
        ModuleInstance? affected = null) {
        var state = Capture();
        try {
            var outcome = operation();
            if (!outcome.Succeeded) {
                Restore(state);
                return outcome;
            }
            // Commit-time uniqueness: the database unique index is the authority in generated
            // hosts; the simulator enforces the same unique columns and declared keys over the
            // affected entity types (new rows plus the action target) against the whole unit.
            if (UniqueFailure(state, affected) is { } uniqueness) {
                Restore(state);
                return ModuleOutcome.Fail(uniqueness);
            }
            return outcome;
        }
        catch (HostException ex) {
            // LOCAL: a host-call failure unwinds inside this executor to its transaction entry, which turns
            // it into a ModuleOutcome; it never crosses the public API.
            Restore(state);
            return ModuleOutcome.Fail(ex.Failure) with { DepthStop = ex.DepthStop };
        }
        catch (ConstraintFailureException) when (constraintThrows) {
            if (!keepConstraintMutations)
                Restore(state);
            throw;
        }
        catch (ConstraintFailureException ex) {
            Restore(state);
            return ModuleOutcome.Fail(ex.Message);
        }
        catch {
            Restore(state);
            throw;
        }
    }

    // ── registration and created-child detection ─────────────────────────────

    private ModuleInstance Register(string entityName, IDictionary<string, object?> bag) {
        var instance = new ModuleInstance(Guid.NewGuid().ToString("N"), entityName, bag);
        _byId[instance.Id] = instance;
        _byBag[bag] = instance;
        _order.Add(instance);
        return instance;
    }

    private bool IsRegistered(ModuleInstance instance) =>
        _byId.TryGetValue(instance.Id, out var known) && ReferenceEquals(known.Bag, instance.Bag);

    /// <summary>Transaction-operation registration check: a refusal becomes a typed Argument outcome.</summary>
    private void RequireRegisteredInTransaction(ModuleInstance instance) {
        if (!IsRegistered(instance))
            throw HostArgument($"Instance '{instance.Id}' is not registered with this executor.");
    }

    /// <summary>Public-host registration check: a foreign instance is a caller argument error.</summary>
    private void RequireRegisteredArgument(ModuleInstance instance) {
        if (!IsRegistered(instance))
            throw new ArgumentException(
                $"Instance '{instance.Id}' is not registered with this executor.", nameof(instance));
    }

    /// <summary>
    /// Diffs the relationship fields against the registered set: any dictionary a
    /// relationship field holds that no instance owns yet was created by the module
    /// (create-in, nested create). Registers it, then looks inside it in turn.
    /// </summary>
    private List<ModuleInstance> AdoptCreatedChildren() {
        var adopted = new List<ModuleInstance>();
        for (var i = 0; i < _order.Count; i++) {
            var owner = _order[i];
            foreach (var contract in ContractsFrom(owner.EntityName)) {
                foreach (var item in ReadLinked(owner.Bag, contract)) {
                    if (item is not IDictionary<string, object?> bag || _byBag.ContainsKey(bag))
                        continue;
                    adopted.Add(Register(contract.TargetEntityName, bag));
                }
            }
        }
        foreach (var bag in _born) {
            if (_byBag.ContainsKey(bag))
                continue;
            if (EntityNameOf(bag) is not { } entityName)
                continue;
            adopted.Add(Register(entityName, bag));
        }
        return adopted;
    }

    private Dictionary<TypeDefinitionNode, string> MapModuleEntities(IReadOnlyList<TypeDefinitionNode> module) {
        var byNode = new Dictionary<TypeDefinitionNode, string>(
            System.Collections.Generic.ReferenceEqualityComparer.Instance);
        foreach (var entity in _domain.Types.OfType<Entity>()) {
            var node = module.FirstOrDefault(t => string.Equals(t.Name, entity.Name, StringComparison.Ordinal));
            if (node is not null)
                byNode[node] = entity.Name;
        }
        return byNode;
    }

    /// <summary>
    /// The module entity a newly allocated bag belongs to, decided only by the bag's recorded
    /// Syntax type. Support bags (<c>DomainResult</c>, <c>DomainFailure</c>, <c>CreatedInstance</c>,
    /// and the rest) and untagged host dictionaries fail closed.
    /// </summary>
    private string? EntityNameOf(IDictionary<string, object?> bag) =>
        SyntaxBagTypes.TypeOf(bag) is { } tag
        && _moduleEntities.TryGetValue(tag.Syntax, out var entityName)
            ? entityName
            : null;

    private void CaptureBorn(Poly.Interpretation.Vm.VmManagedObjectHeap heap) {
        for (var i = 1; i < heap.Count; i++) {
            if (heap.Get(i) is IDictionary<string, object?> dict && EntityNameOf(dict) is not null)
                _born.Add(dict);
        }
    }

    /// <summary>
    /// The When handler the module runs is the body cached at lower. A test that
    /// replaces or clears that cache must be what the next invoke executes.
    /// </summary>
    private void SyncSubscriptionBodies() {
        var module = RuntimeAnalysisCache.GetOrLower(_domain);
        var names = HandlerNames();
        if (names.Count == 0)
            return;
        var changed = false;
        foreach (var (info, handlerName) in names) {
            var type = module.FirstOrDefault(t =>
                string.Equals(t.Name, info.SourceEntity.Name, StringComparison.Ordinal));
            if (type?.Methods is not IList<MethodDefinitionNode> methods)
                continue;
            var index = -1;
            for (var i = 0; i < methods.Count; i++) {
                if (string.Equals(methods[i].Name, handlerName, StringComparison.Ordinal)) {
                    index = i;
                    break;
                }
            }
            if (index < 0)
                continue;
            if (!RuntimeAnalysisCache.TryGetSubscriptionBody(
                    _domain, info.Subscription, info.StageName, out var body) || body is null) {
                methods[index] = methods[index] with {
                    Body = new ThrowStatement(new New(
                        new NamedTypeReference("System.InvalidOperationException"),
                        new Constant($"Subscription body is missing on entity '{info.SourceEntity.Name}'.")))
                };
                changed = true;
                continue;
            }
            if (!ReferenceEquals(methods[index].Body, body) && ContainsEntityParameter(body)) {
                // A replaced sentinel assigns through Parameter("entity"). A real
                // handler does not, and must keep the body the module lowered.
                methods[index] = methods[index] with { Body = RewriteEntityParameter(body) };
                changed = true;
            }
        }
        if (!changed)
            return;
        // Nested When calls compile against the type provider, not the cache list.
        // Rebuild so the next action sees the replaced or cleared handler.
        _module = [.. module.Select(BindParameterBodies)];
        _moduleEntities = MapModuleEntities(_module);
        (_types, _declarations) = BuildTypes(_module, _moduleTypeSystem);
        _compiled.Clear();
        _bound.Clear();
    }

    private List<KeyValuePair<DomainModuleLowering.SubscriptionInfo, string>> HandlerNames() {
        var entityLookup = _domain.Types.OfType<Entity>()
            .ToDictionary(e => e.Name, StringComparer.Ordinal);
        var bySubscriber = new Dictionary<string, List<DomainModuleLowering.SubscriptionInfo>>(
            StringComparer.Ordinal);
        foreach (var entity in _domain.Types.OfType<Entity>()) {
            void Collect(SubscriptionDispatchPlanMetadata? plan, string? stageName) {
                if (plan is null)
                    return;
                var list = new List<DomainModuleLowering.SubscriptionInfo>();
                var byTarget = new Dictionary<string, List<DomainModuleLowering.SubscriptionInfo>>(
                    StringComparer.Ordinal);
                DomainModuleLowering.CollectSubscriptionInfo(
                    plan, entity, stageName, entityLookup, list, byTarget);
                if (list.Count == 0)
                    return;
                if (!bySubscriber.TryGetValue(entity.Name, out var existing))
                    bySubscriber[entity.Name] = existing = [];
                existing.AddRange(list);
            }
            var analysis = RuntimeAnalysisCache.Analysis(_domain);
            Collect(analysis.GetMetadata<SubscriptionDispatchPlanMetadata>(entity), null);
            foreach (var stage in entity.Stages)
                Collect(analysis.GetMetadata<SubscriptionDispatchPlanMetadata>(stage), stage.Name);
        }
        if (bySubscriber.Count == 0)
            return [];
        return [.. DomainModuleLowering.BuildHandlerNames(bySubscriber)];
    }

    private static bool ContainsEntityParameter(Node node) {
        if (node is Parameter { Name: "entity" })
            return true;
        foreach (var child in node.Children) {
            if (ContainsEntityParameter(child))
                return true;
        }
        return false;
    }

    private static Node RewriteEntityParameter(Node node) {
        if (node is Parameter { Name: "entity" })
            return new ThisReference();
        return node switch {
            Block b => new Block(b.Nodes.Select(RewriteEntityParameter), b.Variables.Select(RewriteEntityParameter)),
            Assignment a => a with { Destination = RewriteEntityParameter(a.Destination), Value = RewriteEntityParameter(a.Value) },
            Member m => new Member(RewriteEntityParameter(m.Value), m.MemberName),
            _ => node
        };
    }

    // ── module access ─────────────────────────────────────────────────────────

    private Entity RequireEntity(string entityName) =>
        _analysis.TryGetEntity(_domain, entityName, out var entity) && entity is not null
            ? entity
            : throw HostArgument($"Entity '{entityName}' not found in domain '{_domain.Name}'.");

    /// <summary>
    /// The copy the module dispatches (#945): the current stage's own action wins, then the
    /// entity's, as <see cref="DomainAnalysis.FindAction"/> rules and the lowered dispatch
    /// agrees. A name declared only in another stage still names a method, so the module
    /// answers with its stage failure; that representative supplies only the parameter list,
    /// which lowering holds identical across every copy of a name.
    /// </summary>
    private Action? FindAction(ModuleInstance target, string actionName) {
        var entity = RequireEntity(target.EntityName);
        return DomainAnalysis.FindAction(entity, actionName, CurrentStageOf(entity, target))
            ?? DomainAnalysis.FindAnyNamedAction(entity, actionName);
    }

    /// <summary>The bag's stage, or the entity's initial stage while the module has not
    /// written one — the same reading the instance tools present.</summary>
    private static string? CurrentStageOf(Entity entity, ModuleInstance instance) =>
        instance.Bag.TryGetValue("CurrentStage", out var stage) && stage is not null
            ? Convert.ToString(stage, System.Globalization.CultureInfo.InvariantCulture)
            : entity.InitialStage?.Name;

    private MethodDefinitionNode? FindMethod(string entityName, string methodName, bool isStatic) {
        var module = RuntimeAnalysisCache.GetOrLower(_domain);
        foreach (var type in module) {
            if (!string.Equals(type.Name, entityName, StringComparison.Ordinal))
                continue;
            foreach (var method in type.Methods ?? []) {
                if (string.Equals(method.Name, methodName, StringComparison.Ordinal)
                    && method.IsStatic == isStatic)
                    return BindOne(entityName, method);
            }
            break;
        }
        return null;
    }

    private MethodDefinitionNode BindOne(string entityName, MethodDefinitionNode method) {
        if (method.Body is null || (method.Parameters?.Count ?? 0) == 0)
            return method;
        if (_bound.TryGetValue(method, out var bound))
            return bound;
        bound = ModuleMethodBinding.TryBindTypedParameters(entityName, method) switch {
            ModuleParametersBound parameters => method with { Body = parameters.Tree },
            ModuleParametersUnbound => method,
        };
        return _bound[method] = bound;
    }

    /// <summary>
    /// The throwing form of <see cref="TryRun"/>: a compile failure rethrows the rejection it carries, as the executor
    /// did before <see cref="TryRun"/> existed. Kept because the scope-only test oracle reaches it by name
    /// (<c>src/Poly.Tests/TestHelpers/GraphState.cs</c>) until X-10 gives it a real seam.
    /// </summary>
    private object? Run(string entityName, MethodDefinitionNode method, object? self, object?[] args) =>
        TryRun(entityName, method, self, args) switch {
            Ran ran => ran.Value,
            InvokeChainTooDeep refusal => throw Rethrown(refusal.Exception),
            StackBudgetSpent refusal => throw Rethrown(refusal.Exception),
            CompileRejected refusal => throw Rethrown(refusal.Exception),
        };

    private RunOutcome TryRun(
        string entityName, MethodDefinitionNode method, object? self, object?[] args) {
        var body = method.Body
            ?? throw new InvalidOperationException(
                $"Module method '{method.Name}' on '{entityName}' has no body.");
        return TryCompile(entityName, method.Name, body, method.Parameters ?? []) switch {
            CompiledBody compiled => ExecuteCompiled(compiled, self, args),
            InvokeChainTooDeep refusal => refusal,
            StackBudgetSpent refusal => refusal,
            CompileRejected refusal => refusal,
        };
    }

    private RunOutcome ExecuteCompiled(CompiledBody compiled, object? self, object?[] args) {
        var setArgs = new object?[1 + args.Length];
        setArgs[0] = self;
        args.CopyTo(setArgs, 1);
        // A nested VM call recurses on the CLR stack, so an invoke chain's run depth — like its compile depth — is
        // carried by the compiler doors' parse stack: a legal chain of hundreds of actions fits there, and the
        // value stack's depth guard refuses one past the buffer with a typed failure, never an abort (#1115).
        try {
            using var exec = ExecutionStack.RunOnParseStack(
                () => Interpreter.Execute(compiled.Program, s => {
                    s.TraceOptions = _traceOptions;
                    s.SetArgs(setArgs);
                    _activeHeap = s.Heap;
                }, SimulatorValueStackSlots));
            CaptureBorn(exec.State.Heap);
            return new Ran(exec.Result.Value);
        }
        finally {
            _activeHeap = null;
        }
    }

    /// <summary>
    /// Simulator-side unique check used by the module's <c>IStoragePort.Exists</c> and
    /// <c>IStoragePort.ExistsKey</c> guards: a key already present on any registered instance or any
    /// entity bag live on the current VM heap (including a sibling created earlier in the same action,
    /// before the host registers it). The printed app relies on its database unique index instead; the
    /// emitted module no longer records keys.
    /// </summary>
    private bool LiveUniqueKeyExists(string entityName, IReadOnlyList<string> propertyNames, IReadOnlyList<string> values) {
        var entity = _domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, entityName, StringComparison.Ordinal)
            || string.Equals($"{_domain.Name}.{candidate.Name}", entityName, StringComparison.Ordinal));
        if (entity is null)
            return false;
        foreach (var instance in _order) {
            if (string.Equals(instance.EntityName, entity.Name, StringComparison.Ordinal)
                && KeyValuesMatch(instance.Bag, propertyNames, values))
                return true;
        }
        if (_activeHeap is { } heap) {
            var slots = heap.RawSlots;
            var count = Math.Min(heap.Count, slots.Length);
            for (var i = 1; i < count; i++) {
                if (slots[i] is IDictionary<string, object?> bag
                    && string.Equals(EntityNameOf(bag), entity.Name, StringComparison.Ordinal)
                    && KeyValuesMatch(bag, propertyNames, values))
                    return true;
            }
        }
        return false;
    }

    private static bool KeyValuesMatch(
        IDictionary<string, object?> bag, IReadOnlyList<string> propertyNames, IReadOnlyList<string> expected) {
        if (propertyNames.Count == 0 || propertyNames.Count != expected.Count)
            return false;
        for (var i = 0; i < propertyNames.Count; i++) {
            if (!bag.TryGetValue(propertyNames[i], out var raw) || raw is null)
                return false;
            var text = CanonicalKeyText(raw);
            if (!string.Equals(text, expected[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static string CanonicalKeyText(object value) => value switch {
        string s => s,
        DateTime dt => dt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        DateOnly date => date.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        TimeOnly time => time.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        TimeSpan span => span.ToString("c", System.Globalization.CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToBase64String(bytes),
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };

    private CompileOutcome TryCompile(
        string entityName, string name, Node body, IReadOnlyList<Parameter> parameters) {
        if (_compiled.TryGetValue((entityName, name), out var cached) && ReferenceEquals(cached.Body, body))
            return cached;
        using var span = PolyTracing.Start("simulate.compile");
        span?.SetTag("entity", entityName);
        span?.SetTag("method", name);
        try {
            // The ABI emitter compiles an invoked action's body into the caller's frame, so compile depth grows
            // with the length of an invoke chain: 34 legal links aborted the process on a default stack (#1115).
            // The pass runs on the compiler doors' parse stack, as the analysis, lowering and print passes do
            // (ExecutionStack.RunOnParseStack), and the emitter probes what is left so a chain too deep for that
            // stack is a typed failure, never an abort.
            return ExecutionStack.RunOnParseStack(
                () => CompileOnThisThread(entityName, body, parameters)) switch {
                    CompiledBody compiled => CacheCompiled(entityName, name, compiled),
                    InvokeChainTooDeep refusal => refusal,
                    StackBudgetSpent refusal => refusal,
                    CompileRejected refusal => refusal,
                };
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private CompiledBody CacheCompiled(string entityName, string name, CompiledBody compiled) {
        _compiles++;
        _compiled[(entityName, name)] = compiled;
        return compiled;
    }

    /// <summary>
    /// The host failure a compile refusal becomes: a rejection rethrows its own exception unchanged, a spent
    /// stack budget becomes <paramref name="stackBudgetMessage"/> (the action or create context), and a
    /// counted invoke-chain refusal keeps the emitter's message, which names the limit.
    /// </summary>
    private static HostException CompileFailureHost(RunOutcome outcome, string stackBudgetMessage) =>
        outcome switch {
            InvokeChainTooDeep refusal => HostDepthStop(refusal.Message, ModuleDepthStop.InvokeChainTooDeep),
            StackBudgetSpent => HostDepthStop(stackBudgetMessage, ModuleDepthStop.StackBudgetSpent),
            CompileRejected refusal => throw Rethrown(refusal.Exception),
            Ran => throw new InvalidOperationException("A run outcome is not a compile failure."),
        };

    /// <summary>The run's value, or the host failure its compile refusal becomes.</summary>
    private static Ran RequireRan(RunOutcome outcome, string stackBudgetMessage) =>
        outcome switch {
            Ran ran => ran,
            InvokeChainTooDeep refusal => throw CompileFailureHost(refusal, stackBudgetMessage),
            StackBudgetSpent refusal => throw CompileFailureHost(refusal, stackBudgetMessage),
            CompileRejected refusal => throw CompileFailureHost(refusal, stackBudgetMessage),
        };

    private CompileOutcome CompileOnThisThread(
        string entityName, Node body, IReadOnlyList<Parameter> parameters) {
        var entityType = _declarations.GetTypeDefinition(entityName)
            ?? throw new InvalidOperationException(
                $"Type '{entityName}' is missing from the module declarations.");
        var program = Interpreter.TryCompile(
            body, _types, _moduleTypeSystem, ctx => {
                AnnotateThis(ctx, body, entityType);
                if (parameters.Count > 0)
                    BindRootParameterUses(ctx, body, parameters);
            }, parameters, _staticScope, ["Poly.Runtime"]);
        return program switch {
            VmProgram emitted => new CompiledBody(body, emitted, parameters),
            InvokeChainTooDeep refusal => refusal,
            StackBudgetSpent refusal => refusal,
            CompileRejected refusal => refusal,
        };
    }

    /// <summary>
    /// Root-program analysis does not type <c>this</c>; the module body holds a
    /// standalone <see cref="ThisReference"/>. Point it at the module entity type.
    /// </summary>
    private static void AnnotateThis(AnalysisContext ctx, Node node, ITypeDefinition entityType) {
        if (node is ThisReference self)
            ctx.SetResolvedType(self, entityType);
        foreach (var child in node.Children) {
            AnnotateThis(ctx, child, entityType);
        }
    }

    /// <summary>
    /// A root parameter is declared for SetArgs, and the body may hold another
    /// <see cref="Parameter"/> instance of that name. Point the use at the declared one.
    /// </summary>
    private static void BindRootParameterUses(
        AnalysisContext ctx, Node node, IReadOnlyList<Parameter> rootParameters) {
        if (node is Parameter parameter) {
            foreach (var declared in rootParameters) {
                if (ReferenceEquals(declared, parameter))
                    break;
                if (string.Equals(declared.Name, parameter.Name, StringComparison.Ordinal)) {
                    ctx.SetMetadata(parameter, new ParameterBindingMetadata(declared));
                    break;
                }
            }
        }
        foreach (var child in node.Children) {
            BindRootParameterUses(ctx, child, rootParameters);
        }
    }

    private static bool TryValue(
        IReadOnlyDictionary<string, object?> values, string parameterName, out object? value) {
        foreach (var (key, candidate) in values) {
            if (string.Equals(key, parameterName, StringComparison.OrdinalIgnoreCase)) {
                value = candidate;
                return true;
            }
        }
        value = null;
        return false;
    }

    /// <summary>
    /// The create door's one rule for absence: a value not supplied, or supplied as
    /// <c>null</c>, is omitted. Null is always the absence of a value (owner ruling,
    /// 2026-11-13); JSON over HTTP cannot tell the two apart either. An empty string is a value.
    /// </summary>
    private static bool IsOmittedAtCreate(bool supplied, object? raw) => !supplied || raw is null;

    // ── reading the VM's support-result bags ──────────────────────────────────

    /// <summary>The failure a VM <c>Poly.Runtime.DomainResult</c> bag carries, or null on success.</summary>
    internal static ModuleFailure? ReadResultFailure(IDictionary<string, object?> resultBag) =>
        resultBag.TryGetValue("Error", out var error) && error is not null ? ReadFailure(error) : null;

    /// <summary>The value a VM <c>Poly.Runtime.DomainResult&lt;T&gt;</c> bag carries.</summary>
    private static object? ReadResultValue(IDictionary<string, object?> resultBag) =>
        resultBag.TryGetValue("_value", out var value) ? value : null;

    private static ModuleFailure ReadFailure(object error) {
        if (error is not IDictionary<string, object?> failure)
            throw new InvalidOperationException("The VM's DomainFailure is not a dictionary bag.");
        var kindText = failure.TryGetValue("Kind", out var rawKind)
            ? Convert.ToString(rawKind, System.Globalization.CultureInfo.InvariantCulture)
            : null;
        FailureKind kind;
        if (kindText is not null && Enum.TryParse(kindText, ignoreCase: false, out kind)) {
            // parsed by name
        }
        else if (rawKind is not null && int.TryParse(
            Convert.ToString(rawKind, System.Globalization.CultureInfo.InvariantCulture),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var ordinal)
            && Enum.IsDefined(typeof(FailureKind), ordinal)) {
            kind = (FailureKind)ordinal;
        }
        else {
            throw new InvalidOperationException(
                $"The VM's DomainFailure has no known kind '{kindText ?? "(null)"}'.");
        }
        var message = failure.TryGetValue("Message", out var rawMessage) ? rawMessage as string ?? "" : "";
        var elementPath = failure.TryGetValue("ElementPath", out var rawPath) ? rawPath as string : null;
        var guard = failure.TryGetValue("Guard", out var rawGuard) ? rawGuard as string : null;
        var code = failure.TryGetValue("Code", out var rawCode) ? rawCode as string : null;
        return new ModuleFailure(kind, message, string.IsNullOrEmpty(elementPath) ? null : elementPath, guard) {
            Code = string.IsNullOrEmpty(code) ? kind.ToString() : code,
            MessageKey = failure.TryGetValue("MessageKey", out var rawKey) ? rawKey as string : null,
            MessageTemplate = failure.TryGetValue("MessageTemplate", out var rawTemplate) ? rawTemplate as string : null,
            MessageArguments = failure.TryGetValue("Arguments", out var rawArguments) ? ReadMessageArguments(rawArguments) : [],
            Source = error,
        };
    }

    /// <summary>The VM's <c>FailureMessageArgument[]</c> as name/value pairs (#1982).</summary>
    private static IReadOnlyList<KeyValuePair<string, object?>> ReadMessageArguments(object? raw) {
        if (raw is not System.Collections.IEnumerable items || raw is string)
            return [];
        var arguments = new List<KeyValuePair<string, object?>>();
        foreach (var item in items) {
            if (item is not IDictionary<string, object?> argument
                || !argument.TryGetValue("Name", out var name) || name is not string text)
                throw new InvalidOperationException("The VM's FailureMessageArgument is not a Name/Value bag.");
            arguments.Add(new(text, argument.TryGetValue("Value", out var value) ? value : null));
        }
        return arguments;
    }
}

/// <summary>The result of <see cref="ModuleInstanceExecutor.TryEvaluatePolicy"/>: the policy's value, or the
/// module body's own refusal. One case per outcome, so a new one breaks every caller at compile time.</summary>
public union PolicyEvaluationResult(PolicyEvaluated, PolicyRefused);

/// <summary>The policy body ran and produced <paramref name="Value"/>.</summary>
public sealed record PolicyEvaluated(bool Value);

/// <summary>The policy body refused: <paramref name="Kind"/> and <paramref name="Code"/> carry the typed failure (for example an actor <see cref="FailureKind.Unauthenticated"/> or <see cref="FailureKind.Forbidden"/>), with the policy's element path and guard when it has them.</summary>
public sealed record PolicyRefused(string Message) {
    /// <summary>The typed failure kind of the refusal; actor auth refusals carry their D7 kind.</summary>
    public FailureKind Kind { get; init; } = FailureKind.Constraint;

    /// <summary>The model-derived failure code when the refusal carries one.</summary>
    public string? Code { get; init; }

    /// <summary>The element path when the refusal names one.</summary>
    public string? ElementPath { get; init; }

    /// <summary>The guard or policy name when the refusal names one.</summary>
    public string? Guard { get; init; }
}