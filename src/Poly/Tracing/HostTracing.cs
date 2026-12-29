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
    string ServiceName) {
    public static HostTracingOptions Disabled { get; } = new(false, null, false, false, "poly");

    public static HostTracingOptions Parse(
        IReadOnlyList<string> args,
        Func<string, string?>? environment = null) {
        string? GetEnvironment(string key) =>
            environment is null ? Environment.GetEnvironmentVariable(key) : environment(key);
        var cliTrace = false;
        var cliVm = false;
        string? cliFile = null;
        for (var i = 0; i < args.Count; i++) {
            var argument = args[i];
            if (argument == "--trace") {
                cliTrace = true;
                continue;
            }
            if (argument == "--trace-vm") {
                cliVm = true;
                continue;
            }
            if (argument == "--trace-file") {
                if (i + 1 < args.Count && !args[i + 1].StartsWith('-')) {
                    cliFile = args[i + 1];
                    i++;
                }
                continue;
            }
            if (argument.StartsWith("--trace-file=", StringComparison.Ordinal)) {
                var value = argument["--trace-file=".Length..];
                if (value.Length > 0)
                    cliFile = value;
            }
        }

        var envTrace = Truthy(GetEnvironment("POLY_TRACE"));
        var envVm = Truthy(GetEnvironment("POLY_TRACE_VM"));
        var envFile = GetEnvironment("POLY_TRACE_FILE");
        if (string.IsNullOrWhiteSpace(envFile))
            envFile = null;
        var traceFile = cliFile ?? envFile;
        var includeVm = cliVm || envVm;
        var enabled = cliTrace || envTrace || traceFile is not null || includeVm;

        var exporter = GetEnvironment("OTEL_TRACES_EXPORTER");
        var endpoint = GetEnvironment("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT");
        if (string.IsNullOrWhiteSpace(endpoint))
            endpoint = GetEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT");
        var useOtlp = !string.Equals(exporter?.Trim(), "none", StringComparison.OrdinalIgnoreCase)
            && (!string.IsNullOrWhiteSpace(endpoint)
                || string.Equals(exporter?.Trim(), "otlp", StringComparison.OrdinalIgnoreCase));
        if (enabled && traceFile is null && !useOtlp)
            traceFile = "poly-trace.jsonl";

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
            service);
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
    private static readonly HostTracing DisabledInstance = new(null, null);
    private readonly TraceFileListener? _file;
    private readonly TracerProvider? _provider;

    private HostTracing(TraceFileListener? file, TracerProvider? provider) {
        _file = file;
        _provider = provider;
    }

    public static HostTracing Start(HostTracingOptions options, TextWriter stderr) {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(stderr);
        if (!options.Enabled)
            return DisabledInstance;

        TraceFileListener? file = null;
        if (options.TraceFile is { } path)
            file = TraceFileListener.Create(path, options.IncludeVm, stderr);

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
        return new HostTracing(file, provider);
    }

    public void Dispose() {
        _file?.Dispose();
        if (_provider is not null) {
            try {
                _provider.ForceFlush(5000);
            }
            catch (Exception) {
                // Flushing is best effort on process exit; the trace file is still available.
            }
            _provider.Dispose();
        }
    }
}
