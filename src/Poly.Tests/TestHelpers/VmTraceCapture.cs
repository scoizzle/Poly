using System.Diagnostics;
using System.Globalization;
using System.Text;

using Poly.Interpretation.Vm;

namespace Poly.Tests.TestHelpers;

/// <summary>An <see cref="ActivityListener"/> scoped to the VM source for the
/// current test only. Sampling is gated on an <see cref="AsyncLocal{T}"/> capture
/// marker and returns <see cref="ActivitySamplingResult.None"/> outside this
/// test's context, so parallel tests cannot capture each other's activities or
/// turn on tracing for one another. No Attach call is involved: tracing follows
/// the standard Activity sampling decision (<c>IsAllDataRequested</c>). Call
/// <see cref="Dump"/> for an indented tree of activities, events and tags.</summary>
public sealed class VmTraceCapture : IDisposable {
    private static readonly AsyncLocal<VmTraceCapture?> Current = new();

    private readonly object _gate = new();
    private readonly ActivityListener _listener;
    private readonly VmTraceCapture? _previous;
    private readonly HashSet<string> _sourceNames;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _nextOrder;
    private bool _disposed;

    private sealed class Entry {
        public required string Key { get; init; }
        public required string? ParentKey { get; init; }
        public required string Name { get; init; }
        public required string Source { get; init; }
        public required string Kind { get; init; }
        public required string TraceId { get; init; }
        public required string SpanId { get; init; }
        public required long StartOrder { get; init; }
        public long StartTimestamp { get; set; }
        public ActivityStatusCode Status { get; set; }
        public string? StatusDescription { get; set; }
        public IReadOnlyList<TracedTag> Tags { get; set; } = [];
        public IReadOnlyList<TracedEvent> Events { get; set; } = [];
    }

    private VmTraceCapture(IEnumerable<ActivitySource> extraSources) {
        _sourceNames = new HashSet<string>(StringComparer.Ordinal) {
            VmTracer.SourceName,
        };
        foreach (var source in extraSources)
            _sourceNames.Add(source.Name);

        _previous = Current.Value;
        Current.Value = this;
        _listener = new ActivityListener {
            ShouldListenTo = source => _sourceNames.Contains(source.Name),
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => SampleForCurrent(),
            SampleUsingParentId = (ref ActivityCreationOptions<string> options) => SampleForCurrent(),
            ActivityStarted = OnActivityStarted,
            ActivityStopped = OnActivityStopped,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public static VmTraceCapture Start(params ActivitySource[] extraSources) => new(extraSources);

    private ActivitySamplingResult SampleForCurrent() =>
        ReferenceEquals(Current.Value, this)
            ? ActivitySamplingResult.AllDataAndRecorded
            : ActivitySamplingResult.None;

    private void OnActivityStarted(Activity activity) {
        if (!ReferenceEquals(Current.Value, this))
            return;
        lock (_gate) {
            if (_disposed)
                return;
            var traceId = activity.TraceId.ToString();
            var spanId = activity.SpanId.ToString();
            var key = traceId + ":" + spanId;
            string? parentKey = null;
            if (activity.Parent is { } parent) {
                var parentKeyCandidate = parent.TraceId.ToString() + ":" + parent.SpanId.ToString();
                if (_entries.ContainsKey(parentKeyCandidate))
                    parentKey = parentKeyCandidate;
            }
            _entries[key] = new Entry {
                Key = key,
                ParentKey = parentKey,
                Name = activity.OperationName,
                Source = activity.Source.Name,
                Kind = activity.Kind.ToString(),
                TraceId = traceId,
                SpanId = spanId,
                StartOrder = Interlocked.Increment(ref _nextOrder),
                StartTimestamp = activity.StartTimeUtc.Ticks,
            };
        }
    }

    private void OnActivityStopped(Activity activity) {
        var traceId = activity.TraceId.ToString();
        var spanId = activity.SpanId.ToString();
        var key = traceId + ":" + spanId;
        lock (_gate) {
            if (!_entries.TryGetValue(key, out var entry))
                return;
            entry.Status = activity.Status;
            entry.StatusDescription = activity.StatusDescription;
            entry.Tags = [.. activity.TagObjects.Select(tag => new TracedTag(tag.Key, tag.Value))];
            entry.Events = [.. activity.Events.Select(evt => new TracedEvent(
                evt.Name,
                [.. (evt.Tags ?? []).Select(tag => new TracedTag(tag.Key, tag.Value))],
                evt.Timestamp.UtcTicks))];
            entry.StartTimestamp = activity.StartTimeUtc.Ticks;
        }
    }

    public IReadOnlyList<TracedActivity> Activities => BuildTree();

    public IReadOnlyList<TracedActivity> All => [.. BuildTree().SelectMany(root => root.DescendantsAndSelf())];

    public string Dump() {
        var text = new StringBuilder();
        foreach (var root in Activities)
            Append(root, 0, text);
        return text.ToString();
    }

    public override string ToString() => Dump();

    private IReadOnlyList<TracedActivity> BuildTree() {
        lock (_gate) {
            var ordered = _entries.Values
                .OrderBy(entry => entry.StartTimestamp)
                .ThenBy(entry => entry.StartOrder)
                .ToList();
            var byKey = ordered.ToDictionary(entry => entry.Key, StringComparer.Ordinal);
            var children = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
            var roots = new List<Entry>();
            foreach (var entry in ordered) {
                if (entry.ParentKey is { } parentKey && byKey.ContainsKey(parentKey))
                    (children.TryGetValue(parentKey, out var list)
                        ? list
                        : children[parentKey] = []).Add(entry);
                else
                    roots.Add(entry);
            }
            return [.. roots.Select(root => Build(root))];

            TracedActivity Build(Entry entry) => new(
                entry.Name,
                entry.Source,
                entry.Kind,
                entry.TraceId,
                entry.SpanId,
                entry.ParentKey,
                entry.Status,
                entry.StatusDescription,
                entry.Tags,
                entry.Events,
                [.. children.TryGetValue(entry.Key, out var list)
                    ? list.Select(Build)
                    : Enumerable.Empty<TracedActivity>()],
                entry.StartTimestamp);
        }
    }

    private static void Append(TracedActivity activity, int depth, StringBuilder text) {
        var indent = new string(' ', depth * 2);
        text.Append(indent)
            .Append(activity.Name)
            .Append(" [").Append(activity.Kind).Append(']')
            .Append(" source=").Append(activity.Source)
            .Append(" span=").Append(activity.SpanId)
            .Append(" status=").Append(activity.Status);
        if (!string.IsNullOrEmpty(activity.StatusDescription))
            text.Append(" (").Append(activity.StatusDescription).Append(')');
        text.AppendLine();
        foreach (var tag in activity.Tags) {
            text.Append(indent).Append("  tag ")
                .Append(tag.Key).Append(" = ").Append(TracedTag.Format(tag.Value)).AppendLine();
        }
        // Events and child activities in the order they happened: an event before a child
        // that started at the same tick, each list keeping its own order.
        var eventIndex = 0;
        var childIndex = 0;
        while (eventIndex < activity.Events.Count || childIndex < activity.Children.Count) {
            if (childIndex == activity.Children.Count
                || (eventIndex < activity.Events.Count
                    && activity.Events[eventIndex].TimestampTicks <= activity.Children[childIndex].StartTicks)) {
                var evt = activity.Events[eventIndex++];
                text.Append(indent).Append("  event ").Append(evt.Name).AppendLine();
                foreach (var tag in evt.Tags) {
                    text.Append(indent).Append("    tag ")
                        .Append(tag.Key).Append(" = ").Append(TracedTag.Format(tag.Value)).AppendLine();
                }
            }
            else
                Append(activity.Children[childIndex++], depth + 1, text);
        }
    }

    public void Dispose() {
        lock (_gate) {
            if (_disposed)
                return;
            _disposed = true;
        }
        _listener.Dispose();
        if (ReferenceEquals(Current.Value, this))
            Current.Value = _previous;
    }
}

public sealed record TracedTag(string Key, object? Value) {
    internal static string Format(object? value) => value switch {
        null => "null",
        string text => text,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    public override string ToString() => $"{Key} = {Format(Value)}";
}

public sealed record TracedEvent(string Name, IReadOnlyList<TracedTag> Tags, long TimestampTicks = 0) {
    public object? Tag(string key) =>
        Tags.FirstOrDefault(tag => string.Equals(tag.Key, key, StringComparison.Ordinal))?.Value;
}

public sealed record TracedActivity(
    string Name,
    string Source,
    string Kind,
    string TraceId,
    string SpanId,
    string? ParentSpanId,
    ActivityStatusCode Status,
    string? StatusDescription,
    IReadOnlyList<TracedTag> Tags,
    IReadOnlyList<TracedEvent> Events,
    IReadOnlyList<TracedActivity> Children,
    long StartTicks = 0) {
    public object? Tag(string key) =>
        Tags.FirstOrDefault(tag => string.Equals(tag.Key, key, StringComparison.Ordinal))?.Value;

    public IEnumerable<TracedActivity> DescendantsAndSelf() {
        yield return this;
        foreach (var child in Children)
            foreach (var descendant in child.DescendantsAndSelf())
                yield return descendant;
    }
}