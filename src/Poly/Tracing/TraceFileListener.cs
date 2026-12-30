using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Poly.Diagnostics;
using Poly.Interpretation.Vm;

namespace Poly.Hosting.Tracing;

/// <summary>
/// Writes one JSON line per completed activity on <see cref="PolyTracing.SourceName"/> (and
/// optionally the VM source). A summary line is written for a trace when its root span stops, so
/// a long-lived <c>poly mcp</c> process emits one summary per tool call while it is still running;
/// any remaining trace is summarized at disposal. Every write goes to the trace file, never stdout.
/// </summary>
internal sealed class TraceFileListener : IDisposable {
    private static readonly JsonSerializerOptions _json = new() {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly ActivityListener _listener;
    private readonly StreamWriter _writer;
    private readonly FileStream _lock;
    private readonly TextWriter _stderr;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TraceState> _traces = new(StringComparer.Ordinal);
    private readonly string _path;
    private bool _disposed;
    private bool _writeFailed;

    private TraceFileListener(StreamWriter writer, FileStream fileLock, bool includeVm, string path, TextWriter stderr) {
        _writer = writer;
        _lock = fileLock;
        _path = path;
        _stderr = stderr;
        _listener = new ActivityListener {
            ShouldListenTo = source => source.Name == PolyTracing.SourceName
                || (includeVm && source.Name == VmTracer.SourceName),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = Write,
        };
    }

    /// <summary>
    /// Persistent lock file for a trace path: a hash of the full normalized path under the
    /// per-user <c>poly/locks</c> directory. Lock files are never deleted, so unlink/recreate
    /// races cannot let two writers lock different inodes for the same path.
    /// </summary>
    internal static string LockPathFor(string path) {
        var normalized = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
            normalized = normalized.ToUpperInvariant();
        var lockKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..24];
        return Path.Combine(HostTracingOptions.DefaultLockDirectory(), $"{lockKey}.lock");
    }

    public static TraceFileListener? Create(string path, bool includeVm, TextWriter stderr) {
        FileStream? fileLock = null;
        StreamWriter? writer = null;
        try {
            // A deterministic persistent lock held with FileShare.None stops a second writer on
            // every OS before it can truncate the data file; the data file itself stays readable
            // by concurrent readers (FileShare.ReadWrite). Different trace paths hash to
            // different lock files and never block each other.
            var lockPath = LockPathFor(path);
            Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
            var lockOptions = new FileStreamOptions {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
            };
            fileLock = new FileStream(lockPath, lockOptions);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) {
                AutoFlush = true,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
            writer?.Dispose();
            fileLock?.Dispose();
            stderr.WriteLine($"poly: tracing could not open trace file '{path}': {ex.Message}");
            return null;
        }

        var result = new TraceFileListener(writer, fileLock, includeVm, path, stderr);
        ActivitySource.AddActivityListener(result._listener);
        return result;
    }

    private void Write(Activity activity) {
        lock (_gate) {
            if (_disposed || _writeFailed)
                return;
            try {
                var tags = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var tag in activity.TagObjects)
                    tags[tag.Key] = tag.Value;
                var events = activity.Events
                    .Select(static item => new SpanEvent(
                        item.Name,
                        item.Tags?.ToDictionary(static tag => tag.Key, static tag => tag.Value, StringComparer.Ordinal)))
                    .ToList();
                var name = activity.DisplayName;
                var traceId = activity.TraceId.ToHexString();
                var spanId = activity.SpanId.ToHexString();
                var parent = activity.ParentSpanId == default ? null : activity.ParentSpanId.ToHexString();
                var durationMs = Math.Round(activity.Duration.TotalMilliseconds, 3);
                var line = JsonSerializer.Serialize(new SpanLine(
                    name,
                    traceId,
                    spanId,
                    parent,
                    activity.Kind.ToString(),
                    activity.StartTimeUtc.ToString("O", CultureInfo.InvariantCulture),
                    durationMs,
                    activity.Status == ActivityStatusCode.Error ? "error" : "ok",
                    activity.StatusDescription,
                    tags,
                    events.Count == 0 ? null : events), _json);
                _writer.WriteLine(line);

                if (!_traces.TryGetValue(traceId, out var state)) {
                    state = new TraceState();
                    _traces[traceId] = state;
                }
                state.SpanCount++;
                var endTimeUtc = activity.StartTimeUtc + activity.Duration;
                state.EarliestStartUtc = state.EarliestStartUtc is { } earliest && earliest <= activity.StartTimeUtc
                    ? earliest
                    : activity.StartTimeUtc;
                state.LatestEndUtc = state.LatestEndUtc is { } latest && latest >= endTimeUtc
                    ? latest
                    : endTimeUtc;
                state.Totals[name] = state.Totals.TryGetValue(name, out var existing)
                    ? (existing.Count + 1, Math.Round(existing.TotalMs + durationMs, 3))
                    : (1, durationMs);
                state.Slowest.Add(new SpanSummary(name, traceId, spanId, durationMs, parent, tags));
                if (state.Slowest.Count > 64) {
                    state.Slowest.Sort(static (left, right) => right.DurationMs.CompareTo(left.DurationMs));
                    state.Slowest.RemoveRange(12, state.Slowest.Count - 12);
                }
                if (parent is null) {
                    state.RootDurationMs = durationMs;
                    WriteSummaryLocked(traceId, state, name, spanId);
                    _traces.Remove(traceId);
                }
            }
            catch (Exception ex) {
                _writeFailed = true;
                _stderr.WriteLine($"poly: tracing could not write trace file '{_path}': {ex.Message}");
            }
        }
    }

    private void WriteSummaryLocked(string traceId, TraceState state, string? rootName, string? rootSpanId) {
        state.Slowest.Sort(static (left, right) => right.DurationMs.CompareTo(left.DurationMs));
        var slowest = state.Slowest.Take(10).ToList();
        var byName = state.Totals
            .Select(static pair => new NameTotal(pair.Key, pair.Value.Count, pair.Value.TotalMs))
            .OrderByDescending(static item => item.TotalMs)
            .ThenBy(static item => item.Name, StringComparer.Ordinal)
            .ToList();
        // A trace's total duration is its root span's duration, never the sum of nested spans.
        // A trace summarized at disposal without a root spans from the earliest start to the
        // latest end among its recorded spans.
        var totalMs = state.RootDurationMs
            ?? (state.EarliestStartUtc is { } start && state.LatestEndUtc is { } end
                ? Math.Round((end - start).TotalMilliseconds, 3)
                : 0);
        var summary = JsonSerializer.Serialize(
            new SummaryLine(traceId, rootName, rootSpanId, state.SpanCount, totalMs, slowest, byName), _json);
        _writer.WriteLine(summary);
    }

    public void Dispose() {
        _listener.Dispose();
        lock (_gate) {
            if (_disposed)
                return;
            _disposed = true;
            try {
                if (!_writeFailed) {
                    foreach (var (traceId, state) in _traces)
                        WriteSummaryLocked(traceId, state, rootName: null, rootSpanId: null);
                }
                _traces.Clear();
                _writer.Flush();
            }
            catch (Exception ex) {
                _stderr.WriteLine($"poly: tracing could not finish trace file '{_path}': {ex.Message}");
            }
            finally {
                try {
                    _writer.Dispose();
                }
                finally {
                    _lock.Dispose();
                }
            }
        }
    }

    private sealed class TraceState {
        public List<SpanSummary> Slowest { get; } = [];
        public Dictionary<string, (long Count, double TotalMs)> Totals { get; } = new(StringComparer.Ordinal);
        public long SpanCount { get; set; }
        public DateTime? EarliestStartUtc { get; set; }
        public DateTime? LatestEndUtc { get; set; }
        public double? RootDurationMs { get; set; }
    }

    private sealed record SpanLine(
        string Name,
        string TraceId,
        string SpanId,
        string? Parent,
        string Kind,
        string StartTime,
        double DurationMs,
        string Status,
        string? StatusDescription,
        Dictionary<string, object?> Tags,
        List<SpanEvent>? Events) {
        public string Type => "span";
    }

    private sealed record SpanEvent(string Name, Dictionary<string, object?>? Tags);

    private sealed record SpanSummary(
        string Name,
        string TraceId,
        string SpanId,
        double DurationMs,
        string? Parent,
        Dictionary<string, object?> Tags);

    private sealed record NameTotal(string Name, long Count, double TotalMs);

    private sealed record SummaryLine(
        string TraceId,
        string? RootName,
        string? RootSpanId,
        long SpanCount,
        double TotalMs,
        List<SpanSummary> Slowest,
        List<NameTotal> ByName) {
        public string Type => "summary";
    }
}
