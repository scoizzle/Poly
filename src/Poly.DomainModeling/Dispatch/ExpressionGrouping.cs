using Poly.DomainModeling.Libraries.Temporal;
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

namespace Poly.DomainModeling.Dispatch;

/// <summary>Where an operand is printed inside its parent expression.</summary>
public enum OperandPosition {
    AndLeft,
    ComparisonLeft,
    ComparisonRight,
    /// <summary>The value side of <c>Rel Prop op value</c>.</summary>
    PathComparisonRight,
    /// <summary>The left side of <c>+</c> or <c>-</c>.</summary>
    AdditiveLeft,
    /// <summary>The right side of <c>+</c> or <c>-</c>, or either side of <c>*</c>, <c>/</c> and <c>%</c>.</summary>
    ArithmeticOperand,
    NotOperand,
    NegateOperand,
    WhereBody,
}

/// <summary>
/// The one answer to "does this operand need its own parentheses?", for every printer of the DSL expression spelling.
/// The logical and arithmetic operators always print their own pair, so they never do; the forms that print bare
/// (a comparison, a prefix, a <c>where</c> body, a path, a shifted date) need one where the parser would otherwise
/// give their tail to the parent operator, or the parent's to them. Printing and parsing again gives the same tree.
/// </summary>
public static class ExpressionGrouping {
    /// <summary>True when <paramref name="operand"/> must be printed inside parentheses at <paramref name="position"/>.</summary>
    public static bool NeedsGroup(DomainExpression operand, OperandPosition position) {
        ArgumentNullException.ThrowIfNull(operand);
        return position switch {
            OperandPosition.AndLeft => EndsInWhereBody(operand),
            OperandPosition.WhereBody => HoldsBareWhere(operand),
            OperandPosition.ComparisonLeft => operand is Comparison or Not or NotExists || EndsInPath(operand) || (EndsInWhereBody(operand) && !IsClosedByAComparison(operand)),
            OperandPosition.ComparisonRight => operand is Comparison or Not or NotExists,
            OperandPosition.PathComparisonRight => operand is Comparison or Not or NotExists or DateOperation,
            OperandPosition.AdditiveLeft => operand is Comparison or Not or NotExists || EndsInWhereBody(operand),
            OperandPosition.ArithmeticOperand => operand is Comparison or Not or NotExists or DateOperation || EndsInWhereBody(operand),
            OperandPosition.NotOperand => operand is Comparison or Not or And or Or or Add or Subtract or Multiply or Divide or Modulo,
            OperandPosition.NegateOperand => operand is Comparison or Not or NotExists or Negate or DateOperation,
            _ => throw new ArgumentOutOfRangeException(nameof(position), position, null),
        };
    }

    /// <summary>
    /// The printed text ends inside a <c>where</c> body, which takes every operator after it down to <c>and</c>.
    /// </summary>
    private static bool EndsInWhereBody(DomainExpression expression) => expression switch {
        AnyExpr or AllExpr or NoneExpr or CountExpr { Body: not null } => true,
        RelationshipNavigation { TargetProperty: PropertyAccess } => false,
        RelationshipNavigation { TargetProperty: Comparison { Left: PropertyAccess } c } =>
            !NeedsGroup(c.Right, OperandPosition.PathComparisonRight) && EndsInWhereBody(c.Right),
        RelationshipNavigation => true,
        Comparison c => !NeedsGroup(c.Right, OperandPosition.ComparisonRight) && EndsInWhereBody(c.Right),
        Not n => !NeedsGroup(n.Operand, OperandPosition.NotOperand) && EndsInWhereBody(n.Operand),
        Negate n => !NeedsGroup(n.Operand, OperandPosition.NegateOperand) && EndsInWhereBody(n.Operand),
        OwnedAccess o => EndsInWhereBody(o.Inner),
        _ => false,
    };

    /// <summary>
    /// The printed text has a <c>where</c> outside any parentheses, which a <c>where</c> body may not: at its tail, or on
    /// the left of a comparison that <see cref="IsClosedByAComparison"/> lets print bare.
    /// </summary>
    private static bool HoldsBareWhere(DomainExpression expression) =>
        EndsInWhereBody(expression) || expression switch {
            Comparison c => !NeedsGroup(c.Left, OperandPosition.ComparisonLeft) && HoldsBareWhere(c.Left),
            OwnedAccess o => HoldsBareWhere(o.Inner),
            _ => false,
        };

    /// <summary>The printed text ends in <c>Rel Prop</c>, which takes a comparison after it as <c>Rel Prop op value</c>.</summary>
    private static bool EndsInPath(DomainExpression expression) => expression switch {
        RelationshipNavigation { TargetProperty: PropertyAccess } => true,
        RelationshipNavigation { TargetProperty: Comparison { Left: PropertyAccess } c } =>
            !NeedsGroup(c.Right, OperandPosition.PathComparisonRight) && EndsInPath(c.Right),
        Negate n => !NeedsGroup(n.Operand, OperandPosition.NegateOperand) && EndsInPath(n.Operand),
        _ => false,
    };

    /// <summary>
    /// A <c>where</c> whose whole body is a comparison: comparisons do not chain, so one after it compares the outer
    /// form (<c>count Rel where Status is "Open" > 0</c>).
    /// </summary>
    private static bool IsClosedByAComparison(DomainExpression expression) => expression switch {
        AnyExpr e => IsClosedComparison(e.Body),
        AllExpr e => IsClosedComparison(e.Body),
        NoneExpr e => IsClosedComparison(e.Body),
        CountExpr { Body: { } body } => IsClosedComparison(body),
        RelationshipNavigation e => IsClosedComparison(e.TargetProperty),
        _ => false,
    };

    private static bool IsClosedComparison(DomainExpression body) =>
        body is Comparison c && !NeedsGroup(c, OperandPosition.WhereBody) && (NeedsGroup(c.Right, OperandPosition.ComparisonRight) || !EndsInPath(c.Right));
}
