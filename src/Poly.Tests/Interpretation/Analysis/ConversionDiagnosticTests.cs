using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Extensions.PlSql;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Tests.Interpretation.Analysis;

public class ConversionDiagnosticTests {
    private static AnalysisResult Analyze(string member) =>
        CSharpInterpreter.Analyze(CSharpScript.ReadUnit("public class P { public P() { } " + member + " }"));

    [Test]
    public async Task ImplicitLossyConversion_ReportsInformationDiagnostic() {
        var analysis = Analyze("public float M(long x) { return x; }");
        var diagnostic = analysis.Diagnostics.Single(d => d.Code == ConversionRecorder.ConversionDiagnosticCode);
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Information);
        await Assert.That(diagnostic.Message).Contains("lossy");
    }

    [Test]
    public async Task ImplicitCrossFamilyConversion_ReportsInformationDiagnostic() {
        var analysis = Analyze("public object M(int x) { return x; }");
        var diagnostic = analysis.Diagnostics.Single(d => d.Code == ConversionRecorder.ConversionDiagnosticCode);
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Information);
        await Assert.That(diagnostic.Message).Contains("cross-family");
    }

    [Test]
    public async Task ImplicitWideningConversion_HasNoConversionDiagnostic() {
        var analysis = Analyze("public long M(int x) { return x; }");
        await Assert.That(analysis.Diagnostics.Where(d => d.Code == ConversionRecorder.ConversionDiagnosticCode).ToArray()).IsEmpty();
    }

    [Test]
    public async Task ExplicitLossyCast_HasNoImplicitConversionDiagnostic() {
        var analysis = Analyze("public int M(long x) { return (int)x; }");
        await Assert.That(analysis.Diagnostics.Where(d => d.Code == ConversionRecorder.ConversionDiagnosticCode).ToArray()).IsEmpty();
    }

    [Test]
    public async Task OracleCrossFamilyCategory_ReportsDiagnosticOnImplicitAssignment() {
        var source = new Variable("code");
        var target = new Variable("n");
        var assignment = new Assignment(target, source);
        var analyzer = new AnalyzerBuilder()
            .AddAnalyzer(new Binder(new Dictionary<Node, string> {
                [source] = "VARCHAR2(10)",
                [target] = "NUMBER",
            }))
            .UseConversionMetadata().Build();
        var analysis = analyzer.Analyze(new Block([assignment], [source, target]),
            settings: AnalysisSettings.Default.With<ITypeSystem>(OracleTypeSystem.Shared));
        var diagnostic = analysis.Diagnostics.Single(d => d.Code == ConversionRecorder.ConversionDiagnosticCode);
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Information);
        await Assert.That(diagnostic.Message).Contains("cross-family");
    }

    private sealed class Binder(Dictionary<Node, string> types) : INodeAnalyzer {
        public string PassName => "ConversionDiagnosticBinder";
        public void Analyze(AnalysisContext context, Node node) {
            foreach (var (typed, spelling) in types) {
                var definition = OracleTypeSystem.Shared.Bind(spelling.Split('(')[0])
                    ?? throw new InvalidOperationException($"No Oracle type for '{spelling}'.");
                context.SetResolvedType(typed, definition);
            }
        }
    }
}
