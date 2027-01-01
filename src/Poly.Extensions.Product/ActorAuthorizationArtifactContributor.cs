using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;

namespace Poly.Extensions.Product;

/// <summary>
/// Emits the generated <c>{Domain}Authorization.cs</c> for every domain that declares an actor,
/// including non-persistent composition domains whose hubs require principal-only actor policies
/// (#1504 slice 6b). Standalone host projects consume the same file.
/// </summary>
public sealed class ActorAuthorizationArtifactContributor : IArtifactContributor {
    public ArtifactContribution Contribute(Domain domain, AnalysisResult analysis, ArtifactCatalog catalog) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(catalog);
        if (!ActorHostFacts.NeedsPrincipal(domain))
            return ArtifactContribution.From([]);
        if (ActorAuthorizationSource.Generate(domain, analysis, catalog.Index) is not { } source)
            return ArtifactContribution.From([]);
        return ArtifactContribution.From([
            ContributedFile.Create(
                domain,
                $"{domain.Name}Authorization.cs",
                source,
                nameof(ActorAuthorizationArtifactContributor)),
        ]);
    }
}
