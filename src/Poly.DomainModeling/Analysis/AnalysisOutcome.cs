using Poly.AbstractSyntax.Analysis;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// What a domain analysis decided for every door: clean, so Lower, Emit and the projection may
/// run, or failed with its first Error. Doors take <see cref="CleanAnalysis"/>, so an analysis
/// with Errors cannot reach one (decision 7).
/// </summary>
public union AnalysisOutcome(CleanAnalysis, FailedAnalysis);

/// <summary>A domain analysis with no Error diagnostic: the only analysis a door accepts.</summary>
public sealed class CleanAnalysis {
    internal CleanAnalysis(AnalysisResult result) => Result = result;

    /// <summary>The analysis itself; <see cref="AnalysisResult.HasErrors"/> is false.</summary>
    public AnalysisResult Result { get; }
}

/// <summary>A domain analysis with at least one Error diagnostic.</summary>
public sealed class FailedAnalysis {
    internal FailedAnalysis(AnalysisResult result, string firstError) {
        Result = result;
        FirstError = firstError;
    }

    /// <summary>The analysis itself; <see cref="AnalysisResult.HasErrors"/> is true.</summary>
    public AnalysisResult Result { get; }

    /// <summary>The first Error's message, the text a refused door names.</summary>
    public string FirstError { get; }
}

public static class AnalysisOutcomeExtensions {
    extension(AnalysisResult analysis) {
        /// <summary>Decides the outcome from <see cref="AnalysisResult.HasErrors"/>.</summary>
        public AnalysisOutcome Outcome {
            get {
                ArgumentNullException.ThrowIfNull(analysis);
                if (!analysis.HasErrors)
                    return new CleanAnalysis(analysis);
                var first = analysis.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
                return new FailedAnalysis(analysis, first?.Message ?? "Domain analysis reported errors.");
            }
        }

        /// <summary>
        /// The clean analysis, for a caller that cannot go on without one. Throws
        /// <see cref="InvalidOperationException"/> naming the first Error, matching the VM's style.
        /// </summary>
        public CleanAnalysis RequireClean() => analysis.Outcome switch {
            CleanAnalysis clean => clean,
            FailedAnalysis failed => throw new InvalidOperationException(failed.FirstError),
        };
    }
}
