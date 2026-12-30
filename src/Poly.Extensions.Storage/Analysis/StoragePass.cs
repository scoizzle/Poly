using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Meaning;

namespace Poly.Extensions.Storage;

/// <summary>
/// Analysis pass that produces <see cref="StorageMappingMetadata"/> —
/// storage mapping structure: columns, navigations, FKs, keys, table names.
///
/// Consumes <see cref="OwnershipAggregateMetadata"/>, <see cref="EffectTopologyMetadata"/>,
/// and <see cref="EntityStructureMetadata"/> from prior passes.
/// Depends on <see cref="OwnershipAggregatePass"/>, <see cref="EffectTopologyPass"/>,
/// and <see cref="EntityStructureAnalyzer"/> (amu-w2-1: storage prefers the precomputed
/// entity-structure bag for key / soft-delete / stage facts over re-scanning).
/// 
/// Accepts optional <see cref="TypeMappingRegistry"/> and storage conventions
/// from the authoring context (packs configure these).
/// </summary>
public sealed class StoragePass : INodeAnalyzer {
    public const string Id = "StoragePass";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [
        typeof(DomainCatalogMetadata),
        typeof(DomainTypeLookupMetadata),
        typeof(RelationshipLookupMetadata),
        typeof(DirectRelationshipMetadata),
        typeof(EntityStructureMetadata),
        typeof(EffectTopologyMetadata),
        typeof(OwnershipAggregateMetadata),
        typeof(NavigationPlanMetadata),
        typeof(RelationshipContractMetadata),
        typeof(ActionInvariantMetadata),
    ];
    public IReadOnlyList<Type> Produces => [typeof(StorageMappingMetadata)];
    // Standalone `new StoragePass(..., analysis)` bypasses AnalyzerBuilder
    // dependency checks; `_analysis` supplies bags the pipeline would have published.

    private readonly TypeMappingRegistry? _typeMaps;
    private readonly IReadOnlyList<IStorageConvention>? _conventions;
    private readonly AnalysisResult? _analysis;

    public StoragePass(TypeMappingRegistry? typeMaps = null,
        IReadOnlyList<IStorageConvention>? conventions = null,
        AnalysisResult? analysis = null) {
        _typeMaps = typeMaps;
        _conventions = conventions;
        _analysis = analysis;
    }

    public void Analyze(AnalysisContext context, Node node) {
        if (node is not Domain domain) return;

        // Pipeline: dependency bags are on this context and missing ones fail closed.
        // Standalone: fall back to the completed domain analysis passed to the constructor.
        EffectTopologyMetadata? topologyMeta;
        OwnershipAggregateMetadata? aggregateMeta;
        if (_analysis is null) {
            topologyMeta = context.GetMetadata<EffectTopologyMetadata>(domain);
            aggregateMeta = context.GetMetadata<OwnershipAggregateMetadata>(domain);
            if (topologyMeta is not null || aggregateMeta is not null) {
                _ = context.RequireMetadata<DomainCatalogMetadata>(domain);
                _ = context.RequireModuleMetadata<DomainTypeLookupMetadata>();
                _ = context.RequireModuleMetadata<RelationshipLookupMetadata>();
                _ = context.RequireModuleMetadata<NavigationPlanMetadata>();
                _ = context.RequireModuleMetadata<RelationshipContractMetadata>();
                foreach (var entity in domain.Types.OfType<Entity>()) {
                    _ = context.RequireMetadata<DirectRelationshipMetadata>(entity);
                    _ = context.RequireMetadata<EntityStructureMetadata>(entity);
                    foreach (var action in entity.Actions)
                        _ = context.RequireMetadata<ActionInvariantMetadata>(action);
                    foreach (var stage in entity.Stages)
                        foreach (var action in stage.Actions)
                            _ = context.RequireMetadata<ActionInvariantMetadata>(action);
                }
            }
        }
        else {
            topologyMeta = context.GetMetadata<EffectTopologyMetadata>(domain)
                ?? _analysis.GetMetadata<EffectTopologyMetadata>(domain);
            aggregateMeta = context.GetMetadata<OwnershipAggregateMetadata>(domain)
                ?? _analysis.GetMetadata<OwnershipAggregateMetadata>(domain);
        }
        var topology = topologyMeta?.Topology;
        var aggregate = aggregateMeta?.Aggregate;

        if (aggregate == null || topology == null) {
            context.ReportDiagnostic(domain,
                DiagnosticSeverity.Error,
                "StoragePass requires EffectTopologyMetadata and OwnershipAggregateMetadata. " +
                "These are produced by EffectTopologyPass and OwnershipAggregatePass " +
                "(pipeline) or a completed domain AnalysisResult (standalone).",
                code: "StoragePass.MissingDependency");
            return;
        }

        // Read the bound session at Analyze time, not Register time, so conventions added
        // after the vendor/library registered are part of this compilation's meaning.
        var typeMaps = _typeMaps;
        var conventions = _conventions;
        if (typeMaps is null || conventions is null) {
            var session = RuntimeAnalysisCache.Session(domain);
            typeMaps ??= session.StorageTypeMaps;
            conventions ??= session.StorageConventions;
        }

        var analyzer = new StorageAnalyzer(domain, context: context, analysis: _analysis, typeMaps: typeMaps, conventions: conventions);
        var storage = analyzer.Analyze(aggregate, topology);
        context.SetMetadata(domain, new StorageMappingMetadata(storage));
    }
}