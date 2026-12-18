using Poly.DomainModeling;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.Dsl;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Evolution;

/// <summary>Production composition supplies the C# target explicitly; the core catalog states no language default.</summary>
public class DomainEvolutionProductionCompositionTests {
    private const string Arithmetic = """
        domain T
        Item: entity {
          X: Number range(0, 10)
          Go: action { assign X to X + 1 }
        }
        """;

    [Test]
    public async Task ProductCatalogComposed_DomainEvolution_AssignArithmeticIsClean() {
        var changes = new PolyDslParser(Arithmetic).Parse();

        var result = new DomainEvolution(ProductCatalog.Model, new Domain("_", [])).ApplyAndAnalyze(changes);

        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Analysis.Diagnostics.Select(d => d.Code + " " + d.Message)));
    }

    [Test]
    public async Task HostSuppliedSession_DomainEvolution_AssignArithmeticIsClean() {
        var session = DomainSession.ForSource(DslFrontEnd.Instance, Arithmetic, ProductCatalog.ImplicitIds, ProductCatalog.Model);
        var changes = new PolyDslParser(Arithmetic, session).Parse();

        var result = new DomainEvolution(new Domain("_", [])).ApplyAndAnalyze(changes, session: session);

        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Analysis.Diagnostics.Select(d => d.Code + " " + d.Message)));
    }

    [Test]
    public async Task CoreCatalog_StatesNoLanguageTarget() =>
        await Assert.That(LibraryCatalog.Core.TargetTypeSystem).IsNull();
}
