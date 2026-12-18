using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;

namespace Poly.Tests.TestHelpers;

/// <summary>Test host catalogs with C#'s type system supplied explicitly, as a host supplies it.</summary>
public static class TestCatalogs {
    /// <summary>The core library set over C#'s explicit type system.</summary>
    public static LibraryCatalog Core { get; } = LibraryCatalog.Core.WithTargetTypeSystem(CSharpTypeSystem.Shared);

    /// <summary>A blank catalog over C#'s explicit type system.</summary>
    public static LibraryCatalog Blank => new LibraryCatalog().WithTargetTypeSystem(CSharpTypeSystem.Shared);

    /// <summary>Analyzes over the domain's bound session, else the core library set over C#.</summary>
    public static AnalysisResult Analyze(Domain domain) =>
        RuntimeAnalysisCache.Session(domain, Core).Analyze(domain);
}
