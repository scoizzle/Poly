using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation.Vm;

/// <summary>Per-execution VM trace options. The default is structure-only: no raw
/// domain values or exception messages are emitted. A host opts in for one execution
/// or one host instance through <see cref="VmState.TraceOptions"/> (or the
/// <c>ModuleInstanceExecutor</c> constructor); there is no process-global or
/// <c>AsyncLocal</c> opt-in.</summary>
public sealed record VmTraceOptions {
    /// <summary>When false (default), <c>local.*</c>, <c>arg.*</c>, <c>return</c>,
    /// <c>exception.message</c> and <c>failure.message</c> tags and status descriptions
    /// are omitted. When true, those raw values and messages are emitted.</summary>
    public bool IncludeValues { get; init; }
}

/// <summary>Activity-based trace of VM runs on the <c>Poly.Interpretation.Vm</c>
/// <see cref="ActivitySource"/>. A listener attached to <see cref="Source"/>
/// receives one <c>vm.run</c> root per Normal-mode run, a <c>vm.call</c> child
/// per VM method or lambda call, a <c>statement</c> event per statement, and an
/// <c>exception</c> event with Error status when a run or call throws. Traces are
/// structure-only by default (<see cref="VmTraceOptions.IncludeValues"/> is false):
/// structural tags and events (<c>node.kind</c>, <c>node.id</c>,
/// <c>source.position</c>, <c>element.path</c>, <c>method</c>, <c>exception.type</c>,
/// <c>vm.run</c>/<c>vm.call</c>/<c>statement</c>) are always emitted, while raw
/// decoded locals, arguments, return words and exception messages require a per-host
/// or per-execution <see cref="VmTraceOptions"/> opt-in. With no listener the VM's
/// call gate stays on the untraced path and its statement hook is null; the emitter
/// emits no tracing code for either mode, and <see cref="CompilationMode.NoDebug"/>
/// never creates trace activities.</summary>
public static class VmTracer {
    /// <summary>The VM activity source name. Hosts subscribe an
    /// <see cref="ActivityListener"/> to this name.</summary>
    public const string SourceName = "Poly.Interpretation.Vm";

    /// <summary>The VM's activity source. Domain simulations emit their
    /// <c>module.invoke</c>/<c>module.create</c> activities here too, with the
    /// VM run nested underneath.</summary>
    public static ActivitySource Source { get; } = new(SourceName);

    internal static bool IsEnabled() => Source.HasListeners();

    /// <summary>A traced callable: its name, parameter names, receiver slot, the frame layout
    /// the tracer decodes its statements' locals with, and whether a call leaves a value.</summary>
    internal sealed record CallableInfo(
        string Name, string[] ParameterNames, bool HasReceiver,
        IReadOnlyList<VariableLayout> Locals, bool ProducesValue);

    /// <summary>A live traced call: the callee (null when unregistered) and the frame position
    /// its statements run at.</summary>
    internal readonly record struct TraceFrame(CallableInfo? Callable, int FramePos);

    private static readonly ConditionalWeakTable<Action<VmState>, CallableInfo> Callables = new();

    /// <summary>Keeps a compiled body's frame layout; <see cref="RegisterCallable(Action{VmState}, string, string[], bool, bool)"/>
    /// names the callable afterwards and keeps this layout.</summary>
    internal static void RecordFrameLayout(Action<VmState> function, IReadOnlyList<VariableLayout> locals) =>
        Callables.AddOrUpdate(function, new CallableInfo("<call>", [], false, locals, false));

    internal static void RegisterCallable(
        Action<VmState> function, Node key, IReadOnlyList<Parameter> parameters, bool hasReceiver, bool producesValue) =>
        RegisterCallable(
            function, TraceNameOf(key),
            parameters.Select(static parameter => parameter.Name).ToArray(), hasReceiver, producesValue);

    internal static void RegisterCallable(
        Action<VmState> function, string name, string[] parameterNames, bool hasReceiver, bool producesValue) {
        var locals = Callables.TryGetValue(function, out var recorded) ? recorded.Locals : [];
        Callables.AddOrUpdate(function, new CallableInfo(name, parameterNames, hasReceiver, locals, producesValue));
    }

    private static string TraceNameOf(Node key) => key switch {
        MethodDefinitionNode method => method.Name,
        ConstructorDefinitionNode => ".ctor",
        PropertyGetterDefinitionNode => "get",
        _ => "<callable>",
    };

    internal static Activity? StartRun(VmState state) {
        if (state.Program.Mode == CompilationMode.NoDebug || !IsEnabled())
            return null;
        var parent = Activity.Current;
        var underOwnActivity = parent is not null && parent.Source == Source;
        string? elementPath = underOwnActivity
            ? parent!.GetTagItem("element.path") as string
            : null;
        if (elementPath is { Length: 0 })
            elementPath = null;
        // A run follows normal Activity.Current parenting: nested under another VM
        // or simulation activity it becomes a child, and under any other ambient
        // Activity it follows that trace, as standard sampling decides.
        var activity = Source.StartActivity("vm.run", ActivityKind.Internal);
        if (activity is null)
            return null;
        if (!activity.IsAllDataRequested) {
            activity.Dispose();
            return null;
        }
        if (elementPath is not null)
            activity.SetTag("element.path", elementPath);
        state.TraceElementPath = elementPath;
        state.TraceRootFramePos = state.FramePos;
        state.TraceHook = (node, locals, heap) => OnStatement(state, node, locals, heap);
        return activity;
    }

    internal static void OnStatement(
        VmState state, Node node, ReadOnlySpan<long> locals, VmManagedObjectHeap heap) {
        var activity = Activity.Current;
        if (activity is null || activity.Source != Source || !IsEnabled())
            return;
        var tags = new ActivityTagsCollection {
            ["node.kind"] = node.GetType().Name,
            ["node.id"] = node.Id.Value,
        };
        if (node.Location is { Line: > 0 } location)
            tags.Add("source.position", FormatPosition(location.Line, location.Column));
        else if (node.Id.TryGetPosition(out var line, out var column))
            tags.Add("source.position", FormatPosition(line, column));
        if (state.TraceElementPath is { Length: > 0 } elementPath)
            tags.Add("element.path", elementPath);
        if (state.TraceOptions.IncludeValues && FrameLayout(state) is { } layout) {
            // Sibling scopes may reuse a name; the tag keeps the last one, never a duplicate key.
            foreach (var (name, value) in VmLocalDecoder.GetLocals(layout, locals, heap))
                tags["local." + name] = value.ToString(CultureInfo.InvariantCulture);
        }
        activity.AddEvent(new ActivityEvent("statement", tags: tags));
    }

    private static string FormatPosition(int line, int column) =>
        line.ToString(CultureInfo.InvariantCulture) + ":" + column.ToString(CultureInfo.InvariantCulture);

    /// <summary>The layout for the frame the statement runs in: the innermost traced call's,
    /// else the program's root layout. A frame no traced call or root run entered (an iterator
    /// body) has none, so its slots are never decoded under another frame's names.</summary>
    private static IReadOnlyList<VariableLayout>? FrameLayout(VmState state) {
        if (state.TraceFrames is { Count: > 0 } frames) {
            var top = frames.Peek();
            return top.FramePos == state.FramePos ? top.Callable?.Locals : null;
        }
        return state.FramePos == state.TraceRootFramePos
            ? (state.Program.DebugInfo as VmDebugInfo)?.Variables
            : null;
    }

    internal static Activity? EnterCall(VmState state, Action<VmState> function, ReadOnlySpan<long> args) {
        var info = Callables.TryGetValue(function, out var registered) ? registered : null;
        // Pushed whether or not the call is sampled: ExitCall pops it unconditionally.
        (state.TraceFrames ??= new Stack<TraceFrame>()).Push(
            new TraceFrame(info, VmCall.FramePointer(state.Stack.StackPointer)));
        if (!IsEnabled())
            return null;
        var tags = new ActivityTagsCollection {
            ["method"] = info?.Name ?? "<call>",
        };
        if (state.TraceElementPath is { Length: > 0 } elementPath)
            tags.Add("element.path", elementPath);
        if (state.TraceOptions.IncludeValues) {
            var offset = info?.HasReceiver == true ? 1 : 0;
            var names = info?.ParameterNames;
            for (var i = offset; i < args.Length; i++) {
                var index = i - offset;
                var name = names is not null && index < names.Length && !string.IsNullOrEmpty(names[index])
                    ? names[index]
                    : "arg" + index.ToString(CultureInfo.InvariantCulture);
                tags.Add("arg." + name, args[i].ToString(CultureInfo.InvariantCulture));
            }
        }
        var activity = Source.StartActivity("vm.call", ActivityKind.Internal, default(ActivityContext), tags);
        if (activity is not null && !activity.IsAllDataRequested) {
            activity.Dispose();
            return null;
        }
        return activity;
    }

    /// <summary>Tags the call with the value it returned, when the callee produces one and the
    /// host opted in to raw trace values.</summary>
    internal static void RecordReturn(VmState state, Activity? activity, long result) {
        if (!state.TraceOptions.IncludeValues || activity is null
            || state.TraceFrames is not { Count: > 0 } frames
            || frames.Peek().Callable is not { ProducesValue: true })
            return;
        activity.SetTag("return", result.ToString(CultureInfo.InvariantCulture));
    }

    internal static void ExitCall(VmState state, Activity? activity) {
        if (state.TraceFrames is { Count: > 0 } frames)
            frames.Pop();
        activity?.Dispose();
    }

    /// <summary>Records an exception on <paramref name="activity"/>: Error status and an
    /// <c>exception</c> event carrying <c>exception.type</c>; the status description and
    /// <c>exception.message</c> are included only when <paramref name="options"/> opts in to
    /// raw values. Does nothing when <paramref name="activity"/> is null.</summary>
    /// <param name="activity">The activity to mark; null when tracing was not sampled.</param>
    /// <param name="exception">The exception that ended the run or call.</param>
    /// <param name="options">The execution's trace options.</param>
    public static void RecordException(Activity? activity, Exception exception, VmTraceOptions options) {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(options);
        if (activity is null)
            return;
        if (options.IncludeValues)
            activity.SetStatus(ActivityStatusCode.Error, exception.Message);
        else
            activity.SetStatus(ActivityStatusCode.Error);
        var tags = new ActivityTagsCollection {
            ["exception.type"] = exception.GetType().FullName ?? exception.GetType().Name,
        };
        if (options.IncludeValues)
            tags["exception.message"] = exception.Message;
        activity.AddEvent(new ActivityEvent("exception", tags: tags));
    }

    internal static void ExitRun(VmState state, Activity activity) {
        state.TraceHook = null;
        state.TraceElementPath = null;
        state.TraceFrames?.Clear();
        activity.Dispose();
    }
}
