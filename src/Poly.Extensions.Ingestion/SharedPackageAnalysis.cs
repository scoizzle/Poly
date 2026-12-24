using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Contracts;
using Poly.Introspection;

namespace Poly.Extensions.Ingestion;

/// <summary>
/// The one post-lowering analysis shared by source-package front ends: the front end's binders publish
/// already-resolved types and members, then the shared conversion and failure-path passes read them.
/// </summary>
public static class SharedPackageAnalysis {
    /// <summary>Runs the shared post-lowering pipeline over <paramref name="root"/> in <paramref name="typeSystem"/>'s
    /// vocabulary, with the caller's binders registered first.</summary>
    public static AnalysisResult Analyze(Node root, ITypeSystem typeSystem, params INodeAnalyzer[] binders) {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(typeSystem);
        ArgumentNullException.ThrowIfNull(binders);
        var builder = new AnalyzerBuilder();
        foreach (var binder in binders) {
            ArgumentNullException.ThrowIfNull(binder, nameof(binders));
            builder.AddAnalyzer(binder);
        }
        builder.UseConversionMetadata().UseFailurePathAnalysis().UseContractFieldAnalysis();
        return builder.Build().Analyze(root, settings: AnalysisSettings.Default.With<ITypeSystem>(typeSystem));
    }
}
