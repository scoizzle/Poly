using Poly.AbstractSyntax.Analysis;
using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

namespace Poly.IntegrationTests.DomainModeling;

public class PassDependencyPipelineIntegrationTests {
    private sealed record MissingBag : IAnalysisMetadata;

    private sealed class RequiresMissingBagPass : INodeAnalyzer {
        public string PassName => "RequiresMissingBag";
        public IReadOnlyList<Type> Requires => [typeof(MissingBag)];
        public void Analyze(AnalysisContext context, Node node) { }
    }

    [Test]
    public async Task ProductionProductPipeline_BuildsAndAnalyzes() {
        var compiler = HostCompilation.CreateCompiler(ProductCatalog.Model, ProductCatalog.ImplicitIds);
        var result = compiler.Analyze("""
            domain Test
            Item: public entity {
              Name: Text
            }
            """);
        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        await Assert.That(result.Analysis).IsNotNull();
    }

    [Test]
    public async Task MissingProducerLibraryAnalyzer_FailsClosedAtSessionBuild() {
        var builder = SessionBuilder.CreateEmpty()
            .WithHostTargetTypeSystem(CSharpTypeSystem.Shared)
            .LoadCore()
            .AddAnalyzer(new RequiresMissingBagPass());

        var thrown = await Assert.That(() => builder.Build()).Throws<InvalidOperationException>();
        await Assert.That(thrown!.Message).Contains("RequiresMissingBag");
        await Assert.That(thrown.Message).Contains(nameof(MissingBag));
    }
}
