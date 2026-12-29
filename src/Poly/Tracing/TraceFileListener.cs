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
/// optionally the VM source) and one summary line naming the slowest spans at disposal.
/// Every write goes to the trace file, never stdout. Reading the file while a long-lived
/// <c>poly mcp</c> process runs sees each span as soon as it stops.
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
    private readonly List<SpanSummary> _slowest = [];
    private readonly string _path;
    private long _count;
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

    public static TraceFileListener? Create(string path, bool includeVm, TextWriter stderr) {
        FileStream? fileLock = null;
        StreamWriter? writer = null;
        try {
            // Readers may open the trace file at any time (FileShare.ReadWrite on the data file), but
            // an OS-held exclusive handle on a deterministic lock path stops a second writer before it
            // can truncate the file. FileShare.None is enforced across processes on Windows and Unix.
            var lockKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..24];
            var lockPath = Path.Combine(Path.GetTempPath(), $"poly-trace-{lockKey}.lock");
            fileLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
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
                var line = JsonSerializer.Serialize(new SpanLine(
                    activity.DisplayName,
                    activity.TraceId.ToHexString(),
                    activity.SpanId.ToHexString(),
                    activity.ParentSpanId == default ? null : activity.ParentSpanId.ToHexString(),
                    activity.Kind.ToString(),
                    activity.StartTimeUtc.ToString("O", CultureInfo.InvariantCulture),
                    Math.Round(activity.Duration.TotalMilliseconds, 3),
                    activity.Status == ActivityStatusCode.Error ? "error" : "ok",
                    activity.StatusDescription,
                    tags,
                    events.Count == 0 ? null : events), _json);
                _writer.WriteLine(line);
                _count++;
                _slowest.Add(new SpanSummary(activity.DisplayName, activity.TraceId.ToHexString(), activity.SpanId.ToHexString(),
                    Math.Round(activity.Duration.TotalMilliseconds, 3), activity.ParentSpanId == default ? null : activity.ParentSpanId.ToHexString()));
                if (_slowest.Count > 64) {
                    _slowest.Sort(static (left, right) => right.DurationMs.CompareTo(left.DurationMs));
                    _slowest.RemoveRange(12, _slowest.Count - 12);
                }
            }
            catch (Exception ex) {
                _writeFailed = true;
                _stderr.WriteLine($"poly: tracing could not write trace file '{_path}': {ex.Message}");
            }
        }
    }

    public void Dispose() {
        _listener.Dispose();
        lock (_gate) {
            if (_disposed)
                return;
            _disposed = true;
            try {
                _slowest.Sort(static (left, right) => right.DurationMs.CompareTo(left.DurationMs));
                var slowest = _slowest.Take(10).ToList();
                var summary = JsonSerializer.Serialize(new SummaryLine(_count, slowest), _json);
                _writer.WriteLine(summary);
                _writer.Flush();
            }
            catch (Exception ex) {
                _stderr.WriteLine($"poly: tracing could not finish trace file '{_path}': {ex.Message}");
            }
            finally {
                _writer.Dispose();
                _lock.Dispose();
            }
        }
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
        string? Parent);

    private sealed record SummaryLine(long SpanCount, List<SpanSummary> Slowest) {
        public string Type => "summary";
    }
}
