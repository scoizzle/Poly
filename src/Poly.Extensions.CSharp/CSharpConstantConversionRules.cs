using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.CSharp;

/// <summary>C#'s implicit constant-expression conversions: an int constant into the integral targets whose range
/// holds it (including a non-negative value into <c>nuint</c>), a non-negative long constant into <c>ulong</c>, and
/// constant zero into any enum (and through the shared nullable path, its nullable form).</summary>
internal sealed class CSharpConstantConversionRules : IConstantConversionRules {
    public static CSharpConstantConversionRules Instance { get; } = new();

    public ConversionKind? ConstantConversion(
        ITypeDefinition source, ITypeDefinition target, object constant, ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(constant);
        ArgumentNullException.ThrowIfNull(system);
        if (system.Rule<ITypeShapeRules>() is not { } shapes)
            return null;
        var sourceShape = shapes.ShapeOf(source);
        var targetShape = shapes.ShapeOf(target);
        if (sourceShape is PrimitiveShape.Int32 && constant is int i) {
            if (i == 0 && shapes.IsEnumType(target))
                return ConversionKind.EnumNumeric;
            var fits = targetShape switch {
                PrimitiveShape.SByte => i is >= sbyte.MinValue and <= sbyte.MaxValue,
                PrimitiveShape.Byte => i is >= byte.MinValue and <= byte.MaxValue,
                PrimitiveShape.Int16 => i is >= short.MinValue and <= short.MaxValue,
                PrimitiveShape.UInt16 => i is >= ushort.MinValue and <= ushort.MaxValue,
                PrimitiveShape.UInt32 or PrimitiveShape.UInt64 or PrimitiveShape.NativeUInt => i >= 0,
                _ => false,
            };
            return fits ? ConversionKind.Numeric : null;
        }
        if (sourceShape is PrimitiveShape.Int64 && constant is long l) {
            if (l == 0 && shapes.IsEnumType(target))
                return ConversionKind.EnumNumeric;
            return targetShape is PrimitiveShape.UInt64 && l >= 0
                ? ConversionKind.Numeric : null;
        }
        return null;
    }
}
