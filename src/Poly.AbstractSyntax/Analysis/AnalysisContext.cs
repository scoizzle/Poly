using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.AbstractSyntax.Analysis;

using Poly.Introspection;

/// <summary>
/// Provides context for analysis operations, including type definitions and metadata storage.
/// </summary>
public sealed class AnalysisContext : INodeMetadataProvider {
    private readonly List<Diagnostic> _diagnostics = [];
    private readonly List<object> _state = [];

    /// <summary>An analysis context over an explicit target type system.</summary>
    public static AnalysisContext CreateDefault(ITypeSystem typeSystem) => new(typeSystem);

    /// <summary>The type system the analysis decides by: this analysis' own layer over the explicit <see cref="ITypeSystem"/>
    /// target (#998 T12a, T12b). Its own sources answer a name first; its <see cref="ITypeSystem.Target"/>
    /// answers the rest. Every analysis-time operator lookup (#998 T4a), conversion and assignability check, and overload
    /// ranking (T4b) asks it.</summary>
    public ITypeSystem TypeSystem => LayerSystem;

    /// <summary>The layer behind <see cref="TypeSystem"/>, where the analysis registers what it declares.</summary>
    private AnalysisTypeSystem LayerSystem { get; }

    /// <summary>The name lookup the analysis layer answers declarations through.</summary>
    public ITypeNameLookup Layer => LayerSystem;

    /// <summary>An analysis context over an explicit target type system.</summary>
    public AnalysisContext(ITypeSystem typeSystem) : this(AnalysisSettings.Default.With(typeSystem)) { }

    /// <summary>
    /// Initializes a new instance with the given settings. The target type system is the <see cref="ITypeSystem"/>
    /// setting and is required: an analysis with none fails closed (#998 T12a, T12b).
    /// </summary>
    public AnalysisContext(AnalysisSettings settings) {
        ArgumentNullException.ThrowIfNull(settings);
        Settings = settings;
        var target = settings.Get<ITypeSystem>()
            ?? throw new InvalidOperationException(
                "An analysis requires an explicit target type system: set AnalysisSettings ITypeSystem.");
        LayerSystem = new AnalysisTypeSystem(target);
        AnalysisDiagnosticConfiguration = Settings.Get<AnalysisDiagnosticConfiguration>() ?? AnalysisDiagnosticConfiguration.Default;
    }

    /// <summary>
    /// Gets run-level settings for this analysis execution.
    /// </summary>
    public AnalysisSettings Settings { get; }

    /// <summary>
    /// Gets the metadata store for associating arbitrary data with AST nodes during analysis.
    /// </summary>
    public NodeMetadataStore Metadata { get; } = new();

    /// <summary>
    /// Diagnostics reported during this analysis, in report order.
    /// </summary>
    public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics;

    /// <summary>
    /// Gets the diagnostic configuration used for this analysis run, which controls severity normalization and filtering.
    /// </summary>
    public AnalysisDiagnosticConfiguration AnalysisDiagnosticConfiguration { get; }

    /// <summary>
    /// Registers a source the analysis owns, outranking the ones already registered: a source a caller supplied, or the
    /// declarations the analysis found (#998 T12b). The layer's name lookup answers it before the target chain.
    /// </summary>
    public void AddSource(ITypeSource source) => LayerSystem.AddSource(source);

    /// <summary>Registers a block of own sources in the block's order.</summary>
    public void AddSources(IEnumerable<ITypeSource> sources) => LayerSystem.AddSources(sources);

    /// <summary>Registers a source beneath every other own source, above the target: a unit's <c>using</c> scope.</summary>
    public void AddScopeSource(ITypeSource source) => LayerSystem.AddScopeSource(source);

    /// <summary>The definition built for exactly <paramref name="node"/> by one of the own sources, or null.</summary>
    internal ITypeDefinition? TypeDefinitionOf(TypeDefinitionNode node) => LayerSystem.DefinitionOf(node);

    /// <summary>
    /// True when any error-level diagnostic has been reported.
    /// </summary>
    public bool HasErrors { get; private set; }

    /// <summary>
    /// Reports a diagnostic for the specified node.
    /// </summary>
    public void ReportDiagnostic(Node node, DiagnosticSeverity severity, string message, string? code = null) {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(message);

        severity = AnalysisDiagnosticConfiguration.NormalizeSeverity(severity);

        if (!AnalysisDiagnosticConfiguration.ShouldInclude(severity))
            return;

        _diagnostics.Add(new Diagnostic(node, severity, message, code));

        if (severity == DiagnosticSeverity.Error)
            HasErrors = true;
    }

    /// <summary>
    /// Gets metadata of the specified type stored on exactly <paramref name="node"/>.
    /// </summary>
    /// <typeparam name="TMetadata">The type of metadata to retrieve.</typeparam>
    /// <returns>The metadata of the specified type, or null if not found.</returns>
    public TMetadata? GetMetadata<TMetadata>(Node node) where TMetadata : class, IAnalysisMetadata => Metadata.GetForNode<TMetadata>(node);

    /// <summary>Gets metadata of the specified type stored on exactly <paramref name="node"/>, or throws naming the missing bag.</summary>
    public TMetadata RequireMetadata<TMetadata>(Node node) where TMetadata : class, IAnalysisMetadata {
        ArgumentNullException.ThrowIfNull(node);
        return Metadata.GetForNode<TMetadata>(node)
            ?? throw MetadataRequirements.MissingNode<TMetadata>(node);
    }

    /// <summary>Gets metadata published for the analyzed tree as a whole, or null.</summary>
    public TMetadata? GetModuleMetadata<TMetadata>() where TMetadata : class, IAnalysisMetadata => Metadata.GetModule<TMetadata>();

    /// <summary>Gets metadata published for the analyzed tree as a whole, or throws naming the missing bag.</summary>
    public TMetadata RequireModuleMetadata<TMetadata>() where TMetadata : class, IAnalysisMetadata =>
        Metadata.GetModule<TMetadata>()
        ?? throw MetadataRequirements.MissingModule<TMetadata>();

    /// <summary>Publishes metadata for the analyzed tree as a whole.</summary>
    public void SetModuleMetadata<TMetadata>(TMetadata metadata) where TMetadata : class, IAnalysisMetadata => Metadata.SetModule(metadata);

    /// <summary>What a pass accumulates during this analysis, or null when none was added.</summary>
    public TState? GetState<TState>() where TState : class {
        // One entry per accumulating pass, so a scan beats a dictionary.
        foreach (var state in _state) {
            if (state is TState match)
                return match;
        }
        return null;
    }

    /// <summary>
    /// The mutable state a pass threads through its walk, created on first use. It lives as long as this
    /// context and is never part of the <see cref="AnalysisResult"/>; a pass publishes an immutable snapshot
    /// through <see cref="SetModuleMetadata{TMetadata}"/> or <see cref="SetMetadata{TMetadata}"/>.
    /// </summary>
    public TState GetOrAddState<TState>(Func<TState> factory) where TState : class {
        ArgumentNullException.ThrowIfNull(factory);
        if (GetState<TState>() is { } existing)
            return existing;
        var created = factory();
        _state.Add(created);
        return created;
    }

    /// <summary>
    /// Gets or adds metadata of the specified type.
    /// </summary>
    /// <typeparam name="TMetadata">The type of metadata to get or add.</typeparam>
    /// <param name="factory">A factory function to create the metadata if it does not exist.</param>
    /// <returns>The existing or newly added metadata of the specified type.</returns>
    public TMetadata GetOrAddMetadata<TMetadata>(Node node, Func<TMetadata> factory) where TMetadata : class, IAnalysisMetadata => Metadata.GetOrAddForNode(node, factory);

    /// <summary>
    /// Sets metadata of the specified type.
    /// </summary>
    /// <typeparam name="TMetadata">The type of metadata to set.</typeparam>
    /// <param name="metadata">The metadata instance to set.</param>
    public void SetMetadata<TMetadata>(Node node, TMetadata metadata) where TMetadata : class, IAnalysisMetadata => Metadata.SetForNode(node, metadata);

    /// <summary>
    /// Removes metadata of the specified type.
    /// </summary>
    /// <param name="node">The node for which to clear metadata.</param>
    public void ClearMetadata(Node node) => Metadata.RemoveAll(node);

    /// <summary>
    /// Removes metadata for the specified node id.
    /// </summary>
    /// <param name="nodeId">The node identifier for which to clear metadata.</param>
    public void ClearMetadata(NodeId nodeId) => Metadata.RemoveAll(nodeId);
}