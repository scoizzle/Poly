using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Runtime.Support;
using Poly.Interpretation;
using Poly.Interpretation.Vm;
using Poly.Introspection;

namespace Poly.DomainModeling.Runtime;

/// <summary>
/// An internal key set the simulation host's journaled <see cref="ModuleStoragePort"/> is built
/// on. A test double can substitute the same three operations plus <see cref="HoldsKey"/>.
/// </summary>
internal interface IPort {
    bool Exists(string entity, string property, string value);
    bool ExistsKey(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values);
    bool TryReserve(string entity, string property, string value);
    void Release(string entity, string property, string value);
    bool HoldsKey(string entity, string property, string value);
}

/// <summary>
/// Session-scoped storage port for module instances: the keys the session's instances have
/// reserved or recorded, plus a live probe over the executor's active object graph for unique
/// keys not yet committed to a host store. Every change is journaled as the
/// <c>(entity, property, value)</c> triple so a failed operation can <see cref="RollbackTo"/>
/// its <see cref="Mark"/>.
/// </summary>
/// <remarks>
/// Atomic under its own lock: one gate covers the journal and the inner port's call as a single
/// critical section, so a journal entry always describes the key set it was written against.
/// <see cref="RollbackTo"/> holds that gate across its whole revert loop and validates its mark
/// before it changes anything, and it drives the inner port directly, so replaying the journal
/// never writes new journal entries. The journal is flat, so one mark is in flight per port.
/// </remarks>
internal sealed class ModuleStoragePort : IPort {
    private readonly object _gate = new();
    private readonly IPort _keys;
    private readonly List<(bool Added, string Entity, string Property, string Value)> _journal = [];

    /// <summary>The executor's port with the host's per-execution trace options threaded into
    /// every VM state the key set executes.</summary>
    internal ModuleStoragePort(
        VmStaticScope scope, ITypeSystem typeSystem, AstTypeRegistry declarations, VmTraceOptions traceOptions)
        : this(new VmInMemoryStoragePort(scope, typeSystem, declarations, traceOptions)) { }

    /// <summary>A standalone port, used by tests and host probes: builds the support declarations itself
    /// and traces structure-only.</summary>
    internal ModuleStoragePort(ITypeSystem typeSystem)
        : this(new VmInMemoryStoragePort(
            new VmStaticScope(), typeSystem, SupportDeclarations(typeSystem), new VmTraceOptions())) { }

    internal ModuleStoragePort(IPort keys) => _keys = keys;

    private static AstTypeRegistry SupportDeclarations(ITypeSystem typeSystem) {
        var ctx = AnalysisContext.CreateDefault(typeSystem);
        var analyzer = new TypeDefinitionNodeAnalyzer();
        foreach (var type in RuntimeSupport.Types)
            analyzer.Analyze(ctx, type);
        return ctx.GetState<AstTypeRegistry>()
            ?? throw new InvalidOperationException("The support declarations were not registered.");
    }

    /// <summary>Live unique-key probe over the executor's current instances and VM heap.</summary>
    internal Func<string, IReadOnlyList<string>, IReadOnlyList<string>, bool>? LiveKeyExists { get; set; }

    public bool Exists(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate) {
            if (_keys.Exists(entity, property, value))
                return true;
            return LiveKeyExists is { } probe && probe(entity, [property], [value]);
        }
    }

    public bool ExistsKey(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(properties);
        ArgumentNullException.ThrowIfNull(values);
        if (properties.Count != values.Count)
            throw new ArgumentException("A key lookup needs one value per property.", nameof(values));
        lock (_gate) {
            if (_keys.ExistsKey(entity, properties, values))
                return true;
            return LiveKeyExists is { } probe && probe(entity, properties, values);
        }
    }

    public bool HoldsKey(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate)
            return _keys.HoldsKey(entity, property, value);
    }

    public bool TryReserve(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate) {
            if (!_keys.TryReserve(entity, property, value))
                return false;

            _journal.Add((true, entity, property, value));
            return true;
        }
    }

    public void Record(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate) {
            if (_keys.TryReserve(entity, property, value))
                _journal.Add((true, entity, property, value));
        }
    }

    public void Release(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate) {
            if (!_keys.Exists(entity, property, value))
                return;

            _keys.Release(entity, property, value);
            _journal.Add((false, entity, property, value));
        }
    }

    internal int Mark() {
        lock (_gate)
            return _journal.Count;
    }

    /// <summary>Reverts every journaled key so the port holds no key, as a fresh executor's port does.</summary>
    internal void Reset() {
        lock (_gate) {
            for (var i = _journal.Count - 1; i >= 0; i--) {
                var (added, entity, property, value) = _journal[i];
                if (added)
                    _keys.Release(entity, property, value);
                else
                    _ = _keys.TryReserve(entity, property, value);
            }
            _journal.Clear();
        }
    }

    internal void RollbackTo(int mark) {
        lock (_gate) {
            // Fail closed: a mark outside the journal would revert every entry and then throw
            // from the indexer, leaving keys released and the journal unreverted.
            if (mark < 0 || mark > _journal.Count)
                throw new ArgumentOutOfRangeException(nameof(mark), mark,
                    $"The mark must be between 0 and the journal length ({_journal.Count}).");
            for (var i = _journal.Count - 1; i >= mark; i--) {
                var (added, entity, property, value) = _journal[i];
                if (added)
                    _keys.Release(entity, property, value);
                else
                    _ = _keys.TryReserve(entity, property, value);
            }
            _journal.RemoveRange(mark, _journal.Count - mark);
        }
    }

    private static void ThrowIfNull(string entity, string property, string value) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(value);
    }
}

/// <summary>
/// The default <see cref="IPort"/>: an in-memory key set private to the VM host, independent of
/// the generated C# runtime support. The emitted app relies on its database unique index.
/// </summary>
internal sealed class VmInMemoryStoragePort : IPort {
    private readonly object _gate = new();
    private readonly HashSet<(string Entity, string Property, string Value)> _keys = [];

    internal VmInMemoryStoragePort(
        VmStaticScope scope, ITypeSystem typeSystem, AstTypeRegistry declarations, VmTraceOptions traceOptions) {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(typeSystem);
        ArgumentNullException.ThrowIfNull(declarations);
        ArgumentNullException.ThrowIfNull(traceOptions);
    }

    public bool Exists(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate)
            return _keys.Contains((entity, property, value));
    }

    public bool ExistsKey(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(properties);
        ArgumentNullException.ThrowIfNull(values);
        if (properties.Count == 1 && values.Count == 1)
            return Exists(entity, properties[0], values[0]);
        return false;
    }

    public bool HoldsKey(string entity, string property, string value) => Exists(entity, property, value);

    public bool TryReserve(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate)
            return _keys.Add((entity, property, value));
    }

    public void Release(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate)
            _keys.Remove((entity, property, value));
    }

    private static void ThrowIfNull(string entity, string property, string value) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(value);
    }
}
