using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Language;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.TestHelpers;

/// <summary>Shared DSL-to-domain helper for simulate-vs-print agreement tests.</summary>
public static class EvolvedDomain {
    /// <summary>Parses and analyzes <paramref name="poly"/>, throwing on any error diagnostic.</summary>
    public static (Domain Domain, AnalysisResult Analysis) FromDsl(string poly) {
        var changes = new PolyDslParser(poly).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes);
        ThrowIfFailed(result);
        return (result.Root!, result.Analysis);
    }

    /// <summary>
    /// <see cref="FromDsl"/> followed by <see cref="ModuleExec.For"/>, with one analysis: the document is analyzed on
    /// the storage-enabled session <see cref="ModuleExec.For"/> builds (<see cref="ParitySessions.Create"/>), lowered
    /// on it, and its executor returned.
    /// </summary>
    public static (Domain Domain, AnalysisResult Analysis, ModuleInstanceExecutor Exec) Executable(string poly) {
        var uses = DslSyntaxTree.Parse(poly).Uses;
        var session = ParitySessions.Create(uses);
        var changes = new PolyDslParser(poly).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes, session: session);
        ThrowIfFailed(result);
        var domain = result.Root!;
        if (!domain.Extensions.SequenceEqual(uses, StringComparer.Ordinal))
            throw new InvalidOperationException(
                $"The session was built for [{string.Join(", ", uses)}] but the domain uses [{string.Join(", ", domain.Extensions)}].");
        _ = RuntimeAnalysisCache.GetOrLower(domain, session, result.Analysis.RequireClean());
        return (domain, result.Analysis, new ModuleInstanceExecutor(domain));
    }

    /// <summary>
    /// Parses and analyzes <paramref name="poly"/> expecting analysis errors; throws when it succeeds and returns
    /// the error diagnostics otherwise.
    /// </summary>
    public static IReadOnlyList<Poly.AbstractSyntax.Analysis.Diagnostic> ErrorsOf(string poly) {
        var changes = new PolyDslParser(poly).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes);
        if (result.Succeeded)
            throw new InvalidOperationException("Expected evolution to fail, but it succeeded.");
        return [.. result.Analysis.Diagnostics.Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)];
    }

    static void ThrowIfFailed(EvolutionResult result) {
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                result.Analysis.Diagnostics
                    .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
                    .Select(d => d.Message)));
    }
}
