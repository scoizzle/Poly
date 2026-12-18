using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.Extensions.Storage;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;

namespace Poly.Tests.TestHelpers;

/// <summary>Test host catalogs with C#'s type system supplied explicitly, as a host supplies it.</summary>
public static class TestCatalogs {
    /// <summary>The test host's default library set over C#'s explicit type system: core plus the
    /// storage facet pack and generic persistence, as the product catalog composes them.</summary>
    public static LibraryCatalog Core { get; } = ComposeCore();

    private static LibraryCatalog ComposeCore() {
        var facets = new StorageFacetLibrary();
        return LibraryCatalog.Core
            .With(facets)
            .With(new PersistenceEmitLibrary())
            .WithSeed("authoring", [facets.Id])
            .WithTargetTypeSystem(CSharpTypeSystem.Shared);
    }

    /// <summary>A blank catalog over C#'s explicit type system.</summary>
    public static LibraryCatalog Blank => new LibraryCatalog().WithTargetTypeSystem(CSharpTypeSystem.Shared);

    /// <summary>Analyzes over the domain's bound session, else the core library set over C#.</summary>
    public static AnalysisResult Analyze(Domain domain) =>
        RuntimeAnalysisCache.Session(domain, Core).Analyze(domain);
}
