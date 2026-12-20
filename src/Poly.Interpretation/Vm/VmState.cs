using Poly.Interpretation.Vm.Abi;
using Poly.AbstractSyntax;

namespace Poly.Interpretation.Vm;

/// <summary>Per-execution state for the Poly VM: value stack, heap,
/// registers, program counter, debug hooks, and loop iteration limits.
/// Created by <see cref="Interpreter.Execute"/> and exposed through
/// <see cref="ExecutionResult.State"/> for inspection and resumption.</summary>
/// <remarks>Owns a pooled <see cref="VmValueStack"/> and <see cref="VmManagedObjectHeap"/> that must be disposed.
/// Use the <c>using</c> pattern: <c>using var result = Interpreter.Execute(program);</c></remarks>
public sealed class VmState : IDisposable {
    /// <summary>The compiled program being executed.</summary>
    public VmProgram Program { get; }

    /// <summary>Per-execution VM trace options. Defaults to structure-only tracing
    /// (<see cref="VmTraceOptions.IncludeValues"/> false); set on this state or pass
    /// the overload to opt this execution in to raw values and messages.</summary>
    public VmTraceOptions TraceOptions { get; set; } = new();

    /// <summary>The pooled value stack for scalars and heap handles.
    /// Backed by <see cref="ArrayPool{long}"/>.</summary>
    public VmValueStack Stack { get; }

    /// <summary>Current program counter (µop index) for debug/trace
    /// purposes. Updated by the compiled delegate in Debug/Normal mode.
    /// Set to 0 at the start of execution.</summary>
    public int ProgramCounter { get; set; }

    /// <summary>Current execution status. Set by the infrastructure and
    /// read by the delegate preamble to distinguish fresh execution from
    /// resumption after a suspend. Also updated when the delegate completes.</summary>
    public InterpreterStatus Status { get; set; } = InterpreterStatus.Running;

    /// <summary>Persistent frame position. Set at suspend time; restored by the
    /// preamble before the PC-dispatch switch so resume starts at the right _fp.
    /// 0 = root frame (fresh execution).</summary>
    public int FramePos { get; set; }

    /// <summary>The VM heap for reference-type values.
    /// Uses a free-list to recycle handles of freed objects.</summary>
    public VmManagedObjectHeap Heap { get; } = new();

    /// <summary>Legacy per-µop interrupt. The emitter does not invoke it; use
    /// <see cref="DebugHook"/>. Kept for API compatibility.</summary>
    public Action<VmState>? DebugInterrupt { get; set; }

    private sealed class TraceSession {
        public Action<Node, ReadOnlySpan<long>, VmManagedObjectHeap>? TraceHook { get; set; }
        public string? ElementPath { get; set; }
        public int RootFramePos { get; set; }
        public Stack<VmTracer.TraceFrame>? Frames { get; set; }
    }

    private Action<Node, ReadOnlySpan<long>, VmManagedObjectHeap>? _debugHook;
    private Action<Node, ReadOnlySpan<long>, VmManagedObjectHeap>? _combinedHook;
    private TraceSession? _traceSession;

    /// <summary>Invoked before each AST statement in Normal mode when non-null.
    /// Receives the current <see cref="Node"/>, a <see cref="ReadOnlySpan{T}"/>
    /// over the current frame's slots, and the <see cref="Heap"/>. The span is
    /// built at compile time; the guard is a single null check. This is the
    /// debugger's hook only; the tracer keeps its hook beside it.</summary>
    public Action<Node, ReadOnlySpan<long>, VmManagedObjectHeap>? DebugHook {
        get => _debugHook;
        set {
            _debugHook = value;
            RebuildCombinedHook();
        }
    }

    /// <summary>The tracer's hook, kept apart from the debugger's so attaching a
    /// tracer never clobbers a debugger hook and detaching a debugger never
    /// silences the tracer. Stored in the lazily created trace session so an
    /// untraced state carries only one extra reference.</summary>
    internal Action<Node, ReadOnlySpan<long>, VmManagedObjectHeap>? TraceHook {
        get => _traceSession?.TraceHook;
        set {
            (_traceSession ??= new TraceSession()).TraceHook = value;
            RebuildCombinedHook();
        }
    }

    /// <summary>The stored debugger+tracer hook the emitted statement guard
    /// reads: one field read with the same cost as master's DebugHook guard.
    /// Recomputed only when either hook is assigned.</summary>
    internal Action<Node, ReadOnlySpan<long>, VmManagedObjectHeap>? CombinedHook => _combinedHook;

    /// <summary>The operation-level Entity.Method path inherited from an
    /// enclosing simulation activity, tagged onto VM trace activities.</summary>
    internal string? TraceElementPath {
        get => _traceSession?.ElementPath;
        set => (_traceSession ??= new TraceSession()).ElementPath = value;
    }

    /// <summary>The frame position the traced run's root body runs at.</summary>
    internal int TraceRootFramePos {
        get => _traceSession?.RootFramePos ?? 0;
        set => (_traceSession ??= new TraceSession()).RootFramePos = value;
    }

    /// <summary>The traced calls live on this state, innermost on top; the tracer decodes a
    /// statement's locals with the top call's layout.</summary>
    internal Stack<VmTracer.TraceFrame>? TraceFrames {
        get => _traceSession?.Frames;
        set => (_traceSession ??= new TraceSession()).Frames = value;
    }

    /// <summary>True only while a traced Normal-mode run is active on this
    /// state; the untraced call gate is one field read.</summary>
    internal bool TraceActive { get; set; }

    private void RebuildCombinedHook() {
        var debug = _debugHook;
        var trace = _traceSession?.TraceHook;
        _combinedHook = debug is null ? trace
            : trace is null ? debug
            : (node, locals, heap) => {
                debug(node, locals, heap);
                trace(node, locals, heap);
            };
    }

    /// <summary>Maximum number of loop iterations before the VM throws.
    /// Set to -1 (default) for unlimited iterations. Honored only in
    /// <see cref="CompilationMode.Normal"/>: each loop header increments
    /// <see cref="LoopTicks"/> and throws when the count exceeds this limit.
    /// <see cref="CompilationMode.NoDebug"/> does not emit the check.</summary>
    public long MaxLoopIterations { get; set; } = -1;

    /// <summary>Total loop-header visits this execution. Reset with the state.
    /// Compared against <see cref="MaxLoopIterations"/> when that limit is &gt;= 0.</summary>
    public long LoopTicks { get; set; }

    // ── Closure/function call frame state ────────────────────────

    /// <summary>Closure handle active during a compiled function body.
    /// Set by the caller before invoking a function delegate; read by
    /// <c>LoadUpvalue</c>/<c>StoreUpvalue</c> to access captures.</summary>
    public int ClosureHandle { get; set; }

    /// <summary>Holds a reference to the AST node currently being executed
    /// or at which we are suspended. Allows debuggers, tracers, and
    /// suspend/resume logic to work directly with the symbolic AST rather
    /// than a synthetic PC. Set by the compiled delegate at node boundaries
    /// in Debug/Normal mode.</summary>
    public Node? CurrentAstNode { get; set; }

    /// <summary>Lightweight, serializable identifier for the current AST
    /// node. Preferred for suspended state that needs to be persisted or
    /// sent over the wire — unlike <see cref="CurrentAstNode"/>, this is
    /// a value type that survives serialization round-trips.</summary>
    public NodeId? CurrentNodeId { get; set; }

    /// <summary>Creates a new VM execution state for the given program.
    /// The state owns a pooled <see cref="VmValueStack"/> and a
    /// <see cref="Heap"/> — dispose when done to return pool buffers.</summary>
    /// <param name="program">The compiled program to execute.</param>
    /// <param name="valueStackSlots">Slots the value stack starts with. A frame cannot grow the backing array
    /// under the frames already on it (<see cref="VmCall"/>'s contract: every live frame caches its array), so
    /// a program whose call chain needs more slots than this is sized up front by its host. The stack's depth
    /// guard still refuses a chain past the buffer's extent.</param>
    public VmState(VmProgram program, int valueStackSlots = 256) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(valueStackSlots);
        Program = program;
        Stack = new VmValueStack(valueStackSlots);
    }

    /// <summary>Seeds top-level arguments on the value stack. Reference-type
    /// values are allocated on the heap and their handles placed in the
    /// parameter slots so that <c>LoadSlot</c>
    /// resolve correctly.</summary>
    /// <remarks>Call <em>before</em> <c>Interpreter.Execute</c>, after the
    /// program has been loaded. The number and order of arguments must match
    /// the compiled program's parameter layout.</remarks>
    /// <param name="args">The argument values. Scalars (int, long, bool,
    /// short, byte) are stored directly; reference types are heap-allocated
    /// and their handles stored on the stack.</param>
    public void SetArgs(params IEnumerable<object?> args) {
        var slots = Stack.RawSlots;
        var types = Program.RootParameterClrTypes;
        foreach (var (i, arg) in args.Index()) {
            var declared = types is not null && i < types.Count ? types[i] : null;
            // A slot with no recorded type is `object`: a module body's `this` (slot 0, always a reference) or a
            // parameter with no type, which compiles as object. Nothing is encoded by the argument's runtime type.
            var typeSystem = Program.TypeSystem
                ?? throw new InvalidOperationException("VM rejected: the program carries no type system for an argument write.");
            try {
                slots[i] = LocalType.Write(arg, declared ?? typeof(object), Heap, typeSystem);
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidCastException or OverflowException) {
                throw new InvalidOperationException(
                    $"{ex.Message} (root argument {i}: a '{arg?.GetType().Name ?? "null"}' for '{declared?.Name ?? nameof(Object)}')", ex);
            }
        }
    }


    /// <summary>Resets the VM state to its initial condition, clearing the
    /// stack, heap, loop ticks, and current node tracking. Does not
    /// change the <see cref="Program"/> reference. Useful for reusing a
    /// <see cref="VmState"/> across multiple executions of the same program.</summary>
    public void Reset() {
        ProgramCounter = 0;
        Status = InterpreterStatus.Running;
        FramePos = 0;
        Stack.Reset();
        Heap.Clear();
        LoopTicks = 0;
        CurrentAstNode = null;
        CurrentNodeId = null;
    }

    /// <summary>Releases the pooled value stack back to the
    /// <see cref="ArrayPool{long}"/>. After disposal,
    /// this state must not be used for execution.</summary>
    public void Dispose() {
        Stack.Dispose();
        Heap.Dispose();
    }
}