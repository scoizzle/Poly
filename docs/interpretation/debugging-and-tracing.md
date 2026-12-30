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

## Opt-in tool and compile tracing (ActivitySource)

Poly's CLI and MCP tools emit coarse `System.Diagnostics.Activity` spans on the
built-in `ActivitySource` named **`Poly.Tracing`** (`Poly.Diagnostics.PolyTracing.SourceName`).
Tracing is off by default in every build, including Release. With no listener attached,
each instrumentation site checks `HasListeners()` and allocates nothing.

### Enabling

Enable it for one command or a whole agent session:

```bash
# CLI option (usable before or after the subcommand)
poly check domain.poly --trace
poly --trace build ./domains --out ./poly-out

# Environment variable (also works when an agent launches `poly mcp`)
POLY_TRACE=1 poly mcp

# Choose the trace file explicitly (implies tracing)
poly build ./domains --out ./poly-out --trace-file ./traces/build.jsonl
POLY_TRACE=1 POLY_TRACE_FILE=./traces/mcp.jsonl poly mcp
```

With `--trace` or `POLY_TRACE=1` and no file or OTLP endpoint, spans are written to
`poly-trace-<pid>.jsonl` under the per-user local application data directory
(`~/Library/Application Support/poly/traces` on macOS, `$XDG_DATA_HOME/poly/traces` on Unix,
`%LOCALAPPDATA%\poly\traces` on Windows, with the temp directory as fallback), never the
current working directory; the path is printed once on
stderr. The filename is unique per process, so a concurrent `poly mcp` and CLI run do not share
a file. A trace file opened by one process is shared for reading only: writers take an exclusive
lock before truncating, and a second writer reports a warning on stderr and leaves the file intact.
The lock is a persistent per-trace-path file in the per-user `poly/locks` directory, named from a
hash of the full normalized trace path and held with `FileShare.None`; different trace paths use
different lock files and never block each other, and lock files are never deleted so an unlink
cannot reopen a collision race between two writers. Tracing output is never written to stdout;
MCP stdio stays clean.

The existing VM stmt/call/statement tracing on `Poly.Interpretation.Vm` is **not**
subscribed by the tracing switches above. Enable it separately with `--trace-vm` or
`POLY_TRACE_VM=1` alongside tracing, for example:

```bash
poly simulate ./domains --steps @scenario.json --trace --trace-vm
POLY_TRACE=1 POLY_TRACE_VM=1 OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317 poly mcp
```

### Exporting to the Aspire dashboard over OTLP

The `poly` host (`src/Poly/Poly.csproj`) references the OpenTelemetry SDK and OTLP
exporter; core module projects never reference them. When tracing is enabled and the
standard OpenTelemetry variables configure an OTLP exporter (`OTEL_EXPORTER_OTLP_ENDPOINT`,
`OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` or `OTEL_TRACES_EXPORTER=otlp`), spans are also sent
over OTLP (gRPC by default; `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf` is supported by the
exporter). Short-lived CLI processes force-flush the exporter before exiting. A trace file
is not written by default when OTLP is configured; add `--trace-file <path>` to write both.

Start the standalone Aspire dashboard and point Poly at its OTLP endpoint:

```bash
docker run --rm -it -p 18888:18888 -p 4317:4317 \
  -e DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS=true \
  mcr.microsoft.com/dotnet/aspire-dashboard:latest

export POLY_TRACE=1
export OTEL_SERVICE_NAME=poly
export OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317
export OTEL_EXPORTER_OTLP_PROTOCOL=grpc

poly build ./domains --out ./poly-out
```

Open the dashboard at `http://localhost:18888` and select **Traces**. OTLP export works
for a short-lived CLI command and for `poly mcp`, whose tool calls appear as independent
root traces. `OTEL_TRACES_EXPORTER` is a comma-separated list: OTLP is used only when that
variable is absent or includes `otlp` (so `none` or `console` disables OTLP even with an
endpoint set), and `OTEL_SDK_DISABLED=true` also disables OTLP.

### Reading the trace file

The trace file works without a dashboard. Each completed span is one JSON line:

```json
{"name":"compile.analysis.pass","traceId":"...","spanId":"...","parent":"...","kind":"Internal","startTime":"2026-12-29T22:50:01.6919510Z","durationMs":11.966,"status":"ok","tags":{"pass.name":"DomainStructuralDomainAnalyzer","domain":"shop"},"type":"span"}
```

Fields are `name`, `traceId`, `spanId`, `parent` (parent span id, absent for a root),
`kind`, `startTime`, `durationMs`, `status` (`ok` or `error`), an optional
`statusDescription`, `tags`, an optional `events` array (for example an `exception`
event with `exception.type` / `exception.message`), and `type: "span"`. Failures set
`status` to `error`.

A summary line with `type: "summary"` is written whenever a root span ends: one per CLI
command, and for a long-lived `poly mcp` one after each tool call while the process is still
running. A summary carries the root's `traceId`, `rootName` and `rootSpanId`, the trace's
`spanCount` and `totalMs`, the ten `slowest` spans with their `tags` (so `pass.name` and `domain`
are visible without joining against span lines), and `byName` totals:

```json
{"traceId":"...","rootName":"cli.check","rootSpanId":"...","spanCount":63,"totalMs":489.654,"slowest":[{"name":"compile.analysis.pass","traceId":"...","spanId":"...","durationMs":11.966,"tags":{"pass.name":"DomainStructuralDomainAnalyzer","domain":"shop"}}],"byName":[{"name":"compile.analysis.pass","count":24,"totalMs":180.2},{"name":"cli.check","count":1,"totalMs":489.654}],"type":"summary"}
```

`byName` is grouped by span name with `count` and `totalMs` (sum across all spans with that
name in the trace), sorted by total time. The summary `totalMs` is the root span's duration, not
the sum of nested spans; a trace still open at disposal gets a summary without
`rootName`/`rootSpanId` whose `totalMs` runs from the earliest span start to the latest span end.
With `--trace-vm`, statement events can make the file large
because each span line is flushed as it stops. Inspect the trace file directly:

```bash
# Show each summary line (one per root trace)
jq 'select(.type == "summary") | {rootName, spanCount, totalMs, slowest, byName}' <trace-file>

# Show the slowest compile stages
jq -r 'select(.type != "summary") | [.durationMs, .name, (.tags.domain // .tags["pass.name"] // .tags.command // .tags["tool.name"] // "")] | @tsv' <trace-file> \
  | sort -nr | head -15

# Find failed spans and exceptions
jq 'select(.status == "error") | {name, statusDescription, tags, events}' <trace-file>
```

### Span shape

| Span | Where | Useful tags |
|------|-------|-------------|
| `cli.<command>` (root) | Every CLI command (`check`, `build`, `simulate`, `mcp`, `refs`, `analyze`, `graph`, `conversions`, ...) | `command`, `exit_code`; status `error` on non-zero exit or exception |
| `mcp.<tool>` (root) | Every MCP `tools/call`, independent of the long-lived `cli.mcp` span | `tool.name`, `workspace`, `ok`, `error_code`, `findings`, `count`, `steps`, `format`, `bytes`; status `error` on failed call |
| `compile.workspace` | Directory/workspace compile | `documents`, `domains`, `target`, `failed` |
| `compile.document` | One document compile | `file`, `domain`, `produce`, `diagnostics`; status `error` on compile errors |
| `compile.parse`, `compile.resolve`, `compile.load`, `compile.evolve` | Header parse, DSL parse/resolve, library/session load, evolution gate | `uses`, `changes`, `library.count`, `cached`, `succeeded`, `diagnostics` |
| `compile.analysis` | Domain analysis (`DomainSession.Analyze`) | `domain`, `passes`, `diagnostics`; status `error` when analysis has errors |
| `compile.analysis.pass` | One child span per pass, emitted from `AnalysisResult.Telemetry.Passes` (no second timing) | `pass.name`, `domain` |
| `compile.lower` | Lowering a domain into the operation module | `domain`, `module.types`, `constraints.replaced` |
| `compile.module_analysis` / `compile.module_analysis.pass` | Lowered-module VM analysis and its passes | `module.types`, `passes`, `diagnostics`, `pass.name` |
| `compile.print` | Printing generated C# types/source | `domain`, `entity.count`, `type.count`, `files`, `characters` |
| `compile.generate` | Artifact contributors and workspace C#/project generation | `domain`, `contributors`, `files`, `workspace.units`, `workspace.files` |
| `simulate` | One CLI or MCP simulation scenario | `workspace`, `steps`, `steps.input`, `domains`, `step.results`, `failed_at`, `delivery.mode`; status `error` when a step fails |
| `query.impact` | `poly refs` / `poly_impact` query | `symbol`, `path`, `query`, `mode`, `status`, `project`, `references`, `projects`, `coverage.entries`; status `error` when unresolved |
| `query.analyze`, `query.conversions` | Code-inspection query | `path`, `language`, `findings`/`conversions`, `coverage.complete`, `coverage.entries`, `provider.count` |
| `query.graph`, `query.project`, `query.eval` | Project graph, MSBuild project evaluation, `poly eval` | `path`, `project`, `projects`, `edges`, `missing`, `documents`, `references`, `success`, `diagnostics` |

Spans stay coarse: one per command/tool, document, stage, analysis pass and query. No
span is created per AST node; statement/call detail remains on `Poly.Interpretation.Vm`
when separately enabled.

## Generated app tracing

Generated C# apps include a built-in `Poly.Runtime.PolyRuntimeTracing` helper in their
emitted `Poly.Runtime.cs`. It uses only the .NET `System.Diagnostics.ActivitySource`
and adds no package dependency to generated projects. The source name is
**`Poly.Generated`** (`PolyRuntimeTracing.SourceName`).

A host enables it with a standard `ActivityListener` or with OpenTelemetry:

```csharp
// OpenTelemetry (in the host, which owns the OTel package references)
tracing.AddSource("Poly.Generated");
```

| Span name | Helper | Tags |
|-----------|--------|------|
| `{entity}.{action}` | `TraceActionAsync` | `domain`, `entity`, `action` |
| `commit.{entity}` | `TraceCommitAsync` | `domain`, `entity`, `action="commit"`; wraps each save/unit-of-work save (`SaveChanges`), not necessarily the outer transaction commit |
| `call.{domain}.{entity}.{action}` | `TraceCrossDomainCallAsync` | `domain`, `entity`, `action` |
| `subscription.{entity}.{subscriptionId}` | `TraceSubscriptionAsync` | `domain`, `entity`, `action={subscriptionId}` |
| `outbox.drain` | `StartOutboxDrain` | `domain`, `entity`, `action={subscriptionId}` |

Generated handlers and workspace access adapters split into a non-async public
fast-path wrapper and an unchanged private async `*Core` method. The wrapper is
marked `AggressiveInlining` and evaluates
`PolyRuntimeTracing.IsEnabled() ? PolyRuntimeTracing.TraceActionAsync(domain, entity, action, ct, () => Core(...)) : Core(...)`
(and the matching `TraceCommitAsync` / `TraceCrossDomainCallAsync` /
`TraceSubscriptionAsync` for those paths). With no listener attached only the
false branch runs: the core task is returned directly with no scope, state
machine, try/finally, lambda or closure, and no allocation. The same fast-path
wrapper pattern wraps `HandlerSupport.SaveAsync` (its private core returns
`PolyRuntimeStorage.SaveAsync(...)` directly) and each cross-domain access-adapter
action, field and policy method; the workspace outbox drain and the synchronous
`Save` helper still use a single idiomatic `using var activity = ...` scope (the
generated helper/adapter has no user-named locals that could collide). No
generated local uses a `__activity` name.

The trace helper starts the activity inside its own async method and awaits the
body task inside `try`/`finally`, calls `activity.Complete(result)` to record
`outcome` (`success` or the failure kind name) and `ActivityStatusCode.Error` on
returned failures, and disposes the scope. If the body task throws, `finally`
disposes the scope: when the execution's `CancellationToken` is canceled it sets
`outcome="canceled"` and leaves the status unset; any other unhandled exception
sets `outcome="exception"` with `ActivityStatusCode.Error` and the fixed
description `exception`. No exception detail or event is recorded. Field values,
entity IDs and user text are never tagged. `IsEnabled()` checks
`Source.HasListeners()` inline; the synchronous `StartCommit`/`StartOutboxDrain`
helpers also check `Source.HasListeners()` and return the default scope with no
activity, so tracing allocates nothing when no listener is attached. Activity
parenting uses `Activity.Current` automatically.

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
