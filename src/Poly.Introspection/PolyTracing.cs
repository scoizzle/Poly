using System.Diagnostics;

namespace Poly.Diagnostics;

/// <summary>
/// Opt-in, coarse-grained activity tracing for Poly's commands, tools and compile stages.
/// The source is <see cref="SourceName"/>; no listener means <see cref="IsEnabled"/> is false and
/// call sites allocate nothing. The host composes the listeners (OTLP and/or trace file).
/// </summary>
public static class PolyTracing {
    public const string SourceName = "Poly.Tracing";

    public static ActivitySource Source { get; } = new(SourceName);

    public static bool IsEnabled => Source.HasListeners();

    public static Activity? Start(string name) =>
        Source.HasListeners() ? Source.StartActivity(name) : null;

    public static Activity? Start(string prefix, string name, string tagKey, string tagValue) {
        if (!Source.HasListeners())
            return null;
        var activity = Source.StartActivity(string.Concat(prefix, name));
        activity?.SetTag(tagKey, tagValue);
        return activity;
    }

    public static RootScope StartRoot(string name) {
        if (!Source.HasListeners())
            return default;
        var previous = Activity.Current;
        Activity.Current = null;
        var activity = Source.StartActivity(name);
        if (activity is null) {
            Activity.Current = previous;
            return default;
        }
        return new RootScope(activity, previous, restore: true);
    }

    public static RootScope StartRoot(string prefix, string name, string tagKey, string tagValue) {
        if (!Source.HasListeners())
            return default;
        var previous = Activity.Current;
        Activity.Current = null;
        var activity = Source.StartActivity(string.Concat(prefix, name));
        if (activity is null) {
            Activity.Current = previous;
            return default;
        }
        activity.SetTag(tagKey, tagValue);
        return new RootScope(activity, previous, restore: true);
    }

    public static void Tag(Activity? activity, string key, object? value) => activity?.SetTag(key, value);

    public static void RecordError(Activity? activity, string? description = null) {
        if (activity is null)
            return;
        if (string.IsNullOrEmpty(description))
            activity.SetStatus(ActivityStatusCode.Error);
        else
            activity.SetStatus(ActivityStatusCode.Error, description);
    }

    public static void RecordException(Activity? activity, Exception exception) {
        ArgumentNullException.ThrowIfNull(exception);
        if (activity is null)
            return;
        var type = exception.GetType().FullName ?? exception.GetType().Name;
        activity.SetStatus(ActivityStatusCode.Error, exception.Message);
        activity.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection {
            ["exception.type"] = type,
            ["exception.message"] = exception.Message,
        }));
    }

    /// <summary>
    /// Emits one child activity per analysis pass from the existing
    /// <see cref="Poly.AbstractSyntax.Analysis.AnalysisResult.Telemetry"/> timings, reusing those
    /// measurements rather than timing the passes a second time. Does nothing when
    /// <paramref name="parent"/> is null (tracing off or unsampled).
    /// </summary>
    public static void EmitPassSpans(
        Activity? parent,
        string name,
        IEnumerable<(string PassName, TimeSpan Elapsed)> passes,
        string? domain = null) {
        if (parent is null || !Source.HasListeners())
            return;
        var cursor = new DateTimeOffset(parent.StartTimeUtc, TimeSpan.Zero);
        foreach (var (passName, elapsed) in passes) {
            var start = cursor;
            var end = start + (elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed);
            cursor = end;
            var tags = new ActivityTagsCollection { ["pass.name"] = passName };
            if (!string.IsNullOrEmpty(domain))
                tags["domain"] = domain;
            var pass = Source.StartActivity(name, ActivityKind.Internal, parent.Context, tags, links: null, startTime: start);
            if (pass is null)
                continue;
            pass.SetEndTime(end.UtcDateTime);
            pass.Dispose();
        }
    }

    /// <summary>Starts a root activity while preserving the ambient current activity for the caller.</summary>
    public readonly struct RootScope : IDisposable {
        private readonly Activity? _activity;
        private readonly Activity? _previous;
        private readonly bool _restore;

        internal RootScope(Activity? activity, Activity? previous, bool restore) {
            _activity = activity;
            _previous = previous;
            _restore = restore;
        }

        public Activity? Activity => _activity;

        public void Dispose() {
            _activity?.Dispose();
            if (_restore)
                Activity.Current = _previous;
        }
    }
}
