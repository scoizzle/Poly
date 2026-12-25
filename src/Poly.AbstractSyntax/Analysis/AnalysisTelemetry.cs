namespace Poly.AbstractSyntax.Analysis;

public sealed record AnalyzerPassTelemetry(
    string PassName,
    TimeSpan Elapsed
);

public sealed record AnalysisTelemetry(
    IReadOnlyList<AnalyzerPassTelemetry> Passes
);

internal sealed class AnalysisTelemetryCollector {
    private readonly List<AnalyzerPassTelemetry> _passes = [];

    public void RecordPass(string passName, TimeSpan elapsed) =>
        _passes.Add(new AnalyzerPassTelemetry(passName, elapsed));

    public AnalysisTelemetry ToSnapshot() =>
        new([.. _passes]);
}