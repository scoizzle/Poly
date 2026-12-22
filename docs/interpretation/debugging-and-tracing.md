# Debugging and Tracing

This document describes the debugging and tracing facilities available in the
Poly Interpretation system.

## Overview

The Poly VM provides four levels of debugging instrumentation, from high-level
symbolic stepping to low-level µop tracing:

| Level | Mechanism | Granularity | Overhead When Idle |
|-------|-----------|-------------|-------------------|
| 1 | `VmDebugger` | AST node (statement) | Zero (volatile bool check) |
| 2 | `DebugHook` | AST node (statement) | Single null check |
| 3 | `DebugInterrupt` | µop | Single null check |
| 4 | `VmTrace` | µop with text | ~1 ns when null |

## Level 1: VmDebugger (Recommended for Interactive Use)

`VmDebugger` provides step-over and continue on a background thread, designed for
MCP services, neurosymbolic loops, and interactive debugging sessions.

### Basic Usage

```csharp
using var dbg = new VmDebugger(program);

// Start execution, pause at first statement
DebugResult r1 = dbg.Start();
Console.WriteLine($"At: {r1.Node.Kind}");

// Step through the program
while (!dbg.IsCompleted) {
    var r = dbg.StepOver();
    Console.WriteLine($"  -> {r.Node.Kind}, locals: {r.Locals.Count}");

    if (r.IsSuspend) {
        Console.WriteLine("Suspended at breakpoint");
        break;
    }
}

// Or run to completion
dbg.Continue();
```

### Advanced Inspection

```csharp
var r = dbg.StepOver();

// Current AST node
Node node = r.Node;

// Local variables (name + value)
foreach (var (name, value) in r.Locals) {
    Console.WriteLine($"  {name} = {value}");
}

// Underlying VM state (heap, stack, PC)
VmState state = dbg.State;
var heapObj = state.Heap.Get(handle);

// Check if program finished
if (r.IsCompleted) { /* done */ }
```

### Architecture

The debugger uses a producer-consumer pattern with `AutoResetEvent`:

```
Main Thread              Background Thread
───────────              ────────────────
Start()    ───────────▶  begin execution
                         hook fires, blocks
           ◀───────────  returns DebugResult
StepOver() ───────────▶  releases hook
                         next hook fires, blocks
           ◀───────────  returns DebugResult
Continue() ───────────▶  clears step flag
                         hooks pass through
                         delegate completes
```

When not stepping, the hook checks a `volatile bool` and returns immediately —
zero synchronization overhead.

## Level 2: DebugHook

`DebugHook` is a callback invoked before each AST node boundary in
`CompilationMode.Normal`. It provides the current node, a span of local
variables, and the heap reference.

```csharp
state.DebugHook = (node, locals, heap) => {
    Console.WriteLine($"At {node.Kind}: {locals.Length} locals");
    if (node is Constant c) Console.WriteLine($"  Value: {c.Value}");
};
```

### Locals Span

The `ReadOnlySpan<long>` provides direct access to the current frame's local
variables. The span is built at compile time from the frame model — no runtime
iteration needed. Variable-to-slot mapping is in `VmProgram.DebugInfo`.

### When to Use

- Custom debugger implementations
- Monitoring/profiling hooks
- Conditional breakpoints based on AST node properties
- When `VmDebugger`'s stepping granularity is too coarse

## Level 3: DebugInterrupt

`DebugInterrupt` is invoked before **every µop** in `CompilationMode.Normal`.
It receives the full `VmState`, allowing complete inspection and modification.

```csharp
state.DebugInterrupt = s => {
    if (s.ProgramCounter == 42) {
        Console.WriteLine($"Hit PC 42, SP={s.Stack.StackPointer}");
        s.Stack.Push(0L); // Modify execution
    }
};
```

### Performance Impact

Each µop checks `state.DebugInterrupt != null`. The callback itself is user code.
In `NoDebug` mode, the check is eliminated entirely.

### When to Use

- Low-level µop breakpoints
- Conditional breakpoints based on VM state
- Quick-and-dirty debugging of specific µop sequences

## Level 4: VmTrace (µop-level Logging)

When `state.Trace` is set to a `TextWriter`, the compiled delegate emits a trace
line before each µop:

```
   0 load_arg       text="Load arg(0)"    depth=0  fb=0
   1 load_arg       text="Load arg(1)"    depth=1  fb=0
   2 add            text="Add(Int64)"     depth=0  fb=0
   3 return         text="Return"         depth=1  fb=0
```

### Enabling

```csharp
state.Trace = Console.Error; // stderr
// or
state.Trace = new StringWriter(); // capture to string
```

### Trace Format

| Column | Width | Description |
|--------|-------|-------------|
| PC | 4 | µop index |
| Opcode | variable | Short opcode name |
| `text=` | variable | Source description from lowering |
| `depth=` | 2 | Ring register depth (eval stack depth) |
| `fb=` | 2 | Frame base |

### CommentOp Markers

The emitter can insert comment markers in the trace:

```csharp
// In the emitter:
ctx.CommentOp("; loop header");
// Generates trace: "   ; loop header"
```

These generate zero actual code — only the trace comment.

### Test Trace Writer

In tests, use `TestTraceWriter`:

```csharp
state.Trace = new TestTraceWriter(); // routes to Console.Error
```

Visible in TUnit via `--show-stderr`:

```bash
dotnet run --project Poly.Tests/Poly.Tests.csproj -- --show-stderr
```

## Tracing the VM (System.Diagnostics.Activity)

`VmTracer` (`src/Poly.Interpretation/Vm/VmTracer.cs`) exposes one `ActivitySource`,
`Poly.Interpretation.Vm`, so tests and agents can see what a simulation did.
`VmTracer.SourceName` is the public source name for a host to subscribe to.

### Capturing a trace

A host subscribes a standard `ActivityListener` to `VmTracer.SourceName`
(`Poly.Interpretation.Vm`). Tracing turns on only when `StartActivity` returns an
Activity with `IsAllDataRequested` true (`AllData` or `AllDataAndRecorded`); a
listener returning only `PropagationData` gets no statement/call events and the
VM stays on its untraced path. A VM run follows normal `Activity.Current`
parenting: nested under another VM/simulation activity, or under any ambient
Activity otherwise. In tests, `VmTraceCapture` wraps the listener and returns
`None` outside its own `AsyncLocal` test context so parallel tests stay isolated:

```csharp
using var capture = VmTraceCapture.Start();
using var result = CSharpInterpreter.Execute(program);
Console.WriteLine(capture.Dump());
```

With no listener the VM stays on its untraced call path (`VmState.TraceActive` is
false) and its statement hook stays null; the emitter emits no tracing code, and
`CompilationMode.NoDebug` never creates trace activities. One `vm.run` root
Activity is started per traced Normal-mode VM run. The shape is:

| Activity / event | Tags |
|------------------|-------|
| `vm.run` | `element.path` inherited from the enclosing simulation operation, when present |
| `vm.call` child | `method` (name or `<lambda>`), `arg.<parameter>` frame words, inherited `element.path` |
| `statement` event | `node.kind` (type name), `node.id`, `source.position` (`line:column` from the node's `Location`), operation `element.path` when inside a simulation, `local.<name>` for decoded root-frame locals |

Nodes do not carry per-node ElementPath. In a domain simulation the
`element.path` tag is the operation-level `Entity.Method` path inherited from
`ModuleInstanceExecutor`.

A thrown exception marks the call and run Activities with `ActivityStatusCode.Error`
and adds an `exception` event tagged `exception.type` and `exception.message`;
the exception still propagates unchanged.

Tracing composes with `VmDebugger`: the tracer keeps a separate hook beside
`VmState.DebugHook`, read by the emitted statement guard as the stored internal
combined hook, so both observe the same run without clobbering each other and
`DebugHook` remains the debugger's own hook. Hook-guarded frame copies check
`FP + FrameSlotHighWater <= slots.Length` and fail closed with
`VmStackOverflowException` instead of an index error. A callable frame's locals
start after `VmCall.ArgumentSlots`, so a hook frame copy never overwrites the
callee's argument/result word; at the root, `Interpreter.TryCompileCore` always
passes the root parameter list (even an empty one) to the emitter, so a
zero-parameter body reserves slot 0 and parks the stack pointer past the root
frame. `VmValueStack.Limit` keeps the pool capacity (master's bound) as the normal
call-frame bound, with the backing array rented extra `UnwindReserve` slots for
unwind only; a depth refusal opens `Limit` to the whole array so a guest
action-scope rollback can complete and restore touched objects, and
`VmValueStack.Reset`/`Interpreter.RunDelegate` restore the normal limit
(`VmIterator.RunBody` restores a reserve it opened when the host enumerates a
returned iterator outside a run); a rollback past the array still fails closed.

### Domain simulations

`ModuleInstanceExecutor` emits `module.invoke` and `module.create` Activities on
the same `Poly.Interpretation.Vm` source, tagged with `kind`, `entity`, `method`
and `element.path` (`Entity.Method`). The VM's `vm.run` and its call/statement
children nest under the operation Activity, so every statement event in a
simulation carries the operation's `element.path` as well.

### Test helper

Use `VmTraceCapture` (`src/Poly.Tests/TestHelpers/VmTraceCapture.cs`) in tests:

```csharp
using var capture = VmTraceCapture.Start();
using var exec = CSharpInterpreter.Execute(program);

Console.WriteLine(capture.Dump()); // indented Activity / event / tag tree
```

`VmTraceCapture` adds an `ActivityListener` for `Poly.Interpretation.Vm` and
gates sampling with an `AsyncLocal` capture marker so parallel tests never
capture each other's activities or enable tracing in another test's context. `capture.Activities` and
`capture.All` expose the typed tree (`TracedActivity`, `TracedEvent`, `TracedTag`)
for assertions on names, tag values and `ElementPath`; `ToString()` returns the
same indented dump as `Dump()`.

## Configuring Compilation Mode

```csharp
// With debug hooks (Normal mode — default)
VmProgram program = Interpreter.Compile(node, CompilationMode.Normal);

// Maximum speed (NoDebug mode — no hooks at all)
VmProgram program = Interpreter.Compile(node, CompilationMode.NoDebug);
```

The mode is set at compile time and cannot be changed at runtime. Choose:
- `Normal` for development, debugging, and testing
- `NoDebug` for production and benchmarks

## Suspend and Resume

The VM supports suspend/resume for breakpoints, await, and yield:

```csharp
// Execute and check for suspension
using var exec = Interpreter.Execute(program);
if (exec.IsSuspended)
{
    // State is fully preserved
    var state = exec.State;
    Console.WriteLine($"Suspended at node: {state.CurrentAstNode?.Kind}");

    // Resume with new arguments
    using var resumed = exec.Resume(newArgs);
    var result = resumed.GetValue<int>();
}
```

### Suspend Mechanics

1. The compiled delegate sets `state.Status = InterpreterStatus.Suspended`
2. The delegate captures `state.FramePos` and `state.ProgramCounter`
3. Control returns to the caller via the normal return path
4. On resume, `Interpreter.Resume` sets status to `Resuming`
5. The preamble re-reads `FramePos` and dispatches to the saved PC

### Best Practices

- Always dispose `ExecutionResult` (it disposes the pooled stack)
- On resume, the original `ExecutionResult` transfers ownership of `VmState`
  to the new result — don't use the original result after calling `Resume()`
- Check `IsSuspended` before calling `Resume()`
- Use `CurrentAstNode` or `CurrentNodeId` for symbolic suspend location
