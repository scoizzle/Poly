using Poly.AbstractSyntax;

namespace Poly.AbstractSyntax.Analysis;

/// <summary>
/// Provides access to analysis metadata: a node's own, and the analyzed tree's as a whole.
/// The two never answer for each other.
/// </summary>
public interface INodeMetadataProvider {
    /// <summary>The metadata stored on exactly <paramref name="node"/>, or null.</summary>
    TMetadata? GetMetadata<TMetadata>(Node node) where TMetadata : class, IAnalysisMetadata;

    /// <summary>The metadata stored for the analyzed tree as a whole, or null.</summary>
    TMetadata? GetModuleMetadata<TMetadata>() where TMetadata : class, IAnalysisMetadata;
}