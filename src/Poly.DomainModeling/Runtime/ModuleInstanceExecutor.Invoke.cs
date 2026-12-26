using Poly.DomainModeling.Runtime.Support;
using Poly.DomainModeling.Lowering;
using Poly.Interpretation.Vm;

namespace Poly.DomainModeling.Runtime;

// Invoke partial: argument binding and the action call on a registered instance, including created-child adoption.
public sealed partial class ModuleInstanceExecutor {
    /// <summary>
    /// Invokes an action on <paramref name="target"/>. <paramref name="args"/> are action
    /// parameter values by name; entity-typed parameters take instance ids. Guards,
    /// stage checks and effects are the module body's own. A failure rolls everything back.
    /// </summary>
    public ModuleOutcome Invoke(
        ModuleInstance target, string actionName, IReadOnlyDictionary<string, object?>? args = null) {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrEmpty(actionName);
        lock (_gate) {
            return TracedOperation("invoke", target.EntityName, actionName, () => {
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
                            $"Missing argument '{parameter.Name}' for action '{actionName}'.",
                            $"{target.EntityName}.{actionName}");
                    callArgs[i] = CoerceValue(
                        parameter, declared.Type.TypeName, raw, $"Argument '{parameter.Name}'",
                        $"{target.EntityName}.{actionName}");
                }
                foreach (var key in supplied.Keys) {
                    if (!known.Contains(key))
                        throw HostArgument(
                            $"Unknown argument '{key}' for action '{actionName}'.",
                            $"{target.EntityName}.{actionName}");
                }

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
            }, constraintThrows: true, keepConstraintMutations: true);
        }
    }
}