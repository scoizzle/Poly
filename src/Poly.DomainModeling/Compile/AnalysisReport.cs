using System.Collections.Immutable;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;

namespace Poly.DomainModeling.Compile;

/// <summary>
/// Findings from analysis. Payload of one <c>analysis-report</c> (domain analysis),
/// one <c>vm-analysis-report</c> (interpretation analysis of the lowered module),
/// or one <c>catalog-reference-report</c> (dangling or wrong-type catalog references).
/// Each finding names the element it points at by id path (for example
/// <c>Hotel/Reservation/Confirm</c>).
/// </summary>
public sealed record AnalysisReport {
    /// <summary>Copies <paramref name="findings"/>; throws when it is null or holds a null finding.</summary>
    public AnalysisReport(IEnumerable<AnalysisFinding> findings) {
        ArgumentNullException.ThrowIfNull(findings);
        var copy = findings.ToImmutableArray();
        if (copy.Any(f => f is null))
            throw new ArgumentException("Findings must not contain null.", nameof(findings));
        Findings = copy;
    }

    /// <summary>The findings in analysis order.</summary>
    public ImmutableArray<AnalysisFinding> Findings { get; }

    public bool Equals(AnalysisReport? other) =>
        other is not null && Findings.SequenceEqual(other.Findings);

    public override int GetHashCode() =>
        Findings.Aggregate(0, HashCode.Combine);
}

/// <summary>
/// One analysis diagnostic, with the id path of the domain element it was reported on.
/// </summary>
/// <param name="Code">Diagnostic code, or null when the analyzer did not assign one.</param>
/// <param name="Severity">Error, warning, information, or hint.</param>
/// <param name="Message">Human-readable text.</param>
/// <param name="ElementPath">
/// Name path of the element the diagnostic points at (nearest named ancestor when the
/// reported node is unnamed), for example <c>Hotel/Reservation</c>.
/// </param>
/// <param name="Location">
/// Optional source position the finding carries from lowering or a front end. Null when
/// the finding has no recorded source location.
/// </param>
public sealed record AnalysisFinding(
    string? Code,
    DiagnosticSeverity Severity,
    string Message,
    string ElementPath,
    SourceLocation? Location = null);