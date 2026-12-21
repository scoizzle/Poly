using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// Nits from PR #1356: a single-unit print refuses a catalog from another session or domain,
/// and cancellation thrown by an artifact contributor propagates instead of becoming a refusal.
/// </summary>
public sealed class EmitGuardTests {
    private const string Spotless = """
        domain Spotless
        Item: entity {
          Name: Text
        }
        """;

    private static (DomainSession Session, Domain Domain, Poly.AbstractSyntax.Analysis.AnalysisResult Analysis) Evolve(
        string poly = Spotless) {
        var catalog = TestCatalogs.Core;
        var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, seed: [], catalog: catalog);
        var outcome = new DomainEvolution(catalog, new Domain("_", [])).ApplyAndAnalyze(
            new PolyDslParser(poly, session).Parse(), session: session);
        if (!outcome.Succeeded)
            throw new InvalidOperationException(outcome.FailureSummary ?? "evolution rejected the domain");
        return (session, outcome.Root, outcome.Analysis);
    }

    [Test]
    public async Task PrintSingleUnit_RejectsAnotherSessionsCatalog() {
        var first = Evolve();
        var second = Evolve();
        var emitted = first.Session.EmitToCatalog(first.Domain, first.Analysis.RequireClean());

        // Same domain and analysis, different session: only the session guard can reject this.
        Assert.Throws<ArgumentException>(() =>
            second.Session.PrintSingleUnit(first.Domain, first.Analysis.RequireClean(), emitted.Catalog));
    }

    [Test]
    public async Task PrintSingleUnit_RejectsAnotherDomainsCatalogFromTheSameSession() {
        var first = Evolve();
        var other = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(
            new PolyDslParser("""
                domain Other
                Thing: entity { N: Number }
                """, first.Session).Parse(), session: first.Session);
        await Assert.That(other.Succeeded).IsTrue();
        var emitted = first.Session.EmitToCatalog(first.Domain, first.Analysis.RequireClean());

        Assert.Throws<ArgumentException>(() =>
            first.Session.PrintSingleUnit(other.Root!, other.Analysis.RequireClean(), emitted.Catalog));
    }

    private sealed class CancellingContributor : IArtifactContributor {
        public ArtifactContribution Contribute(Domain domain, Poly.AbstractSyntax.Analysis.AnalysisResult analysis, ArtifactCatalog catalog) =>
            throw new OperationCanceledException("cancelled while contributing");
    }

    private sealed class CancellingLibrary : IDomainLibrary {
        public string Id => "cancelling";
        public void Register(SessionBuilder builder) => builder.AddArtifactContributor(new CancellingContributor());
    }

    [Test]
    public async Task EmitToCatalog_ContributorCancellation_Propagates() {
        var catalog = TestCatalogs.Core.With(new CancellingLibrary());
        var session = DomainSession.ForSource(DslFrontEnd.Instance, Spotless, seed: ["cancelling"], catalog: catalog);
        var outcome = new DomainEvolution(catalog, new Domain("_", [])).ApplyAndAnalyze(
            new PolyDslParser(Spotless, session).Parse(), session: session);
        await Assert.That(outcome.Succeeded).IsTrue();

        await Assert.That(() => session.EmitToCatalog(outcome.Root!, outcome.Analysis.RequireClean()))
            .Throws<OperationCanceledException>();
    }
}
