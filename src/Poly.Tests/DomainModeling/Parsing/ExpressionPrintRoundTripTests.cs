using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Parsing;

/// <summary>
/// parse(print(x)) is x for both expression printers. The trees come from the parser: every operator and operand form
/// with every slot filled, in turn, by every other form, each slot written in its own group so the text means one tree.
/// The neutral printer's text is an identity key, so two trees that print alike would also collide there.
/// </summary>
public sealed class ExpressionPrintRoundTripTests {
    private static readonly string[] Atoms = [
        "A", "1", "1.5", "\"s\"", "true", "null", "Now", "3 Days", "A - 2 Days", "R P", "R S P", "R exists", "count R", "sum R P",
    ];

    private static readonly string[] Forms = [
        "(#) or (#)", "(#) and (#)", "(#) is (#)", "(#) is not (#)", "(#) > (#)", "(#) + (#)", "(#) - (#)", "(#) * (#)", "(#) / (#)",
        "(#) % (#)", "not (#)", "-(#)", "R where (#)", "R P > (#)", "R P is not (#)", "any R where (#)", "all R where (#)",
        "none R where (#)", "count R where (#)", "match { (#) -> (#), else -> (#) }", "Fn((#), (#))",
    ];

    private static IEnumerable<string> Fill(IEnumerable<string> inner) {
        var fills = inner.ToList();
        foreach (var form in Forms) {
            var slots = form.Split('#');
            for (var slot = 0; slot < slots.Length - 1; slot++)
                foreach (var fill in fills)
                    yield return string.Concat(slots.Select((part, i) => i == slots.Length - 1 ? part : part + (i == slot ? fill : "B")));
        }
    }

    private static IEnumerable<string> Expressions() {
        var one = Atoms.Concat(Fill(["A"]).Distinct()).ToList();
        // Three levels only over the operands whose tail stays open: a name, a path and a where body.
        // A where body that a comparison closes is bare on that comparison's left, so it takes two more levels around it.
        string[] closed = ["any R where (A is B)"];
        return one.Concat(Fill(one)).Concat(Fill(Fill(["A", "R P", "any R where (A)", .. closed]))).Concat(Fill(Fill(Fill(closed))));
    }

    [Test]
    public async Task Print_EveryFormInEverySlot_ReparsesToTheSameTree() {
        var session = TestCatalogs.Core.Language;
        var dsl = new DomainDslPrinter(session);
        DomainExpression Parse(string text) => DslExpressionFragment.Resolve(DslExpressionFragment.ParseExpressionFragment(text), session);
        var failures = new List<string>();
        var printedTrees = 0;

        foreach (var text in Expressions()) {
            DomainExpression tree;
            string printed;
            try {
                tree = Parse(text);
            }
            // The parser refuses some nestings (a match arm inside a match condition); there is no tree to print.
            catch (FormatException) {
                continue;
            }
            try {
                printed = StructuralExpressionPrinter.PrintExpression(tree);
            }
            // A date shifted from anything but a clock or a property has no spelling: refused by the printer, not misprinted.
            catch (Exception ex) when (ex is InvalidOperationException && ex.Message.StartsWith("Cannot print DateOperation", StringComparison.Ordinal)) {
                continue;
            }

            printedTrees++;
            if (dsl.PrintTestExpression(tree) is var product && product != printed)
                failures.Add($"{text}: the printers differ: '{printed}' and '{product}'");
            string again;
            try {
                again = DomainGraphCanon.Of(Parse(printed));
            }
            catch (FormatException ex) {
                failures.Add($"{text}: printed '{printed}', which does not parse: {ex.Message}");
                continue;
            }
            if (again != DomainGraphCanon.Of(tree))
                failures.Add($"{text}: printed '{printed}', which parses to another tree");
        }

        await Assert.That(printedTrees).IsGreaterThan(1000);
        await Assert.That(string.Join("\n", failures.Take(40).Prepend(failures.Count.ToString()))).IsEqualTo("0");
    }

    [Test]
    [Arguments("(Total > 1) is true")]
    [Arguments("(Flag is true) is (Total > 1)")]
    [Arguments("(any Items where Qty > 1) and Flag")]
    [Arguments("any Items where ((count Children where Qty > 1) > 0)")]
    public async Task Export_PolicyWithAGroupedOperand_ReparsesToTheSamePolicy(string policy) {
        static Domain Define(string text) => ExportedDomain(text);
        var first = Define($$"""
            domain A
            Order: entity { Total: Number Flag: Boolean Items: many Item P: policy { {{policy}} } }
            Item: entity { Qty: Number Children: many Item }
            """);
        var exported = new DomainDslPrinter(TestCatalogs.Core.Language).Print(first);
        var again = Define(exported);

        await Assert.That(PolicyOf(again)).IsEqualTo(PolicyOf(first));
    }

    private static string PolicyOf(Domain domain) =>
        DomainGraphCanon.Of(domain.Types.OfType<Entity>().Single(e => e.Name == "Order").Policies.Single().Expression);

    private static Domain ExportedDomain(string text) =>
        new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(new PolyDslParser(text).Parse()).Root
        ?? throw new InvalidOperationException("The domain did not build.");
}
