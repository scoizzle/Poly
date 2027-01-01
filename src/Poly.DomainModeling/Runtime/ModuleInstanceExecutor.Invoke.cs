using Poly.AbstractSyntax.Nodes;
using Poly.Diagnostics;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime.Support;
using Poly.Interpretation.Vm;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Runtime;

// Invoke partial: argument binding and the action call on a registered instance, including created-child adoption.
public sealed partial class ModuleInstanceExecutor {
    /// <summary>
    /// Invokes an action on <paramref name="target"/>. <paramref name="args"/> are action
    /// parameter values by name; entity-typed parameters take instance ids. Guards,
    /// stage checks and effects are the module body's own. A failure rolls everything back.
    /// </summary>
    public ModuleOutcome Invoke(
        ModuleInstance target, string actionName, IReadOnlyDictionary<string, object?>? args = null,
        Principal? principal = null) {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrEmpty(actionName);
        using var span = PolyTracing.Start("simulate.invoke");
        span?.SetTag("domain", _domain.Name);
        span?.SetTag("entity", target.EntityName);
        span?.SetTag("action", actionName);
        lock (_gate) {
            return WithPrincipal(principal, () => {
            var outcome = TracedOperation("invoke", target.EntityName, actionName, () => {
                SyncSubscriptionBodies();
                _born.Clear();
                RequireRegisteredInTransaction(target);
                var action = FindAction(target, actionName);
                var method = action is null ? null : FindMethod(target.EntityName, actionName, isStatic: false);
                if (action is not null && method is null)
                    throw new InvalidOperationException(
                        $"Module method '{actionName}' is missing on entity '{target.EntityName}'.");
                if (action is null || method is null)
                    return ModuleOutcome.Fail(
                        FailureKind.Argument,
                        $"Action '{actionName}' not found on entity '{target.EntityName}'.",
                        $"{target.EntityName}.{actionName}");

                var callArgs = BindInvokeArguments(target.EntityName, action, method, args);

                Ran ran;
                try {
                    ran = RequireRan(TryRun(target.EntityName, method, target.Bag, callArgs),
                        $"Action '{actionName}' has an invoke chain too deep for the simulator to compile or run. "
                        + "Nothing ran; shorten the chain.");
                }
                catch (VmStackOverflowException) {
                    // A legal acyclic chain that the run's own depth guard stopped: this is depth, not recursion (the
                    // analyzer refuses every invoke cycle at define), so the message must not call it a cycle (#1115).
                    throw HostDepthStop(
                        $"Action invoke depth exceeded while calling '{actionName}': the invoke chain is too deep for "
                        + "the simulator's value stack. Nothing ran; shorten the chain.", ModuleDepthStop.ValueStackSpent);
                }
                if (ran.Value is not IDictionary<string, object?> resultBag)
                    throw new InvalidOperationException(
                        $"Action '{actionName}' on '{target.EntityName}' did not return a DomainResult.");
                if (ReadResultFailure(resultBag) is { } failure)
                    return MapFailure(target.EntityName, action, failure);

                var created = AdoptCreatedChildren();
                ModuleInstance? returned = null;
                var value = ReadResultValue(resultBag);
                if (value is not null && !_byBag.TryGetValue(value, out returned)
                    && value is IDictionary<string, object?> returnedBag
                    && action.Result.Members.Count > 0) {
                    // A bare create is returned but linked nowhere: the declared return type
                    // names the entity, and the executor starts tracking the instance.
                    returned = Register(action.Result.Members[0].Type.TypeName, returnedBag);
                    created.Add(returned);
                    created.AddRange(AdoptCreatedChildren());
                }
                return ModuleOutcome.Ok(returned, created);
            }, constraintThrows: true, keepConstraintMutations: true, affected: target);
            span?.SetTag("succeeded", outcome.Succeeded);
            return outcome;
            });
        }
    }

    /// <summary>
    /// Invokes a named non-action module method (for example the lowered consumer subscription
    /// apply method) on a registered instance. Arguments bind by parameter name, storage ports
    /// use the executor's journaled port, and a failure rolls the instance back.
    /// </summary>
    public ModuleOutcome InvokeModuleMethod(
        ModuleInstance target, string methodName, IReadOnlyDictionary<string, object?>? args = null,
        Principal? principal = null) {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrEmpty(methodName);
        using var span = PolyTracing.Start("simulate.invoke");
        span?.SetTag("domain", _domain.Name);
        span?.SetTag("entity", target.EntityName);
        span?.SetTag("action", methodName);
        lock (_gate) {
            return WithPrincipal(principal, () => {
            var outcome = TracedOperation("module", target.EntityName, methodName, () => {
                SyncSubscriptionBodies();
                _born.Clear();
                RequireRegisteredInTransaction(target);
                var method = FindMethod(target.EntityName, methodName, isStatic: false);
                if (method is null)
                    return ModuleOutcome.Fail(
                        FailureKind.Argument,
                        $"Module method '{methodName}' not found on entity '{target.EntityName}'.",
                        $"{target.EntityName}.{methodName}");
                var callArgs = BindModuleArguments(target.EntityName, methodName, method, args);
                Ran ran;
                try {
                    ran = RequireRan(
                        TryRun(target.EntityName, method, target.Bag, callArgs),
                        $"Module method '{methodName}' on '{target.EntityName}' has an invoke chain too deep for the simulator to compile or run.");
                }
                catch (VmStackOverflowException) {
                    throw HostDepthStop(
                        $"Module method invoke depth exceeded while calling '{methodName}': the invoke chain is too deep for the simulator's value stack.",
                        ModuleDepthStop.ValueStackSpent);
                }
                if (ran.Value is not IDictionary<string, object?> resultBag)
                    throw new InvalidOperationException(
                        $"Module method '{methodName}' on '{target.EntityName}' did not return a DomainResult.");
                if (ReadResultFailure(resultBag) is { } failure)
                    return ModuleOutcome.Fail(failure);
                return ModuleOutcome.Ok(null, AdoptCreatedChildren());
            });
            span?.SetTag("succeeded", outcome.Succeeded);
            return outcome;
            });
        }
    }

    private object?[] BindModuleArguments(
        string entityName, string methodName, MethodDefinitionNode method, IReadOnlyDictionary<string, object?>? args) {
        var parameters = method.Parameters ?? [];
        var supplied = args ?? new Dictionary<string, object?>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var callArgs = new object?[parameters.Count];
        for (var i = 0; i < parameters.Count; i++) {
            var parameter = parameters[i];
            if (RuntimeSupport.IsStoragePort(parameter.TypeReference)) {
                known.Add(parameter.Name);
                callArgs[i] = TryValue(supplied, parameter.Name, out var given)
                    && IsRecognizedStoragePort(given)
                    ? given
                    : _port;
                continue;
            }
            if (RuntimeSupport.IsPrincipal(parameter.TypeReference)) {
                known.Add(parameter.Name);
                callArgs[i] = PrincipalArgument();
                continue;
            }
            if (ActorRuntimeNames.TryActorEntity(parameter.Name, out var actorEntity)) {
                known.Add(parameter.Name);
                callArgs[i] = ResolveActor(actorEntity).Instance?.Bag;
                continue;
            }
            known.Add(parameter.Name);
            if (!TryValue(supplied, parameter.Name, out var raw)) {
                if (parameter.TypeReference is OptionalTypeReference || parameter.DefaultValue is not null)
                    callArgs[i] = null;
                else
                    throw HostArgument(
                        $"Missing argument '{parameter.Name}' for module method '{methodName}' on '{entityName}'.",
                        $"{entityName}.{methodName}");
                continue;
            }
            callArgs[i] = CoerceValue(
                parameter, null, raw, $"Argument '{parameter.Name}'", $"{entityName}.{methodName}");
        }
        foreach (var key in supplied.Keys) {
            if (!known.Contains(key))
                throw HostArgument(
                    $"Unknown argument '{key}' for module method '{methodName}' on '{entityName}'.",
                    $"{entityName}.{methodName}");
        }
        return callArgs;
    }

    /// <summary>
    /// Runs a stateless receiver-independent action (payload validation only) without registering or
    /// loading a receiver instance: the module body binds to an empty receiver bag. Fails closed when
    /// the named action is not stateless, so a stateful handler can never run against a missing row.
    /// </summary>
    public ModuleOutcome InvokeStateless(
        string entityName, string actionName, IReadOnlyDictionary<string, object?>? args = null,
        Principal? principal = null) {
        ArgumentException.ThrowIfNullOrEmpty(entityName);
        ArgumentException.ThrowIfNullOrEmpty(actionName);
        using var span = PolyTracing.Start("simulate.invoke");
        span?.SetTag("domain", _domain.Name);
        span?.SetTag("entity", entityName);
        span?.SetTag("action", actionName);
        lock (_gate) {
            return WithPrincipal(principal, () => {
            var outcome = TracedOperation("invoke", entityName, actionName, () => {
                SyncSubscriptionBodies();
                _born.Clear();
                var entity = RequireEntity(entityName);
                var action = DomainAnalysis.FindAction(entity, actionName, currentStage: null)
                    ?? DomainAnalysis.FindAnyNamedAction(entity, actionName);
                var method = action is null ? null : FindMethod(entityName, actionName, isStatic: false);
                if (action is null || method is null)
                    return ModuleOutcome.Fail(
                        FailureKind.Argument,
                        $"Action '{actionName}' not found on entity '{entityName}'.",
                        $"{entityName}.{actionName}");
                if (!StatelessActionFacts.IsStateless(_domain, entity, action))
                    return ModuleOutcome.Fail(
                        FailureKind.Argument,
                        $"Action '{actionName}' on entity '{entityName}' requires a receiver instance.",
                        $"{entityName}.{actionName}");

                var callArgs = BindInvokeArguments(entityName, action, method, args);
                Ran ran;
                try {
                    ran = RequireRan(
                        TryRun(entityName, method, new Dictionary<string, object?>(), callArgs),
                        $"Action '{actionName}' has an invoke chain too deep for the simulator to compile or run. "
                        + "Nothing ran; shorten the chain.");
                }
                catch (VmStackOverflowException) {
                    throw HostDepthStop(
                        $"Action invoke depth exceeded while calling '{actionName}': the invoke chain is too deep for "
                        + "the simulator's value stack. Nothing ran; shorten the chain.", ModuleDepthStop.ValueStackSpent);
                }
                if (ran.Value is not IDictionary<string, object?> resultBag)
                    throw new InvalidOperationException(
                        $"Action '{actionName}' on '{entityName}' did not return a DomainResult.");
                if (ReadResultFailure(resultBag) is { } failure)
                    return MapFailure(entityName, action, failure);
                return ModuleOutcome.Ok();
            }, constraintThrows: true, keepConstraintMutations: true);
            span?.SetTag("succeeded", outcome.Succeeded);
            return outcome;
            });
        }
    }

    private object?[] BindInvokeArguments(
        string entityName, Action action, MethodDefinitionNode method, IReadOnlyDictionary<string, object?>? args) {
        var parameters = method.Parameters ?? [];
        var supplied = args ?? new Dictionary<string, object?>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var callArgs = new object?[parameters.Count];
        for (var i = 0; i < parameters.Count; i++) {
            var parameter = parameters[i];
            if (RuntimeSupport.IsStoragePort(parameter.TypeReference)) {
                known.Add(parameter.Name);
                callArgs[i] = TryValue(supplied, parameter.Name, out var given)
                    && IsRecognizedStoragePort(given)
                    ? given
                    : _port;
                continue;
            }
            if (RuntimeSupport.IsPrincipal(parameter.TypeReference)) {
                known.Add(parameter.Name);
                callArgs[i] = PrincipalArgument();
                continue;
            }
            if (ActorRuntimeNames.TryActorEntity(parameter.Name, out var actorEntity)) {
                known.Add(parameter.Name);
                var resolution = StampsActorNavigation(entityName, action, actorEntity)
                    ? ResolveActorForOperation(actorEntity)
                    : ResolveActor(actorEntity);
                callArgs[i] = resolution.Instance?.Bag;
                continue;
            }
            known.Add(parameter.Name);
            var declared = action.Parameters.FirstOrDefault(p =>
                string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (declared is null) {
                // A threaded contract port or event handler is a host seam, not authored DSL input;
                // absent means unwired, which the generated action body refuses fail-closed.
                callArgs[i] = TryValue(supplied, parameter.Name, out var seamValue) ? seamValue : null;
                continue;
            }
            if (!TryValue(supplied, parameter.Name, out var raw))
                throw HostArgument(
                    $"Missing argument '{parameter.Name}' for action '{action.Name}'.",
                    $"{entityName}.{action.Name}");
            callArgs[i] = CoerceValue(
                parameter, declared.Type.TypeName, raw, $"Argument '{parameter.Name}'",
                $"{entityName}.{action.Name}");
        }
        foreach (var key in supplied.Keys) {
            if (!known.Contains(key))
                throw HostArgument(
                    $"Unknown argument '{key}' for action '{action.Name}'.",
                    $"{entityName}.{action.Name}");
        }
        return callArgs;
    }
}
