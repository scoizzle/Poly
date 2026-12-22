using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// Fail-closed tests strip bags by copying the result store, never by mutating
/// the <see cref="AnalysisResult"/> produced by analyze.
/// </summary>
internal static class AnalysisResultMetadata {
    public static AnalysisResult WithoutMetadata<T>(this AnalysisResult analysis, Node node)
        where T : class, IAnalysisMetadata =>
        analysis.WithStore(store => store.Remove<T>(node));

    public static AnalysisResult WithoutModuleMetadata<T>(this AnalysisResult analysis)
        where T : class, IAnalysisMetadata =>
        analysis.WithStore(static store => store.RemoveModule<T>());

    private static AnalysisResult WithStore(this AnalysisResult analysis, Action<NodeMetadataStore> change) {
        if (analysis.Metadata is not NodeMetadataStore source)
            throw new InvalidOperationException("Analysis metadata is not a NodeMetadataStore.");
        var copy = new NodeMetadataStore(source);
        change(copy);
        return analysis with { Metadata = copy };
    }

    public static AnalysisResult RebindWithoutMetadata<T>(this AnalysisResult analysis, Domain domain, Node node)
        where T : class, IAnalysisMetadata {
        var stripped = analysis.WithoutMetadata<T>(node);
        RuntimeAnalysisCache.Bind(domain, RuntimeAnalysisCache.Session(domain), stripped);
        return stripped;
    }

    public static void ReplaceSessionAnalysis(string sessionId, AnalysisResult analysis) {
        if (!McpTestTools.Store.TryGet(sessionId, out var state))
            throw new InvalidOperationException($"Session '{sessionId}' was not found.");
        McpTestTools.Store.Replace(sessionId, state.Domain, analysis, state.Modeling);
    }
}