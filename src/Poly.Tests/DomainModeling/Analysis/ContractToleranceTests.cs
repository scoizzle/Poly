using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Compact replacement for the removed ContractToleranceTests: an acknowledged contract finding
/// keeps its warning, records one <see cref="ContractToleranceMetadata"/> fact per (code, path),
/// consumes the allowance, and Lower still refuses while the fact is present.
/// </summary>
public sealed class ContractToleranceTests {
    private const string Dsl = """
        domain Orders

        Money: value {
          Amount: Number
        }

        public entity Order {
          public action Pay (bill: Money, tip: Money) {
          }
        }
        """;

    private const string Path = "Orders/Order/Pay";

    private static (DomainSession Session, Domain Domain, AnalysisResult Analysis) Run(
        IReadOnlyList<DiagnosticAllowance>? allowances) {
        var session = SessionBuilder.CreateEmpty()
            .WithHostTargetTypeSystem(CSharpTypeSystem.Shared)
            .LoadCore()
            .LoadTemporal()
            .WithDiagnosticAllowances(allowances)
            .Build();
        var changes = new PolyDslParser(Dsl, session).Parse();
        var domain = new DomainEvolution(TestCatalogs.Core, new Domain("_", []))
            .Apply(changes, session: session).Root;
        return (session, domain, session.Analyze(domain));
    }

    [Test]
    public async Task WithoutAllowance_FindingIsAnErrorAndLowerRefuses() {
        var (_, domain, analysis) = Run(null);
        var errors = analysis.Diagnostics.Where(d =>
            d.Code == DomainModelDiagnosticCodes.PublicSurfaceNotClosed
            && d.Severity == DiagnosticSeverity.Error).ToList();
        await Assert.That(errors.Count).IsEqualTo(2);
        await Assert.That(errors.All(d => DomainElementPath.Resolve(domain, d.Node) == Path)).IsTrue();
        await Assert.That(analysis.GetMetadata<ContractToleranceMetadata>(domain)).IsNull();
    }

    [Test]
    public async Task WithAllowance_RecordsOneToleranceFact_Warns_ConsumesAllowance_AndLowerRefuses() {
        var allowance = new DiagnosticAllowance(
            DomainModelDiagnosticCodes.PublicSurfaceNotClosed, Path, ["review-1"]);
        var (session, domain, analysis) = Run([allowance]);

        await Assert.That(analysis.HasErrors).IsFalse();
        var warnings = analysis.Diagnostics.Where(d =>
            d.Code == DomainModelDiagnosticCodes.PublicSurfaceNotClosed
            && d.Severity == DiagnosticSeverity.Warning).ToList();
        await Assert.That(warnings.Count).IsEqualTo(2);
        await Assert.That(analysis.Diagnostics.Any(d => d.Code == "DMALW001")).IsFalse();

        var metadata = analysis.GetMetadata<ContractToleranceMetadata>(domain);
        await Assert.That(metadata).IsNotNull();
        var fact = metadata!.Facts.Single();
        await Assert.That(fact.Code).IsEqualTo(DomainModelDiagnosticCodes.PublicSurfaceNotClosed);
        await Assert.That(fact.ElementPath).IsEqualTo(Path);
        await Assert.That(fact.Message).Contains("Pay");

        var thrown = Assert.Throws<InvalidOperationException>(() =>
            session.Lower(domain, analysis.RequireClean()));
        await Assert.That(thrown.Message).Contains(DomainModelDiagnosticCodes.PublicSurfaceNotClosed);
        await Assert.That(thrown.Message).Contains(Path);
    }
}
