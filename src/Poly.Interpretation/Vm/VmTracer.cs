using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation.Vm;

/// <summary>Activity-based trace of VM runs on the <c>Poly.Interpretation.Vm</c>
/// <see cref="ActivitySource"/>. A listener attached to <see cref="Source"/>
/// receives one <c>vm.run</c> root per Normal-mode run, a <c>vm.call</c> child
/// per VM method or lambda call, a <c>statement</c> event per statement with
/// node and decoded-local tags, and an <c>exception</c> event with Error status
/// when a run or call throws. With no listener or attachment the VM's call gate
/// stays on the untraced path and its statement hook is null; the emitter emits no
/// tracing code for either mode, and <see cref="CompilationMode.NoDebug"/> never
/// creates trace activities.</summary>
public static class VmTracer {
    /// <summary>The VM activity source name. Hosts subscribe an
    /// <see cref="ActivityListener"/> to this name.</summary>
    public const string SourceName = "Poly.Interpretation.Vm";

    /// <summary>The VM's activity source. Domain simulations emit their
    /// <c>module.invoke</c>/<c>module.create</c> activities here too, with the
    /// VM run nested underneath.</summary>
    public static ActivitySource Source { get; } = new(SourceName);

    internal static bool IsEnabled() => Source.HasListeners();

    private sealed record CallableInfo(string Name, string[] ParameterNames, bool HasReceiver);

    private static readonly ConditionalWeakTable<Action<VmState>, CallableInfo> Callables = new();

    internal static void RegisterCallable(
        Action<VmState> function, Node key, IReadOnlyList<Parameter> parameters, bool hasReceiver) =>
        RegisterCallable(
            function, TraceNameOf(key),
            parameters.Select(static parameter => parameter.Name).ToArray(), hasReceiver);

    internal static void RegisterCallable(
        Action<VmState> function, string name, string[] parameterNames, bool hasReceiver) =>
        Callables.AddOrUpdate(function, new CallableInfo(name, parameterNames, hasReceiver));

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
        // A run is a root trace unless it is nested under another VM/simulation
        // activity. Starting a new root with an empty parent id avoids attaching
        // to an unrelated ambient framework Activity (such as the test host's
        // ActivityCollector), which would otherwise force recording on hosts
        // that listen to every ActivitySource.
        var activity = underOwnActivity
            ? Source.StartActivity("vm.run", ActivityKind.Internal)
            : Source.StartActivity("vm.run", ActivityKind.Internal, parentId: string.Empty);
        if (activity is null)
            return null;
        if (!activity.IsAllDataRequested) {
            activity.Dispose();
            return null;
        }
        if (elementPath is not null)
            activity.SetTag("element.path", elementPath);
        state.TraceElementPath = elementPath;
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
        if (node.Id.TryGetPosition(out var line, out var column))
            tags.Add("source.position",
                line.ToString(CultureInfo.InvariantCulture) + ":" + column.ToString(CultureInfo.InvariantCulture));
        if (state.TraceElementPath is { Length: > 0 } elementPath)
            tags.Add("element.path", elementPath);
        // The program's debug layout describes the root frame; a nested call
        // frame has its own slot offsets and no retained layout, so decoding it
        // with the root layout would name the wrong slots.
        if (state.FramePos == 0) {
            foreach (var (name, value) in VmLocalDecoder.GetLocals(state.Program, locals, heap))
                tags.Add("local." + name, value.ToString(CultureInfo.InvariantCulture));
        }
        activity.AddEvent(new ActivityEvent("statement", tags: tags));
    }

    internal static Activity? EnterCall(VmState state, Action<VmState> function, ReadOnlySpan<long> args) {
        if (!IsEnabled())
            return null;
        var info = Callables.TryGetValue(function, out var registered) ? registered : null;
        var tags = new ActivityTagsCollection {
            ["method"] = info?.Name ?? "<call>",
        };
        if (state.TraceElementPath is { Length: > 0 } elementPath)
            tags.Add("element.path", elementPath);
        var offset = info?.HasReceiver == true ? 1 : 0;
        var names = info?.ParameterNames;
        for (var i = offset; i < args.Length; i++) {
            var index = i - offset;
            var name = names is not null && index < names.Length && !string.IsNullOrEmpty(names[index])
                ? names[index]
                : "arg" + index.ToString(CultureInfo.InvariantCulture);
            tags.Add("arg." + name, args[i].ToString(CultureInfo.InvariantCulture));
        }
        var activity = Source.StartActivity("vm.call", ActivityKind.Internal, default(ActivityContext), tags);
        if (activity is not null && !activity.IsAllDataRequested) {
            activity.Dispose();
            return null;
        }
        return activity;
    }

    internal static bool RecordFault(Activity? activity, Exception exception) {
        RecordException(activity, exception);
        return false;
    }

    internal static void ExitCall(Activity? activity) => activity?.Dispose();

    internal static void RecordException(Activity? activity, Exception exception) {
        if (activity is null)
            return;
        activity.SetStatus(ActivityStatusCode.Error, exception.Message);
        activity.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection {
            ["exception.type"] = exception.GetType().FullName ?? exception.GetType().Name,
            ["exception.message"] = exception.Message,
        }));
    }

    internal static void ExitRun(VmState state, Activity activity) {
        state.TraceHook = null;
        state.TraceElementPath = null;
        activity.Dispose();
    }
}
