namespace Poly.Interpretation.Analysis.Semantics;

using Poly.Introspection;

/// <summary>
/// Interim rule (T-10 removes it): <c>Date + number</c> and <c>Date - number</c> add days. The type provider defines no
/// operator for the pair, so the compatibility analyzer rewrites the node to <c>AddDays</c> (a date of the left type) and
/// the resolver stamps the node with the same left type, which lets a parent read the stamp the rewrite will produce:
/// <c>(d + 1) + 2</c> is rewritten and <c>(d + 1) &gt; 5</c> is rejected, as before the provider typed arithmetic. A
/// non-nullable left beside a non-nullable decimal is not an offset: the provider judges that pair (no operator).
/// </summary>
internal static class DateOffsetRule {
    /// <summary>True when <paramref name="kind"/> is Add or Subtract, <paramref name="left"/> is a date type and <paramref name="right"/> a
    /// number the target's C# rule knows.</summary>
    public static bool Applies(ITypeSystem system, OperatorKind kind, ITypeDefinition left, ITypeDefinition right) =>
        kind is OperatorKind.Add or OperatorKind.Subtract
        && SyntaxTypeCompatibilityAnalyzer.IsDateCategory(system, left) && SyntaxTypeCompatibilityAnalyzer.IsNumberCategory(system, right)
        && system.Rule<ITypeShapeRules>() is { } rules
        // Fail closed (#998 T6a): the number is one the target's shape rule knows, nullable or not. A target with no shape
        // rule, or a foreign definition that answers "number", decides no offset.
        && rules.ShapeOf(system.NullableOf(right) ?? right) is not null
        && !(system.NullableOf(left) is null && rules.ShapeOf(right) is PrimitiveShape.Decimal);
}