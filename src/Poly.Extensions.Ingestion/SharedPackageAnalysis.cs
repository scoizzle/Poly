using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Contracts;
using Poly.Introspection;

namespace Poly.Extensions.Ingestion;

/// <summary>Marks a contributed analyzer that reads the shared conversion metadata, so the shared package analysis runs it
/// after the conversion pass rather than before it with the binders.</summary>
public interface IPostConversionAnalyzer : INodeAnalyzer { }

/// <summary>
/// The one post-lowering analysis shared by source-package front ends: the front end's binders publish
/// already-resolved types and members, then the shared conversion pass records what converts, then any
/// post-conversion contributed analyzers read that metadata, then the failure-path and contract-field passes run.
/// </summary>
public static class SharedPackageAnalysis {
    /// <summary>Runs the shared post-lowering pipeline over <paramref name="root"/> in <paramref name="typeSystem"/>'s
    /// vocabulary, with the caller's binders registered before the conversion pass and any
    /// <see cref="IPostConversionAnalyzer"/> after it.</summary>
    public static AnalysisResult Analyze(Node root, ITypeSystem typeSystem, params INodeAnalyzer[] binders) {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(typeSystem);
        ArgumentNullException.ThrowIfNull(binders);
        var builder = new AnalyzerBuilder();
        var postConversion = new List<INodeAnalyzer>();
        foreach (var binder in binders) {
            ArgumentNullException.ThrowIfNull(binder, nameof(binders));
            if (binder is IPostConversionAnalyzer)
                postConversion.Add(binder);
            else
                builder.AddAnalyzer(binder);
        }
        builder.UseConversionMetadata();
        foreach (var analyzer in postConversion)
            builder.AddAnalyzer(analyzer);
        builder.UseFailurePathAnalysis().UseContractFieldAnalysis();
        return builder.Build().Analyze(root, settings: AnalysisSettings.Default.With<ITypeSystem>(typeSystem));
    }
}
