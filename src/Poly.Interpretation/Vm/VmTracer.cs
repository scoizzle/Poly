using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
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
/// is a single field check and its statement hook is null; the emitter emits no
/// tracing code for either mode, and <see cref="CompilationMode.NoDebug"/> never
/// creates trace activities.</summary>
public static class VmTracer {
    internal const string SourceName = "Poly.Interpretation.Vm";

    /// <summary>The VM's activity source. Listen with an
    /// <see cref="ActivityListener"/> to capture runs and statements.</summary>
    public static ActivitySource Source { get; } = new(SourceName);

    private static readonly AsyncLocal<bool> Attached = new();

    /// <summary>True while an <see cref="Attach"/> scope is active in the current
    /// execution context, so callers can tell an explicit trace session from an
    /// ambient framework listener.</summary>
    public static bool IsAttached => Attached.Value;

    /// <summary>Attaches the tracer for the current async flow. Pair it with an
    /// <see cref="ActivityListener"/> on <see cref="Source"/>; the tracer emits
    /// nothing (and the VM takes its plain DebugHook null check) until attached.
    /// Disposing the scope restores the previous attachment.</summary>
    public static IDisposable Attach() {
        var previous = Attached.Value;
        Attached.Value = true;
        return new AttachScope(previous);
    }

    private sealed class AttachScope(bool previous) : IDisposable {
        private int _disposed;

        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Attached.Value = previous;
        }
    }

    internal static bool IsEnabled() => Attached.Value && Source.HasListeners();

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
        var tags = new ActivityTagsCollection();
        string? elementPath = null;
        if (Activity.Current?.GetTagItem("element.path") is string parentPath && parentPath.Length > 0) {
            elementPath = parentPath;
            tags.Add("element.path", parentPath);
        }
        var activity = Source.StartActivity("vm.run", ActivityKind.Internal, default(ActivityContext), tags);
        if (activity is null)
            return null;
        if (!activity.IsAllDataRequested) {
            activity.Dispose();
            return null;
        }
        state.TraceElementPath = elementPath;
        return activity;
    }

    internal static Action<Node, ReadOnlySpan<long>, VmManagedObjectHeap>? CreateStatementHook(VmState state) =>
        IsEnabled()
            ? (node, locals, heap) => OnStatement(state, node, locals, heap)
            : null;

    internal static void OnStatement(
        VmState state, Node node, ReadOnlySpan<long> locals, VmManagedObjectHeap heap) {
        var activity = Activity.Current;
        if (activity is null || activity.Source != Source || !IsEnabled())
            return;
        var facts = NodeFacts.For(node);
        var tags = new ActivityTagsCollection {
            ["node.kind"] = facts.Kind,
            ["node.id"] = node.Id.Value,
        };
        if (facts.Position is { } position)
            tags.Add("source.position", position);
        if (facts.ElementPath is { } path)
            tags.Add("element.path", path);
        else if (state.TraceElementPath is { Length: > 0 } inherited)
            tags.Add("element.path", inherited);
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

    internal static void CallFaulted(Activity? activity, Exception exception) =>
        RecordException(activity, exception);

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

    internal static void ExitRun(Activity activity) => activity.Dispose();

    private sealed record NodeFacts(string Kind, string? Position, string? ElementPath) {
        private static readonly ConcurrentDictionary<Type, NodeReader> Readers = new();

        public static NodeFacts For(Node node) {
            var kind = node.GetType().Name;
            var reader = Readers.GetOrAdd(node.GetType(), static type => NodeReader.For(type));
            string? elementPath = null;
            string? position = null;
            try {
                elementPath = reader.ReadElementPath(node);
                position = reader.ReadPosition(node);
            }
            catch {
                // A node getter that throws must not alter VM semantics.
            }
            position ??= PositionFromNodeId(node.Id);
            return new NodeFacts(kind, position, elementPath);
        }

        private static string? PositionFromNodeId(NodeId id) {
            var value = id.Value;
            var last = value.LastIndexOf('_');
            if (last <= 0 || last == value.Length - 1)
                return null;
            var second = value.LastIndexOf('_', last - 1);
            if (second < 0 || second == last - 1)
                return null;
            if (!int.TryParse(value.AsSpan(second + 1, last - second - 1), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var line)
                || !int.TryParse(value.AsSpan(last + 1), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var column)
                || line <= 0 || column <= 0)
                return null;
            return line.ToString(CultureInfo.InvariantCulture) + ":"
                + column.ToString(CultureInfo.InvariantCulture);
        }
    }

    private sealed class NodeReader {
        private static readonly NodeReader Empty = new(null, null);

        private readonly PropertyInfo? _elementPath;
        private readonly PropertyInfo? _position;
        private readonly PropertyInfo? _line;
        private readonly PropertyInfo? _column;

        private NodeReader(PropertyInfo? elementPath, PropertyInfo? position,
            PropertyInfo? line = null, PropertyInfo? column = null) {
            _elementPath = elementPath;
            _position = position;
            _line = line;
            _column = column;
        }

        public static NodeReader For(Type type) {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            var elementPath = type.GetProperty("ElementPath", flags);
            if (elementPath is not { CanRead: true } || elementPath.PropertyType != typeof(string))
                elementPath = null;

            PropertyInfo? line = null;
            PropertyInfo? column = null;
            PropertyInfo? position = null;
            foreach (var name in new[] { "Line", "Col", "Column" }) {
                var property = type.GetProperty(name, flags);
                if (property is null || !property.CanRead)
                    continue;
                if (property.PropertyType == typeof(int) || property.PropertyType == typeof(int?)) {
                    if (name == "Line")
                        line = property;
                    else
                        column ??= property;
                }
            }
            var positionProperty = type.GetProperty("Position", flags);
            if (positionProperty is { CanRead: true })
                position = positionProperty;
            if (elementPath is null && position is null && (line is null || column is null))
                return Empty;
            return new NodeReader(elementPath, position, line, column);
        }

        public string? ReadElementPath(Node node) =>
            _elementPath?.GetValue(node) as string;

        public string? ReadPosition(Node node) {
            if (_position?.GetValue(node) is { } position) {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
                var type = position.GetType();
                var lineProperty = type.GetProperty("Line", flags);
                var columnProperty = type.GetProperty("Column", flags)
                    ?? type.GetProperty("Col", flags);
                if (lineProperty?.GetValue(position) is int line
                    && columnProperty?.GetValue(position) is int column)
                    return FormatPosition(line, column);
            }
            if (_line?.GetValue(node) is int directLine
                && _column?.GetValue(node) is int directColumn
                && directLine > 0 && directColumn > 0)
                return FormatPosition(directLine, directColumn);
            return null;
        }

        private static string FormatPosition(int line, int column) =>
            line.ToString(CultureInfo.InvariantCulture) + ":"
            + column.ToString(CultureInfo.InvariantCulture);
    }
}