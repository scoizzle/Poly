using Poly.Interpretation;

namespace Poly.DomainModeling.Runtime;

// Host-facing legacy scope query surface kept for callers that ask whether an ambient
// generated action scope is open. Plain POCO actions no longer open one.
public sealed partial class ModuleInstanceExecutor {
    /// <summary>Opens a legacy action scope; no-op retained for host probes.</summary>
    internal object BeginActionScope() => new();

    /// <summary>Commits a legacy action scope; no-op.</summary>
    internal void CommitActionScope(object token) { }

    /// <summary>Rolls back a legacy action scope; no-op.</summary>
    internal void RollbackActionScope(object token) { }

    /// <summary>Plain POCO actions never open an ambient action scope.</summary>
    internal bool ActionScopeHasOpenScope => false;

    /// <summary>Legacy created-instance log is always empty now.</summary>
    internal IReadOnlyList<(object Instance, string Entity)> ActionScopeCreatedInstances => [];

    /// <summary>The executor's journaled session storage port.</summary>
    internal ModuleStoragePort Port => _port;

    /// <summary>A supplied storage-port argument is honoured only when this host can dispatch
    /// it: the executor's own <see cref="IPort"/>, or a Syntax bag tagged as implementing
    /// <c>Poly.Runtime.IStoragePort</c>. Anything else falls back to the session port.</summary>
    private bool IsRecognizedStoragePort(object? value) {
        if (value is IPort)
            return true;
        return value is IDictionary<string, object?> bag && SyntaxBagTypes.IsStoragePort(bag);
    }
}
