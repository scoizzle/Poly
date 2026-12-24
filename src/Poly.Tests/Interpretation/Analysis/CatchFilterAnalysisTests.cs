using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Analysis;
using Poly.Interpretation.Analysis.Semantics;
using Poly.AbstractSyntax.Analysis;

namespace Poly.Tests.Interpretation.Analysis;

public class CatchFilterAnalysisTests {
    private static IEnumerable<Node> Descendants(Node node) {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Descendants(child))
                yield return descendant;
    }

    [Test]
    public async Task Filter_IsAnalyzedForBindingsMembersConversionsAndSideEffects() {
        const string source = """
            class P {
                int M(long x) {
                    try { return 1; }
                    catch (System.Exception ex) when (ex.Message != null && x + 0.5 > 0) { return ex.Message.Length; }
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        await Assert.That(analysis.Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error))
            .IsFalse().Because(string.Join(" | ", analysis.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var clause = Descendants(unit).OfType<TryCatchFinally>().Single().CatchClauses!.Single();
        var filter = clause.Filter!;
        var filterNodes = Descendants(filter).ToHashSet(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        var catchBinding = analysis.GetMetadata<CatchBindingMetadata>(clause.Body)!.Declaration;
        var filterVariable = Descendants(filter).OfType<Variable>().Single(static v => v.Name == "ex");
        var variableMetadata = analysis.GetMetadata<VariableAnalysisMetadata>(filterVariable);
        await Assert.That(variableMetadata).IsNotNull();
        await Assert.That(variableMetadata!.VariableReferences.TryGetValue(filterVariable, out var bound)
            && ReferenceEquals(bound, catchBinding)).IsTrue();

        var member = Descendants(filter).OfType<Member>().Single();
        await Assert.That(analysis.GetResolvedMember(member)).IsNotNull();
        await Assert.That(analysis.GetConversions().Any(c => filterNodes.Contains(c.Node))).IsTrue();
        var sideEffects = analysis.GetMetadata<SideEffectMetadata>(filter);
        await Assert.That(sideEffects).IsNotNull();
    }

    [Test]
    public async Task FilteredCatchAll_DoesNotAbsorbTheTryThrow() {
        var tryCatch = new TryCatchFinally(
            new ThrowStatement(new New(TypeReference.To(typeof(InvalidOperationException)))),
            CatchClauses: [
                new CatchClause(null, null, new Block()) {
                    Filter = new Constant(false),
                }
            ]);
        var analysis = CSharpInterpreter.Analyze(tryCatch);
        await Assert.That(analysis.GetMetadata<SideEffectMetadata>(tryCatch)!.Throws).IsTrue();
    }
}
