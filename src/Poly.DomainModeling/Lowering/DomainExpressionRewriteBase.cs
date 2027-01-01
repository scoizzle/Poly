using Poly.DomainModeling.Dispatch;
using Poly.DomainModeling.Ontology;

using Add = Poly.DomainModeling.Ontology.Add;
using And = Poly.DomainModeling.Ontology.And;
using Divide = Poly.DomainModeling.Ontology.Divide;
using Modulo = Poly.DomainModeling.Ontology.Modulo;
using Multiply = Poly.DomainModeling.Ontology.Multiply;
using Negate = Poly.DomainModeling.Ontology.Negate;
using Not = Poly.DomainModeling.Ontology.Not;
using Or = Poly.DomainModeling.Ontology.Or;
using Subtract = Poly.DomainModeling.Ontology.Subtract;

namespace Poly.DomainModeling.Lowering;
/// <summary>
/// Shared full-tree <see cref="DomainExpression"/> rewrite base (coh-d1).
/// Composite nodes recurse into children through <see cref="DomainExpressionDispatch{TResult}.Route"/>
/// (single switch ownership for the hierarchy); leaf nodes default to identity.
/// Subclasses override only the leaves they transform — the composite
/// reconstruction no longer needs to be duplicated per concern.
///
/// <para>Fail-loud: <see cref="Default"/> throws if a concrete rewrite leaves a
/// new expression subtype unhandled (no silent pass-through).</para>
/// </summary>
public abstract class DomainExpressionRewriteBase : DomainExpressionDispatch<DomainExpression> {
    /// <summary>
    /// Catch-all for expression subtypes not overridden by a concrete rewrite.
    /// Fail-loud instead of silently returning the node unchanged.
    /// </summary>
    protected sealed override DomainExpression Default() =>
        throw new NotSupportedException(
            $"Expression subtype not handled by rewrite '{GetType().Name}'. " +
            "Override the subtype method or the base identity leaf.");

    // ── Leaf nodes — identity by default ─────────────────────────

    protected override DomainExpression PropertyAccess(PropertyAccess e) => e;
    protected override DomainExpression ParameterAccess(ParameterAccess e) => e;
    protected override DomainExpression ActorReference(ActorReference e) => e;
    protected override DomainExpression ActorHasRole(ActorHasRole e) => e;
    protected override DomainExpression QualifiedPolicyReference(QualifiedPolicyReference e) => e;
    protected override DomainExpression MemberAccess(MemberAccess e) =>
        e with { Id = e.Id, Target = Route(e.Target) };
    protected override DomainExpression Literal(Literal e) => e;

    // ── Composite nodes — recurse into children ──────────────────
    // A rewritten expression is the same expression: it keeps its identity.

    protected override DomainExpression And(And e) =>
        e with { Id = e.Id, Left = Route(e.Left), Right = Route(e.Right) };
    protected override DomainExpression Or(Or e) =>
        e with { Id = e.Id, Left = Route(e.Left), Right = Route(e.Right) };
    protected override DomainExpression Not(Not e) =>
        e with { Id = e.Id, Operand = Route(e.Operand) };
    protected override DomainExpression Comparison(Comparison e) =>
        e with { Id = e.Id, Left = Route(e.Left), Right = Route(e.Right) };
    protected override DomainExpression Add(Add e) =>
        e with { Id = e.Id, Left = Route(e.Left), Right = Route(e.Right) };
    protected override DomainExpression Subtract(Subtract e) =>
        e with { Id = e.Id, Left = Route(e.Left), Right = Route(e.Right) };
    protected override DomainExpression Multiply(Multiply e) =>
        e with { Id = e.Id, Left = Route(e.Left), Right = Route(e.Right) };
    protected override DomainExpression Divide(Divide e) =>
        e with { Id = e.Id, Left = Route(e.Left), Right = Route(e.Right) };
    protected override DomainExpression Negate(Negate e) =>
        e with { Id = e.Id, Operand = Route(e.Operand) };
    protected override DomainExpression Modulo(Modulo e) =>
        e with { Id = e.Id, Left = Route(e.Left), Right = Route(e.Right) };
    protected override DomainExpression OwnedAccess(OwnedAccess e) =>
        e with { Id = e.Id, Inner = Route(e.Inner) };
    protected override DomainExpression Exists(Exists e) =>
        e with { Id = e.Id, Target = Route(e.Target) };
    protected override DomainExpression NotExists(NotExists e) =>
        e with { Id = e.Id, Target = Route(e.Target) };
    protected override DomainExpression AnyExpr(AnyExpr e) =>
        e with { Id = e.Id, Body = Route(e.Body) };
    protected override DomainExpression AllExpr(AllExpr e) =>
        e with { Id = e.Id, Body = Route(e.Body) };
    protected override DomainExpression NoneExpr(NoneExpr e) =>
        e with { Id = e.Id, Body = Route(e.Body) };
    protected override DomainExpression CountExpr(CountExpr e) =>
        e with { Id = e.Id, Body = e.Body is null ? null : Route(e.Body) };
    protected override DomainExpression SumExpr(SumExpr e) => e;
    protected override DomainExpression MatchExpr(MatchExpr e) =>
        e with { Id = e.Id, Arms = e.Arms.Select(a => new MatchArm(Route(a.Condition), Route(a.Value))).ToList(), Else = Route(e.Else) };
    protected override DomainExpression FunctionCall(FunctionCall e) =>
        e with { Id = e.Id, Arguments = e.Arguments.Select(Route).ToList() };
    protected override DomainExpression RelationshipNavigation(RelationshipNavigation e) =>
        e with { Id = e.Id, TargetProperty = Route(e.TargetProperty) };

    protected override DomainExpression Library(DomainExpression expr) =>
        expr.MapChildren(Route);
}