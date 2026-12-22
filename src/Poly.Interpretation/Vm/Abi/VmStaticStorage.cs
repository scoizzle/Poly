using System.Runtime.CompilerServices;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Vm;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>
/// Per-simulation static state. One instance is shared by every program compiled from
/// one analysis or explicit <see cref="VmStaticScope"/>, so two simulations never share
/// static fields while a module's separately compiled bodies do. Values are stored as
/// CLR objects (never heap handles), so state survives across executions of one program
/// whose heaps are separate. Type initialization is guarded per storage: concurrent
/// accesses wait for the one initializer run, a failure faults the type, and every later
/// access in the same scope throws <see cref="TypeInitializationException"/>.
/// </summary>
internal sealed class VmStaticStorage {
    private const byte Uninitialized = 0;
    private const byte Initializing = 1;
    private const byte Initialized = 2;
    private const byte Faulted = 3;

    private readonly object _valueLock = new();
    private readonly object _initGate = new();
    private object?[] _values = [];
    private byte[] _states = [];
    private Exception?[] _failures = [];

    internal object? Get(int slot) {
        lock (_valueLock)
            return slot < _values.Length ? _values[slot] : null;
    }

    internal void Set(int slot, object? value) {
        lock (_valueLock) {
            if (slot >= _values.Length)
                Array.Resize(ref _values, slot + 1);
            _values[slot] = value;
        }
    }

    /// <summary>Enter the type's one-time initializer. True means the caller holds the
    /// initialization gate and must call <see cref="FinishTypeInitialization"/> or
    /// <see cref="FailTypeInitialization"/>; false means another path already initialized
    /// (or is re-entering on the same thread). A faulted type throws
    /// <see cref="TypeInitializationException"/> with the original inner exception.</summary>
    internal bool TryEnterTypeInitialization(int id) {
        Monitor.Enter(_initGate);
        EnsureState(id);
        switch (_states[id]) {
            case Initialized:
                Monitor.Exit(_initGate);
                return false;
            case Initializing:
                Monitor.Exit(_initGate);
                return false;
            case Faulted: {
                    var failure = _failures[id];
                    Monitor.Exit(_initGate);
                    throw new TypeInitializationException(
                        "VM static type initialization failed.", failure);
                }
            default:
                _states[id] = Initializing;
                return true;
        }
    }

    internal void FinishTypeInitialization(int id) {
        _states[id] = Initialized;
        Monitor.Exit(_initGate);
    }

    internal void FailTypeInitialization(int id, Exception failure) {
        _failures[id] = failure;
        _states[id] = Faulted;
        Monitor.Exit(_initGate);
    }

    private void EnsureState(int id) {
        if (id >= _states.Length) {
            var size = Math.Max(id + 1, Math.Max(4, _states.Length * 2));
            Array.Resize(ref _states, size);
            Array.Resize(ref _failures, size);
        }
    }
}

/// <summary>Per-simulation compilation state shared by the root body and every nested
/// member body compiled into it. <see cref="CompileGate"/> serializes compilation on one
/// scope; the runtime storage has its own initialization/value locks.</summary>
internal sealed class StaticState {
    internal VmStaticStorage Storage { get; } = new();
    internal object CompileGate { get; } = new();
    private readonly Dictionary<(string OwnerIdentity, string FieldName), int> _fieldSlots = new();
    private readonly Dictionary<string, int> _typeIds = new(StringComparer.Ordinal);
    internal HashSet<string> CompilingInitializers { get; } = new(StringComparer.Ordinal);

    internal int FieldSlot(AstFieldDefinition field, AstTypeDefinition owner) {
        var key = (owner.TypeIdentity, field.Name);
        if (!_fieldSlots.TryGetValue(key, out int slot)) {
            slot = _fieldSlots.Count;
            _fieldSlots[key] = slot;
        }
        return slot;
    }

    internal int TypeId(AstTypeDefinition type) {
        var identity = type.TypeIdentity;
        if (!_typeIds.TryGetValue(identity, out int id)) {
            id = _typeIds.Count;
            _typeIds[identity] = id;
        }
        return id;
    }

    private readonly Stack<Type?> _declaredReturns = new();
    internal void PushDeclaredReturn(Type? type) => _declaredReturns.Push(type);
    internal void PopDeclaredReturn() => _declaredReturns.Pop();
    internal Type? CurrentDeclaredReturn =>
        _declaredReturns.Count > 0 ? _declaredReturns.Peek() : null;

    internal ConditionalWeakTable<Node, Dictionary<CompilationMode, Action<VmState>[]>> Callables { get; } = new();
    internal List<(Node Key, CompilationMode Mode, AstTypeDefinition? Owner, Action<VmState>[] Slot)> Pending { get; } = [];
    internal List<(Node Key, CompilationMode Mode, AstTypeDefinition Owner, Action<VmState>[] Slot)> ClosedCallables { get; } = [];
    internal List<AbiEmitter.DeferredCallable> DeferredWork { get; } = [];
    internal Dictionary<(Node Key, CompilationMode Mode, string? Owner), Exception> Rejected { get; } =
        new(AbiEmitter.CallableKeyComparer.Instance);
    internal Action<VmState>[]? FunctionTable { get; set; }
}
