using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Libraries.Temporal;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;

using static Poly.Tests.DomainModeling.Parsing.ModelKit;

using Action = Poly.DomainModeling.Ontology.Action;
using Duration = Poly.DomainModeling.Libraries.Temporal.Duration;

namespace Poly.Tests.DomainModeling.Parsing;

/// <summary>
/// StructuralExpressionPrinter (the neutral DomainModeling printer) and DomainDslPrinter (the Dsl front
/// end) must spell the same core/temporal expressions, constraints and action-fragment keys.
/// </summary>
public sealed class StructuralExpressionPrinterParityTests {
    private static readonly string[] ExpressionCorpus = [
        "Age >= 18",
        "(A and not B)",
        "Status is \"say \\\"hi\\\"\"",
        "x / (2 + Total)",
        "-Value + 3",
        "not (A or B)",
        "match { Flag -> 1, else -> 2 }",
        "match { Flag -> \"a\", else -> \"b\" }",
        "Order Price > 3",
        "Order Price is not 3",
        "Order Price > 3 + 4",
        "any Items where Qty > 0",
        "all Items where Qty <= 10",
        "none Items where Active",
        "count Items",
        "count Items where Qty > 1",
        "sum Items Price",
        "Items exists",
        "not Items exists",
        "Owned Address City",
        "Now",
        "Today",
        "Now - 12 Days",
        "DueDate + 14 Days",
        "Today + 1 Years",
        "Now - 2 Hours",
        "3 Days",
        "12 Months",
        "Now - 12 Days > DueDate",
        "Now + 2 Hours + 3 Minutes",
        "1.5 + 2.0",
        "true",
        "false",
        "null",
    ];

    [Test]
    public async Task ExpressionCorpus_MatchesDomainDslPrinter() {
        var session = TestCatalogs.Core.Language;
        var dslPrinter = new DomainDslPrinter(session);
        var failures = new List<string>();
        foreach (var text in ExpressionCorpus) {
            var expression = DslExpressionFragment.Resolve(
                DslExpressionFragment.ParseExpressionFragment(text), session);
            var neutral = Outcome(() => StructuralExpressionPrinter.PrintExpression(expression));
            var dsl = Outcome(() => dslPrinter.PrintTestExpression(expression));
            if (!string.Equals(neutral, dsl, StringComparison.Ordinal))
                failures.Add($"{text}: neutral '{neutral}' != dsl '{dsl}'");
        }
        await Assert.That(string.Join("\n", failures)).IsEqualTo("");
    }

    private static string Outcome(Func<string> print) {
        try {
            return "OK:" + print();
        }
        catch (Exception ex) {
            return $"!{ex.GetType().Name}:{ex.Message}";
        }
    }

    [Test]
    public async Task ConstraintCorpus_MatchesDomainDslPrinter() {
        var printer = new DomainDslPrinter();
        var constraints = new Constraint[] {
            new LengthConstraint(1, 5), new LengthConstraint(3, 3), new PatternConstraint("^[a-z]+\"$"),
            new RangeConstraint(1L, 10L), new RangeConstraint(null, 10.5m), new UniqueConstraint(),
            new OptionalConstraint(), new EqualityConstraint("x"),
            new DefaultValueConstraint(DomainExpression.Literal(3L)),
            new DefaultValueConstraint(new Now()), new RequiredConstraint(),
            new RelationalConstraint("O", RelationalOrdering.Less),
        };
        var failures = new List<string>();
        foreach (var constraint in constraints) {
            var neutral = StructuralExpressionPrinter.PrintConstraint(constraint);
            var dsl = printer.PrintConstraintText(constraint);
            if (!string.Equals(neutral, dsl, StringComparison.Ordinal))
                failures.Add($"{constraint.GetType().Name}: neutral '{neutral}' != dsl '{dsl}'");
        }
        await Assert.That(string.Join("\n", failures)).IsEqualTo("");
    }

    [Test]
    public async Task ActionFragmentKey_MatchesDomainDslPrinter() {
        var ok = new Policy("Ok", DomainExpression.Literal(true));
        var action = new Action("Go", InvocationResult.Void, [Prop("p", "Number")],
            [Assign("Total", Num(1)), To("Done")], [ok]);
        var stage = Stg("Draft", [action]) with {
            Policies = [ok],
            OnExitEffects = [Assign("Total", Num(2))],
        };
        var printer = new DomainDslPrinter();
        var neutral = StructuralExpressionPrinter.PrintActionFragmentKey(action, stage);
        var dsl = printer.PrintActionFragmentKey(action, stage);
        await Assert.That(neutral).IsEqualTo(dsl);
    }

    [Test]
    public async Task EscapeStringLiteral_MatchesDomainDslPrinter() {
        foreach (var value in new[] { "", "plain", "say \"hi\"", "a\\b", "quote \" and \\ slash" })
            await Assert.That(StructuralExpressionPrinter.EscapeStringLiteral(value))
                .IsEqualTo(DomainDslPrinter.EscapeStringLiteral(value));
    }
}
