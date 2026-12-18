using Poly.Extensions.Storage;
using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// Builds a <see cref="MinimalApiGenerator"/> from a document the way the shipped product pipeline does.
/// Shared with <c>Poly.IntegrationTests</c>, which checks the generated app's schema input against the
/// database it booted, so the builder is compiled into both assemblies from this file.
/// </summary>
public static class MinimalApiGeneratorFixture {
    public static MinimalApiGenerator For(string poly) {
        var result = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
            .Compile(poly, "Counter.poly", CancellationToken.None);
        var domain = result.Domain!;
        var analysis = result.Analysis!;
        var storage = analysis.GetMetadata<StorageMappingMetadata>(domain)!.Storage;
        var behavior = BehaviorMetadata.From(domain, analysis);
        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)!.Aggregate;
        return new MinimalApiGenerator(domain, analysis, storage, behavior, aggregate);
    }
}