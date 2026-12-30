using System.Globalization;

using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.CSharp;

/// <summary>C#'s implicit constant-expression conversions: an int constant into the integral targets whose range
/// holds it (including a non-negative value into <c>nuint</c>), a non-negative long constant into <c>ulong</c>, and
/// constant zero into any enum (and through the shared nullable path, its nullable form). All are constant
/// conversions, not runtime numeric or cross-family narrowing.</summary>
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
        if (shapes.IsEnumType(target)) {
            return !shapes.IsEnumType(source) && IsIntegral(sourceShape) && IsZero(constant)
                ? ConversionKind.Numeric : null;
        }
        if (targetShape is not { } targetIntegral || !IsIntegral(targetIntegral))
            return null;
        if (sourceShape is PrimitiveShape.Int32 && constant is int i) {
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
        if (sourceShape is PrimitiveShape.Int64 && constant is long l)
            return targetShape is PrimitiveShape.UInt64 && l >= 0 ? ConversionKind.Numeric : null;
        return null;
    }

    private static bool IsIntegral(PrimitiveShape? shape) => shape is
        PrimitiveShape.SByte or PrimitiveShape.Byte or PrimitiveShape.Int16 or PrimitiveShape.UInt16
        or PrimitiveShape.Int32 or PrimitiveShape.UInt32 or PrimitiveShape.Int64 or PrimitiveShape.UInt64
        or PrimitiveShape.Character or PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt;

    private static bool IsZero(object constant) => TryIntegral(constant) is 0m;

    private static decimal? TryIntegral(object? value) => value switch {
        sbyte v => v,
        byte v => v,
        short v => v,
        ushort v => v,
        int v => v,
        uint v => v,
        long v => v,
        ulong v => v,
        char v => v,
        nint v => (long)v,
        nuint v => (ulong)v,
        Enum e => Convert.ToDecimal(Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType()), CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
        _ => null,
    };
}
