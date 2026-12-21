using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>C#'s constant-expression conversion in binary numeric promotion (§10.2.11): a non-negative
/// <c>int</c> constant beside <c>uint</c> or <c>ulong</c> converts to that unsigned type, so the operator
/// is selected at the unsigned type. A negative constant does not convert through the one
/// <see cref="ConversionRules"/> constant row, so it keeps the signed promotion (or stays an error beside
/// <c>ulong</c>), as in C#.</summary>
internal static class ConstantNumericPromotion {
    /// <summary>The operator kinds binary numeric promotion applies to.</summary>
    public static bool Applies(OperatorKind kind) => kind is
        OperatorKind.Add or OperatorKind.Subtract or OperatorKind.Multiply or OperatorKind.Divide or OperatorKind.Modulo
        or OperatorKind.Equal or OperatorKind.NotEqual or OperatorKind.LessThan or OperatorKind.LessThanOrEqual
        or OperatorKind.GreaterThan or OperatorKind.GreaterThanOrEqual
        or OperatorKind.BitwiseAnd or OperatorKind.BitwiseOr or OperatorKind.BitwiseXor;

    /// <summary>The unsigned operation type when one operand is <c>uint</c>/<c>ulong</c> and the
    /// other is an <c>int</c> constant that converts to it through the conversion rule table's
    /// constant row; otherwise false.</summary>
    public static bool TryUnsignedResult(
        ITypeSystem system, ITypeDefinition? leftType, object? leftConstant,
        ITypeDefinition? rightType, object? rightConstant, out ITypeDefinition? result) {
        if (TryUnsignedTarget(system, leftType, rightType, rightConstant, out result))
            return true;
        return TryUnsignedTarget(system, rightType, leftType, leftConstant, out result);
    }

    private static bool TryUnsignedTarget(
        ITypeSystem system, ITypeDefinition? unsignedType, ITypeDefinition? otherType, object? constant,
        out ITypeDefinition? result) {
        ArgumentNullException.ThrowIfNull(system);
        result = null;
        if (unsignedType is null || otherType is null)
            return false;
        var shapes = system.Rule<ITypeShapeRules>();
        if (shapes?.ShapeOf(unsignedType) is not (PrimitiveShape.UInt32 or PrimitiveShape.UInt64)
            || shapes.ShapeOf(otherType) is not PrimitiveShape.Int32
            || constant is not int)
            return false;
        if (!ConversionRules.Classify(system, otherType, unsignedType, explicitAllowed: false, constant).Exists)
            return false;
        result = unsignedType;
        return true;
    }
}
