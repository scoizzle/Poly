using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.DomainModeling.Runtime;

// Host-facing test seam over the VM-run Poly.Runtime.ActionScope support, the same single
// source a generated app compiles. The executor's module wrappers begin, commit and roll
// back scopes inside the VM static scope, so a host or test that wants to nest a scope
// around module calls must speak to that same static state.
public sealed partial class ModuleInstanceExecutor {
    private static readonly TypeReference ActionScopeType = new("Poly.Runtime.ActionScope");
    private static readonly Node ActionScopeTokenType = new NamedTypeReference("ActionScopeToken", "Poly.Runtime");

    /// <summary>Opens a root action scope in the module's VM static state.</summary>
    internal object BeginActionScope() =>
        RunSupport(new Invoke(new Member(ActionScopeType, "Begin")))!;

    /// <summary>Commits the scope named by <paramref name="token"/>.</summary>
    internal void CommitActionScope(object token) {
        var parameter = new Parameter("token", ActionScopeTokenType);
        RunSupport(new Invoke(new Member(ActionScopeType, "Commit"), parameter), [parameter], token);
    }

    /// <summary>Rolls back the scope named by <paramref name="token"/>.</summary>
    internal void RollbackActionScope(object token) {
        var parameter = new Parameter("token", ActionScopeTokenType);
        RunSupport(new Invoke(new Member(ActionScopeType, "Rollback"), parameter), [parameter], token);
    }

    /// <summary>True while the module's ambient action scope is open.</summary>
    internal bool ActionScopeHasOpenScope =>
        RunSupport(new Member(ActionScopeType, "HasOpenScope")) switch {
            bool b => b,
            long l => l != 0L,
            var other => throw new InvalidOperationException(
                $"ActionScope.HasOpenScope produced {other?.GetType().Name ?? "null"}."),
        };

    /// <summary>The instances the ambient scope recorded, in creation order, as bag and entity name.</summary>
    internal IReadOnlyList<(object Instance, string Entity)> ActionScopeCreatedInstances {
        get {
            var value = RunSupport(new Member(ActionScopeType, "CreatedInstances"));
            var result = new List<(object, string)>();
            if (value is not System.Collections.IEnumerable items)
                return result;
            foreach (var item in items) {
                var bag = item as IDictionary<string, object?>
                    ?? throw new InvalidOperationException(
                        $"A created-instance entry is '{item?.GetType().Name ?? "null"}', not a bag.");
                result.Add((bag["Instance"]!, (string)bag["Entity"]!));
            }
            return result;
        }
    }


    /// <summary>A supplied storage-port argument is honoured only when this host can dispatch
    /// it: the executor's own <see cref="IPort"/>, or a Syntax bag tagged as implementing
    /// <c>Poly.Runtime.IStoragePort</c>. Anything else falls back to the session port.</summary>
    private bool IsRecognizedStoragePort(object? value) {
        if (value is IPort)
            return true;
        return value is IDictionary<string, object?> bag && SyntaxBagTypes.IsStoragePort(bag);
    }

    private object? RunSupport(Node body, Parameter[]? parameters = null, params object?[] args) {
        var compiled = Interpreter.TryCompile(
            body, _types, _moduleTypeSystem, setup: null, parameters ?? [], _staticScope, ["Poly.Runtime"]) switch {
                VmProgram program => program,
                InvokeChainTooDeep refusal => throw Rethrown(refusal.Exception),
                StackBudgetSpent => throw new InvalidOperationException("The support call spent the compile stack budget."),
                CompileRejected refusal => throw Rethrown(refusal.Exception),
                _ => throw new InvalidOperationException("The support call was not compiled."),
            };
        var callArgs = new object?[1 + args.Length];
        args.CopyTo(callArgs, 1);
        using var exec = Interpreter.Execute(compiled, s => {
            s.TraceOptions = _traceOptions;
            s.SetArgs(callArgs);
        });
        return exec.Result.Value;
    }
}
