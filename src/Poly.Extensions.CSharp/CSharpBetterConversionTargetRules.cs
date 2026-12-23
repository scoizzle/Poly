using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.CSharp;

/// <summary>C#'s better-conversion-target tie rule: between a signed and an unsigned integral target, the signed
/// target wins. Nullable targets compare by their underlying type; <c>nint</c> is signed and <c>nuint</c> is unsigned.
/// The unsigned set is <c>byte</c>, <c>ushort</c>, <c>uint</c>, <c>ulong</c> and <c>nuint</c>; <c>char</c> is not one.</summary>
internal sealed class CSharpBetterConversionTargetRules : IBetterConversionTargetRules {
    public static CSharpBetterConversionTargetRules Instance { get; } = new();

    public int CompareConversionTargets(ITypeDefinition first, ITypeDefinition second, ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(system);
        if (system.IsSame(first, second))
            return 0;
        if (system.Rule<ITypeShapeRules>() is not { } shapes)
            return 0;
        var firstShape = shapes.ShapeOf(system.NullableOf(first) ?? first);
        var secondShape = shapes.ShapeOf(system.NullableOf(second) ?? second);
        if (IsSignedIntegralShape(firstShape) && IsUnsignedIntegralShape(secondShape))
            return 1;
        if (IsUnsignedIntegralShape(firstShape) && IsSignedIntegralShape(secondShape))
            return -1;
        return 0;
    }

    private static bool IsSignedIntegralShape(PrimitiveShape? shape) =>
        shape is PrimitiveShape.SByte or PrimitiveShape.Int16 or PrimitiveShape.Int32 or PrimitiveShape.Int64
            or PrimitiveShape.NativeInt;

    private static bool IsUnsignedIntegralShape(PrimitiveShape? shape) =>
        shape is PrimitiveShape.Byte or PrimitiveShape.UInt16 or PrimitiveShape.UInt32 or PrimitiveShape.UInt64
            or PrimitiveShape.NativeUInt;
}
