using System.Runtime.CompilerServices;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Vm;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>
/// Per-program static state. A compiled program embeds one instance as a constant in
/// its expression trees, so two compiled programs never share static fields, and a
/// method body compiled into the same program reaches the same slots. Values are
/// stored as CLR objects (never heap handles), so state survives across executions
/// of one program whose heaps are separate.
/// </summary>
internal sealed class VmStaticStorage {
    private object?[] _values = [];
    private bool[] _initialized = [];

    internal object? Get(int slot) =>
        slot < _values.Length ? _values[slot] : null;

    internal void Set(int slot, object? value) {
        if (slot >= _values.Length)
            Array.Resize(ref _values, slot + 1);
        _values[slot] = value;
    }

    internal bool IsTypeInitialized(int id) =>
        id < _initialized.Length && _initialized[id];

    internal void MarkTypeInitialized(int id) {
        if (id >= _initialized.Length)
            Array.Resize(ref _initialized, id + 1);
        _initialized[id] = true;
    }
}

/// <summary>Per-program compilation state shared by the root body and every nested
/// member body compiled into it.</summary>
internal sealed class StaticState {
    internal VmStaticStorage Storage { get; } = new();
    private readonly Dictionary<AstFieldDefinition, int> _fieldSlots = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<AstTypeDefinition, int> _typeIds = new(ReferenceEqualityComparer.Instance);
    internal HashSet<AstTypeDefinition> CompilingInitializers { get; } = new(ReferenceEqualityComparer.Instance);

    internal int FieldSlot(AstFieldDefinition field) {
        if (!_fieldSlots.TryGetValue(field, out int slot)) {
            slot = _fieldSlots.Count;
            _fieldSlots[field] = slot;
        }
        return slot;
    }

    internal int TypeId(AstTypeDefinition type) {
        if (!_typeIds.TryGetValue(type, out int id)) {
            id = _typeIds.Count;
            _typeIds[type] = id;
        }
        return id;
    }

    internal ConditionalWeakTable<Node, Dictionary<CompilationMode, Action<VmState>[]>> Callables { get; } = new();
    internal List<(Node Key, CompilationMode Mode, Action<VmState>[] Slot)> Pending { get; } = [];
}
