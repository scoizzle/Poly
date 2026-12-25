using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.CSharp;

/// <summary>C#'s compound-assignment verdict (§12.21.4): its compound-assignable operators and its predefined
/// operators (built-ins, decimal's CLR operators, and enum bitwise operators).</summary>
public sealed class CSharpCompoundAssignmentRules : ICompoundAssignmentRules {
    public static CSharpCompoundAssignmentRules Instance { get; } = new();

    public bool IsCompoundAssignable(OperatorKind kind) => kind is
        OperatorKind.Add or OperatorKind.Subtract or OperatorKind.Multiply or OperatorKind.Divide
        or OperatorKind.Modulo or OperatorKind.BitwiseAnd or OperatorKind.BitwiseOr or OperatorKind.BitwiseXor
        or OperatorKind.ShiftLeft;

    public bool IsPredefinedOperator(
        ITypeSystem system, OperatorKind kind, ITypeDefinition destinationType, ITypeDefinition rightType) {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(destinationType);
        ArgumentNullException.ThrowIfNull(rightType);
        var shapes = system.Rule<ITypeShapeRules>();
        var leftUnderlying = system.NullableOf(destinationType) ?? destinationType;
        var rightUnderlying = system.NullableOf(rightType) ?? rightType;
        var resolution = system.Operator(kind, leftUnderlying, rightUnderlying);
        if (resolution is null)
            return shapes?.IsEnumType(leftUnderlying) == true
                && kind is OperatorKind.BitwiseAnd or OperatorKind.BitwiseOr or OperatorKind.BitwiseXor
                && system.IsSame(leftUnderlying, rightUnderlying);
        if (resolution.Method is null)
            return true;
        return shapes?.ShapeOf(resolution.DeclaringTypeDefinition) is PrimitiveShape.Decimal;
    }
}
