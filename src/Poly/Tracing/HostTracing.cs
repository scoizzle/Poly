using System.Diagnostics;
using System.Text;

using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

using Poly.Diagnostics;
using Poly.Interpretation.Vm;

namespace Poly.Hosting.Tracing;

/// <summary>The parsed opt-in tracing switches: CLI options and POLY_* environment variables.</summary>
internal sealed record HostTracingOptions(
    bool Enabled,
    string? TraceFile,
    bool IncludeVm,
    bool UseOtlp,
    string ServiceName,
    bool TraceFileIsDefault = false) {
    public static HostTracingOptions Disabled { get; } = new(false, null, false, false, "poly");

    /// <summary>
    /// Per-user Poly data directory under local application data, falling back to the temp
    /// directory when no user directory is available.
    /// </summary>
    internal static string DefaultDataDirectory() {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
            root = Path.GetTempPath();
        return Path.Combine(root, "poly");
    }

    /// <summary>Directory for the default trace file (<c>poly/traces</c>).</summary>
    internal static string DefaultTraceDirectory() => Path.Combine(DefaultDataDirectory(), "traces");

    /// <summary>Directory for persistent per-trace-path lock files (<c>poly/locks</c>).</summary>
    internal static string DefaultLockDirectory() => Path.Combine(DefaultDataDirectory(), "locks");

    public static HostTracingOptions FromParseResult(
        System.CommandLine.ParseResult parseResult,
        System.CommandLine.Option<bool> trace,
        System.CommandLine.Option<string?> traceFile,
        System.CommandLine.Option<bool> traceVm,
        Func<string, string?>? environment = null) {
        var cliTrace = parseResult.GetResult(trace)?.GetValueOrDefault<bool>() ?? false;
        var cliFile = parseResult.GetResult(traceFile)?.GetValueOrDefault<string?>();
        if (string.IsNullOrWhiteSpace(cliFile))
            cliFile = null;
        var cliVm = parseResult.GetResult(traceVm)?.GetValueOrDefault<bool>() ?? false;
        return Create(cliTrace, cliFile, cliVm, environment);
    }

    public static HostTracingOptions Create(
        bool cliTrace,
        string? cliFile,
        bool cliVm,
        Func<string, string?>? environment = null,
        string? defaultTraceDirectory = null) {
        string? GetEnvironment(string key) =>
            environment is null ? Environment.GetEnvironmentVariable(key) : environment(key);
        var envTrace = Truthy(GetEnvironment("POLY_TRACE"));
        var envVm = Truthy(GetEnvironment("POLY_TRACE_VM"));
        var envFile = GetEnvironment("POLY_TRACE_FILE");
        if (string.IsNullOrWhiteSpace(envFile))
            envFile = null;
        var traceFile = cliFile ?? envFile;
        var includeVm = cliVm || envVm;
        var enabled = cliTrace || envTrace || traceFile is not null || includeVm;

        var sdkDisabled = string.Equals(GetEnvironment("OTEL_SDK_DISABLED")?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        var exporter = GetEnvironment("OTEL_TRACES_EXPORTER")?.Trim();
        var exporters = string.IsNullOrEmpty(exporter)
            ? []
            : exporter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var exporterAllowsOtlp = exporters.Length == 0
            || exporters.Any(static item => string.Equals(item, "otlp", StringComparison.OrdinalIgnoreCase));
        var endpoint = GetEnvironment("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT");
        if (string.IsNullOrWhiteSpace(endpoint))
            endpoint = GetEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT");
        var useOtlp = !sdkDisabled
            && exporterAllowsOtlp
            && (!string.IsNullOrWhiteSpace(endpoint)
                || exporters.Any(static item => string.Equals(item, "otlp", StringComparison.OrdinalIgnoreCase)));
        var traceFileIsDefault = false;
        if (enabled && traceFile is null && !useOtlp) {
            traceFile = Path.Combine(
                defaultTraceDirectory ?? DefaultTraceDirectory(),
                $"poly-trace-{Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)}.jsonl");
            traceFileIsDefault = true;
        }

        var service = GetEnvironment("OTEL_SERVICE_NAME");
        if (string.IsNullOrWhiteSpace(service))
            service = "poly";

        if (!enabled)
            return Disabled;
        return new HostTracingOptions(
            enabled,
            traceFile is null ? null : Path.GetFullPath(traceFile),
            includeVm,
            useOtlp,
            service,
            traceFileIsDefault);
    }

    private static bool Truthy(string? value) =>
        value?.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
}

/// <summary>
/// Owns the process's tracing sinks for one CLI invocation. OTLP is configured statically from
/// the standard OpenTelemetry environment variables and an optional JSON-lines trace file is
/// always safe to read while the process runs. Disposal flushes both before a short-lived CLI exits.
/// </summary>
internal sealed class HostTracing : IDisposable {
    private static readonly HostTracing DisabledInstance = new(null, null, TextWriter.Null);
    private readonly TraceFileListener? _file;
    private readonly TracerProvider? _provider;
    private readonly TextWriter _stderr;

    private HostTracing(TraceFileListener? file, TracerProvider? provider, TextWriter stderr) {
        _file = file;
        _provider = provider;
        _stderr = stderr;
    }

    public static HostTracing Start(HostTracingOptions options, TextWriter stderr) {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(stderr);
        if (!options.Enabled)
            return DisabledInstance;

        TraceFileListener? file = null;
        if (options.TraceFile is { } path) {
            file = TraceFileListener.Create(path, options.IncludeVm, stderr);
            if (file is not null && options.TraceFileIsDefault)
                stderr.WriteLine($"poly: tracing to {path}");
        }

        TracerProvider? provider = null;
        if (options.UseOtlp) {
            try {
                var builder = Sdk.CreateTracerProviderBuilder()
                    .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService(options.ServiceName))
                    .AddSource(PolyTracing.SourceName);
                if (options.IncludeVm)
                    builder.AddSource(VmTracer.SourceName);
                provider = builder.AddOtlpExporter().Build();
            }
            catch (Exception ex) {
                stderr.WriteLine($"poly: tracing OTLP exporter could not start: {ex.Message}");
            }
        }
        return new HostTracing(file, provider, stderr);
    }

    public void Dispose() {
        _file?.Dispose();
        if (_provider is not null) {
            try {
                var flushed = _provider.Shutdown(5000);
                if (!flushed)
                    _stderr.WriteLine("poly: tracing OTLP export flush timed out after 5000 ms.");
            }
            catch (Exception) {
                // Flushing is best effort on process exit; the trace file is still available.
            }
            _provider.Dispose();
        }
    }
}
