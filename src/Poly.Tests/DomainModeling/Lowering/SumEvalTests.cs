using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;

namespace Poly.Tests.DomainModeling.Lowering;

public class SumEvalTests {
    private static (Domain Domain, AnalysisResult Analysis) Evolve(string poly) => EvolvedDomain.FromDsl(poly);

    private const string BasketDsl = """
        domain Basket
        Line: entity { Price: Number }
        Order: entity {
          lines: many Line
          Total: policy { sum lines Price == 150 }
          Empty: policy { sum lines Price == 0 }
        }
        """;

    [Test]
    public async Task Sum_TwoLines_Is150() {
        var (domain, _) = Evolve(BasketDsl);
        var exec = ModuleExec.For(domain);
        Entity E(string n) => domain.Types.OfType<Entity>().First(e => e.Name == n);
        var order = exec.Create("Order", new Dictionary<string, object?>()).Instance!;
        var first = exec.Create("Line", new Dictionary<string, object?> { ["Price"] = 100L }).Instance!;
        var second = exec.Create("Line", new Dictionary<string, object?> { ["Price"] = 50L }).Instance!;
        exec.Link("lines", order, first);
        exec.Link("lines", order, second);

        var policy = E("Order").Policies.First(p => p.Name == "Total");
        await Assert.That(exec.EvaluatePolicy(order, (policy).Name)).IsTrue();
    }

    [Test]
    public async Task Sum_Empty_IsZero() {
        var (domain, _) = Evolve(BasketDsl);
        var exec = ModuleExec.For(domain);
        Entity E(string n) => domain.Types.OfType<Entity>().First(e => e.Name == n);
        var order = exec.Create("Order", new Dictionary<string, object?>()).Instance!;
        var policy = E("Order").Policies.First(p => p.Name == "Empty");
        await Assert.That(exec.EvaluatePolicy(order, (policy).Name)).IsTrue();
    }

    [Test]
    public async Task Sum_PrintsAddition() {
        var (domain, analysis) = Evolve(BasketDsl);
        var cs = new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        var method = ExportedCSharp.ExtractMethod(cs, "internal DomainResult<bool> __ResultOfTotal(");
        await Assert.That(method).Contains("foreach");
        await Assert.That(method).Contains("Price");
        await Assert.That(method).Contains("+");
    }
}