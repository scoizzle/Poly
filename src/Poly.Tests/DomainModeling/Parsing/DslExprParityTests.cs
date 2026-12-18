using Poly.DomainModeling.Ontology;
// Disambiguate from Poly.AbstractSyntax.Nodes records imported via global usings.
using Add = Poly.DomainModeling.Ontology.Add;
using And = Poly.DomainModeling.Ontology.And;
using Divide = Poly.DomainModeling.Ontology.Divide;
using Multiply = Poly.DomainModeling.Ontology.Multiply;
using Not = Poly.DomainModeling.Ontology.Not;
using Or = Poly.DomainModeling.Ontology.Or;
using Subtract = Poly.DomainModeling.Ontology.Subtract;

namespace Poly.Tests.DomainModeling.Parsing;

// ─── Expression regression corpus ───
// Same frozen canonical IR oracles:
// DslExpressionFragment (standalone expr, the table-driven driver) + the product parse.
// Never delete cases; every case parses to the exact frozen IR or rejects loud.

public sealed class DslExprParityTests {
    private static DomainExpression V2Parse(string expr) =>
        DslExpressionFragment.ParseExpressionFragment(expr);

    private static async Task AssertRejects(string expr) {
        await Assert.That(() => V2Parse(expr)).Throws<FormatException>();
    }

    /// <summary>Normalized structural text for a DomainExpression (Id-agnostic).</summary>
    internal static string Canonical(DomainExpression e) => e switch {
        PropertyAccess p => $"Prop({p.Name})",
        ParameterAccess p => $"Param({p.Name})",
        Literal l => $"Lit({l.Value ?? "null"})",
        OwnedAccess o => $"Owned({o.OwnedName},{Canonical(o.Inner)})",
        Exists x => $"Exists({Canonical(x.Target)})",
        NotExists x => $"NotExists({Canonical(x.Target)})",
        Add a => $"Add({Canonical(a.Left)},{Canonical(a.Right)})",
        Subtract s => $"Sub({Canonical(s.Left)},{Canonical(s.Right)})",
        Multiply m => $"Mul({Canonical(m.Left)},{Canonical(m.Right)})",
        Divide d => $"Div({Canonical(d.Left)},{Canonical(d.Right)})",
        DateOperation d => $"DateOp({Canonical(d.Date)},{Canonical(d.Offset)},{d.Kind})",
        RelationshipNavigation n => $"Nav({n.RelationshipName},{Canonical(n.TargetProperty)})",
        AnyExpr a => $"Any({a.RelationshipName},{Canonical(a.Body)})",
        AllExpr a => $"All({a.RelationshipName},{Canonical(a.Body)})",
        NoneExpr n => $"None({n.RelationshipName},{Canonical(n.Body)})",
        CountExpr c => $"Count({c.RelationshipName},{(c.Body is null ? "-" : Canonical(c.Body))})",
        SumExpr s => $"Sum({s.RelationshipName},{s.PropertyName})",
        Comparison c => $"Cmp({Canonical(c.Left)},{c.Kind},{Canonical(c.Right)})",
        And a => $"And({Canonical(a.Left)},{Canonical(a.Right)})",
        Or o => $"Or({Canonical(o.Left)},{Canonical(o.Right)})",
        Not n => $"Not({Canonical(n.Operand)})",
        _ => throw new InvalidOperationException(
            $"Unmapped DomainExpression subtype '{e.GetType().Name}' in canonical oracle"),
    };

    // Driver side: the whole input is one expression or the parse throws.
    private static bool DriverAccepts(string expr) {
        try {
            V2Parse(expr);
            return true;
        }
        catch (FormatException) {
            return false;
        }
    }

    // Product side: full .poly parse whose policy body is the expression.
    internal static bool ProductAccepts(string expr) {
        var poly = $"domain D\nE: entity {{ P: policy {{ {expr} }} }}";
        try {
            new PolyDslParser(poly).Parse();
            return true;
        }
        catch (FormatException) {
            return false;
        }
    }

    [Test]
    [Arguments("1 + 2 * 3", true)]
    [Arguments("a and b or c", true)]
    [Arguments("Age >= 18", true)]
    [Arguments("not x", true)]
    [Arguments("not a > b", false)]
    [Arguments("1 +", false)]
    [Arguments("(1 + 2)", true)]
    [Arguments("(Age + 1) >= 18", true)]
    [Arguments("not not x", true)]
    [Arguments("(1 + 2", false)]
    public async Task Parity_ProductAndDriver_AgreeOnAcceptance(string expr, bool accepted) {
        await Assert.That(ProductAccepts(expr)).IsEqualTo(accepted);
        await Assert.That(DriverAccepts(expr)).IsEqualTo(accepted);
    }

    // ─── Frozen-IR regression corpus: the accepted shapes are rows of ExprDifferentialBaseline.txt ───

    [Test]
    public async Task Ir_FailClosed_Negatives() {
        await AssertRejects("1 +");
        await AssertRejects("(1 + 2");
        await AssertRejects("1 + + 2");
        await Assert.That(ProductAccepts("not a > b")).IsFalse();
        await Assert.That(ProductAccepts("a > b > c")).IsFalse();
    }
}