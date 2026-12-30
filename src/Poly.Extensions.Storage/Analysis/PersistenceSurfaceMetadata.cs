using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;

namespace Poly.Extensions.Storage;

/// <summary>This unit should emit a DbContext (vendor or host persistence).</summary>
public sealed record PersistenceSurfaceMetadata : IAnalysisMetadata;

/// <summary>Publishes <see cref="PersistenceSurfaceMetadata"/> when a persistence library is loaded.</summary>
public sealed class PersistenceSurfacePass : INodeAnalyzer {
    public const string Id = "PersistenceSurface";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [];
    public IReadOnlyList<Type> Produces => [typeof(PersistenceSurfaceMetadata), typeof(ParameterlessConstructorMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is not Domain domain)
            return;
        context.SetMetadata(domain, new PersistenceSurfaceMetadata());
        context.SetMetadata(domain, new ParameterlessConstructorMetadata());
    }
}