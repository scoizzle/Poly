using Poly.AbstractSyntax;

namespace Poly.AbstractSyntax.Analysis;

using Poly.Introspection;

/// <param name="HasErrors">True when any error-level diagnostic was reported; taken from the analysis context flag at construction (not re-scanned from <paramref name="Diagnostics"/>).</param>
public sealed record AnalysisResult(
    INodeMetadataProvider Metadata,
    AnalysisTelemetry Telemetry,
    IReadOnlyList<Diagnostic> Diagnostics,
    AnalysisSettings Settings,
    AnalysisOptions? Options = null,
    bool HasErrors = false
) : INodeMetadataProvider {
    /// <summary>The type system the analysis decided by, which emit asks too: this analysis' own layer over its target
    /// (#998 T12a, T4c). It is the same instance the analysis used, never recomputed from settings, and is required
    /// (an analysis with no explicit type system fails closed). Its
    /// <see cref="ITypeSystem.Resolve"/> answers the analysis' names, and its own sources hold what the analysis
    /// declared (#998 T12b).</summary>
    public required ITypeSystem TypeSystem { get; init; }

    /// <summary>
    /// Gets metadata of the specified type for the given node.
    /// Returns null if no metadata of that type exists for the node.
    /// </summary>
    /// <typeparam name="TMetadata">The type of metadata to retrieve.</typeparam>
    /// <param name="node">The node for which to retrieve metadata.</param>
    /// <returns>The metadata of the specified type, or null if not found.</returns>
    public TMetadata? GetMetadata<TMetadata>(Node node) where TMetadata : class, IAnalysisMetadata => Metadata.GetMetadata<TMetadata>(node);

    /// <summary>
    /// Gets metadata of the specified type published for the analyzed tree as a whole, or null.
    /// </summary>
    public TMetadata? GetModuleMetadata<TMetadata>() where TMetadata : class, IAnalysisMetadata => Metadata.GetModuleMetadata<TMetadata>();

    /// <summary>Gets metadata for <paramref name="node"/> or throws naming the missing bag.</summary>
    public TMetadata RequireMetadata<TMetadata>(Node node) where TMetadata : class, IAnalysisMetadata {
        ArgumentNullException.ThrowIfNull(node);
        return Metadata.GetMetadata<TMetadata>(node)
            ?? throw MetadataRequirements.MissingNode<TMetadata>(node);
    }

    /// <summary>Gets module metadata or throws naming the missing bag.</summary>
    public TMetadata RequireModuleMetadata<TMetadata>() where TMetadata : class, IAnalysisMetadata =>
        Metadata.GetModuleMetadata<TMetadata>()
        ?? throw MetadataRequirements.MissingModule<TMetadata>();
}