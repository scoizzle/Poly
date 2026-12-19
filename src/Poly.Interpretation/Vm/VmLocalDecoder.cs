namespace Poly.Interpretation.Vm;

/// <summary>Shared local-variable decoding over the frame's slot span and
/// <see cref="VmProgram.DebugInfo"/>. Used by <see cref="VmDebugger"/> and
/// <see cref="VmTracer"/> so both present the same names and values.</summary>
internal static class VmLocalDecoder {
    public static IReadOnlyList<(string Name, long Value)> GetLocals(
        VmProgram program, ReadOnlySpan<long> localsSpan, VmManagedObjectHeap? heap = null) {
        var debugInfo = program.DebugInfo as VmDebugInfo;
        if (debugInfo is null || debugInfo.Variables.Count == 0)
            return Array.Empty<(string, long)>();
        var result = new (string, long)[debugInfo.Variables.Count];
        for (int i = 0; i < debugInfo.Variables.Count; i++) {
            var v = debugInfo.Variables[i];
            long raw = (uint)v.FrameOffset < (uint)localsSpan.Length
                ? localsSpan[v.FrameOffset]
                : 0L;
            result[i] = (v.Name, DecodeLocal(v, raw, heap));
        }
        return result;
    }

    public static IReadOnlyList<(string Name, long Value)> GetLocals(VmState state) {
        var debugInfo = state.Program.DebugInfo as VmDebugInfo;
        if (debugInfo is null || debugInfo.Variables.Count == 0)
            return Array.Empty<(string, long)>();
        var slots = state.Stack.RawSlots;
        int fp = state.FramePos;
        var result = new (string, long)[debugInfo.Variables.Count];
        for (int i = 0; i < debugInfo.Variables.Count; i++) {
            var v = debugInfo.Variables[i];
            int index = fp + v.FrameOffset;
            long raw = (uint)index < (uint)slots.Length
                ? slots[fp + v.FrameOffset] : 0L;
            result[i] = (v.Name, DecodeLocal(v, raw, state.Heap));
        }
        return result;
    }

    private static long DecodeLocal(VariableLayout layout, long raw, VmManagedObjectHeap? heap) {
        if (!layout.IsUpvalueCell || heap is null || raw <= 0 || raw >= heap.Count)
            return raw;
        return heap.Get((int)raw) is long[] { Length: >= 1 } cell ? cell[0] : raw;
    }
}