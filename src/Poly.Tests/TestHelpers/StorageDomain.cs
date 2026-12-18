using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// Parses, analyzes and lowers a document on the storage-enabled session the test executors use:
/// product authoring libraries plus the persistence emitter.
/// </summary>
static class StorageDomain {
    public static (Domain Domain, AnalysisResult Analysis, DomainSession Session) FromDsl(string poly) {
        var session = ParitySessions.Create(LibraryCatalog.ProductAuthoring);
        var changes = new PolyDslParser(poly, session).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes, session: session);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ", result.Analysis.Diagnostics
                .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
                .Select(d => d.Message)));
        return (result.Root!, result.Analysis, session);
    }

    /// <summary>The analyzed domain with its module lowered and cached, ready for a module executor.</summary>
    public static Domain Lowered(string poly) {
        var (domain, analysis, session) = FromDsl(poly);
        _ = RuntimeAnalysisCache.GetOrLower(domain, session, analysis.RequireClean());
        return domain;
    }

    public static string Printed(string poly) {
        var (domain, analysis, session) = FromDsl(poly);
        return new CSharpGenerator().Generate(session.Lower(domain, analysis.RequireClean()));
    }
}
