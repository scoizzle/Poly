using Poly.AbstractSyntax;
using Poly.Introspection.CommonLanguageRuntime;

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

    /// <summary>The metadata stored on exactly <paramref name="node"/>, or an
    /// <see cref="InvalidOperationException"/> naming the missing bag.</summary>
    TMetadata RequireMetadata<TMetadata>(Node node) where TMetadata : class, IAnalysisMetadata {
        ArgumentNullException.ThrowIfNull(node);
        return GetMetadata<TMetadata>(node)
            ?? throw MetadataRequirements.MissingNode<TMetadata>(node);
    }

    /// <summary>The metadata stored for the analyzed tree as a whole, or an
    /// <see cref="InvalidOperationException"/> naming the missing bag.</summary>
    TMetadata RequireModuleMetadata<TMetadata>() where TMetadata : class, IAnalysisMetadata =>
        GetModuleMetadata<TMetadata>()
        ?? throw MetadataRequirements.MissingModule<TMetadata>();
}

/// <summary>Fail-closed metadata reads for provider-typed values.</summary>
public static class NodeMetadataRequirementExtensions {
    /// <summary>The metadata stored on exactly <paramref name="node"/>, or an
    /// <see cref="InvalidOperationException"/> naming the missing bag.</summary>
    public static TMetadata RequireMetadata<TMetadata>(
        this INodeMetadataProvider provider, Node node) where TMetadata : class, IAnalysisMetadata {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(node);
        return provider.GetMetadata<TMetadata>(node)
            ?? throw MetadataRequirements.MissingNode<TMetadata>(node);
    }

    /// <summary>The metadata stored for the analyzed tree as a whole, or an
    /// <see cref="InvalidOperationException"/> naming the missing bag.</summary>
    public static TMetadata RequireModuleMetadata<TMetadata>(
        this INodeMetadataProvider provider) where TMetadata : class, IAnalysisMetadata {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.GetModuleMetadata<TMetadata>()
            ?? throw MetadataRequirements.MissingModule<TMetadata>();
    }
}

internal static class MetadataRequirements {
    internal static InvalidOperationException MissingNode<TMetadata>(Node node) where TMetadata : class, IAnalysisMetadata =>
        new($"Required metadata '{ClrTypeNames.SimpleName<TMetadata>()}' is missing for node '{node.GetType().Name}'.");

    internal static InvalidOperationException MissingModule<TMetadata>() where TMetadata : class, IAnalysisMetadata =>
        new($"Required module metadata '{ClrTypeNames.SimpleName<TMetadata>()}' is missing.");
}
