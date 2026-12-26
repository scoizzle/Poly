using Poly.Extensions.Storage;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.Extensions.CSharp;

namespace Poly.Extensions.Product;

/// <summary>
/// Persistence host call-site: emits <c>{Domain}DbContext.cs</c> from the
/// persistence surface bag. Registered at Load when persistence/sqlite/sqlserver
/// is loaded — not invented mid-compile from bags.
/// </summary>
public sealed class DbContextArtifactContributor : IArtifactContributor {
    public ArtifactContribution Contribute(Domain domain, AnalysisResult analysis, ArtifactCatalog catalog) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);

        if (analysis.GetMetadata<PersistenceSurfaceMetadata>(domain) is null
            || !domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>().Any())
            return ArtifactContribution.From([]);

        var storageModel = analysis.GetMetadata<StorageMappingMetadata>(domain)?.Storage
            ?? throw new InvalidOperationException(
                "Infrastructure pipeline did not produce storage mapping metadata.");

        var dbContextName = $"{domain.Name}DbContext";
        var fileName = $"{dbContextName}.cs";
        var implementsStoragePort = new CatalogIndex(catalog).RequiresStoragePort;
        var unit = new DbContextGenerator(domain, storageModel, implementsStoragePort: implementsStoragePort)
            .GenerateCompilationUnit();
        var tree = GeneratedTree.Create(domain, fileName, unit, nameof(DbContextArtifactContributor));
        var source = new CSharpWriter(
                DomainSessionEmitExtensions.MemberNameMap(domain), CSharpEmit.CSharpNamespace(domain), CSharpEmit.DomainTypeNames(domain))
            .Write(unit);
        return ArtifactContribution.From([
            tree,
            ContributedFile.Create(
                domain,
                fileName,
                source,
                nameof(DbContextArtifactContributor),
                [tree.Descriptor.Id]),
        ]);
    }
}