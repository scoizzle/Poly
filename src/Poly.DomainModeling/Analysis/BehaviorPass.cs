using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Analysis pass that publishes <see cref="BehaviorMetadata"/> — the per-entity action
/// surface (parameters, return types, effective policies, stage transitions) — on the
/// <see cref="Domain"/> node.
///
/// Depends on <see cref="ActionCapabilityMetadata"/> from <see cref="CapabilityAnalyzer"/>,
/// per-entity <see cref="EntityStructureMetadata"/> from <see cref="EntityStructureAnalyzer"/>,
/// and <see cref="DomainTypeLookupMetadata"/> from <see cref="DomainCatalogPass"/>.
/// </summary>
internal sealed class BehaviorPass : INodeAnalyzer {
    public const string Id = "BehaviorPass";
    public string PassName => Id;

    public IReadOnlyList<Type> Requires => [
        typeof(ActionCapabilityMetadata),
        typeof(EntityStructureMetadata),
        typeof(DomainTypeLookupMetadata),
    ];

    public IReadOnlyList<Type> Produces => [typeof(BehaviorMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is not Domain domain) return;

        var behavior = BehaviorMetadata.Build(domain, context);
        context.SetMetadata(domain, new BehaviorMetadata(behavior));
    }
}
