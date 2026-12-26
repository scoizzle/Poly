using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1591: guard facts extracted from inline action guards only discharge target checks the
/// guard actually proves. Strict bounds on Decimal parameters are not rounded to integers,
/// huge Length bounds neither crash lowering nor fabricate bounds, and bare versus filtered
/// count helpers cannot collide (#1591 review).
/// </summary>
public sealed class ParameterGuardFactsExtractionTests {
    private const string DecimalRangeDsl = """
        domain GuardDecimal
        Item: entity {
          Price: Decimal range(0.01, 100)
          Reprice: action (amount: Decimal)
            require amount > 0
            require amount <= 100
          { assign Price to amount }
        }
        """;

    [Test]
    public async Task DecimalStrictGuard_DoesNotDischargeInclusiveRange()
    {
        var (domain, analysis) = EvolvedDomain.FromDsl(DecimalRangeDsl);
        var cs = new Poly.Extensions.CSharp.CSharpGenerator().Generate(
            DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        await Assert.That(cs).Contains("must be >= 0.01");

        var exec = ModuleExec.For(domain);
        var item = exec.Create("Item", new Dictionary<string, object?> { ["Price"] = 50m }).Instance!;
        var rejected = exec.Invoke(item, "Reprice", new Dictionary<string, object?> { ["amount"] = 0.001m });

        await Assert.That(rejected.Succeeded).IsFalse();
        await Assert.That(rejected.Error).Contains("must be >= 0.01");
        await Assert.That((decimal)item.Bag["Price"]!).IsEqualTo(50m);

        var accepted = exec.Invoke(item, "Reprice", new Dictionary<string, object?> { ["amount"] = 0.01m });
        await Assert.That(accepted.Succeeded).IsTrue().Because(accepted.Error ?? "");
    }

    [Test]
    public async Task Extractor_DecimalStrictBound_IsNotRounded()
    {
        var (domain, _, _) = EvolvedDomain.Executable(DecimalRangeDsl);
        var action = domain.Types.OfType<Entity>().First(e => e.Name == "Item").Actions.First(a => a.Name == "Reprice");
        var facts = ParameterGuardFactsExtractor.FromAction(action, domain);
        await Assert.That(facts).IsNotNull();
        var amount = facts!["amount"];
        await Assert.That(amount.RangeMin).IsNull();
        await Assert.That(amount.RangeMax).IsEqualTo(100m);
    }

    [Test]
    public async Task HugeLengthGuard_DoesNotOverflowLowering_AndKeepsTargetGuard()
    {
        var (domain, _) = EvolvedDomain.FromDsl("""
            domain GuardLength
            Item: entity {
              Name: Text length(1, 100)
              Rename: action (name: Text) require Length(name) <= 3000000000 { assign Name to name }
            }
            """);
        var exec = ModuleExec.For(domain);
        var item = exec.Create("Item", new Dictionary<string, object?> { ["Name"] = "A" }).Instance!;

        var tooLong = exec.Invoke(item, "Rename", new Dictionary<string, object?> { ["name"] = new string('x', 101) });
        await Assert.That(tooLong.Succeeded).IsFalse();
        await Assert.That(tooLong.Error).Contains("must be at most 100 characters.");

        var ok = exec.Invoke(item, "Rename", new Dictionary<string, object?> { ["name"] = "B" });
        await Assert.That(ok.Succeeded).IsTrue().Because(ok.Error ?? "");
    }

    [Test]
    public async Task BareAndFilteredCountHelpers_DoNotCollide()
    {
        var (domain, _) = EvolvedDomain.FromDsl("""
            domain GuardCount
            Line: entity { bare: Boolean }
            Order: entity {
              lines: many Line
              HasLines: policy { count lines > 1 }
              AllBare: policy { (count lines where bare) > 1 }
            }
            """);
        var exec = ModuleExec.For(domain);
        var order = exec.Create("Order", new Dictionary<string, object?>()).Instance!;
        for (var i = 0; i < 2; i++) {
            var line = exec.Create("Line", new Dictionary<string, object?> { ["bare"] = false }).Instance!;
            exec.Link("lines", order, line);
        }

        await Assert.That(exec.EvaluatePolicy(order, "HasLines")).IsTrue();
        await Assert.That(exec.EvaluatePolicy(order, "AllBare")).IsFalse();
    }
}
