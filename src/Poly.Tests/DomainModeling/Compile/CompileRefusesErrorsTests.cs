using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>G1: compile and simulate refuse an analysis with Errors (decision 7).</summary>
public class CompileRefusesErrorsTests {
    static (Domain Domain, AnalysisResult Analysis, string FirstError) DomainWithUnknownType() {
        var entity = new Entity("Order",
            [new Property("Name", new DomainTypeReference("Nope"), [])],
            [], [], []);
        var domain = ValidDomain.Create("Broken", [entity]);
        var analysis = DomainModelAnalyzer.Analyze(domain);
        if (!analysis.HasErrors)
            throw new InvalidOperationException("Expected unknown-type domain to have analysis Errors.");
        var first = analysis.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error).Message;
        return (domain, analysis, first);
    }

    [Test]
    public async Task Create_OnDomainWithErrors_Throws() {
        var (domain, _, first) = DomainWithUnknownType();

        var ex = Assert.Throws<InvalidOperationException>(() => ModuleExec.For(domain));
        await Assert.That(ex!.Message).IsEqualTo(first);
    }

    [Test]
    public async Task CreateInstance_OnDomainWithErrors_ReportsFailure() {
        var (domain, analysis, first) = DomainWithUnknownType();
        var (sessionId, state) = McpTestTools.Store.Create("Broken");
        await Assert.That(McpTestTools.Store.Replace(sessionId, domain, analysis, state.Modeling)).IsTrue();

        var response = McpTestTools.Surface.Create(sessionId, "Order");

        await Assert.That(response.Ok).IsFalse();
        await Assert.That(response.Summary).Contains(first);
    }

    /// <summary>
    /// Lower, Emit, ToSyntax and GetOrLower take a <see cref="CleanAnalysis"/>, so the refusal is decided
    /// once, at analysis: an analysis with Errors is a <see cref="FailedAnalysis"/> naming the first one.
    /// </summary>
    [Test]
    public async Task Outcome_OnErrorAnalysis_IsFailedNamingTheFirstError() {
        var (_, analysis, first) = DomainWithUnknownType();

        var named = analysis.Outcome switch {
            FailedAnalysis failed => failed.FirstError,
            CleanAnalysis => null,
        };
        await Assert.That(named).IsEqualTo(first);
        var ex = Assert.Throws<InvalidOperationException>(() => analysis.RequireClean());
        await Assert.That(ex!.Message).IsEqualTo(first);
    }
}