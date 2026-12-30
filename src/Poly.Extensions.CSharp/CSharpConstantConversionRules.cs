using System.Globalization;

using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.CSharp;

/// <summary>C#'s implicit constant-expression conversions: an int constant into the integral targets whose range
/// holds it (including a non-negative value into <c>nuint</c>), a non-negative long constant into <c>ulong</c>, a
/// constant enum member into an integral target that holds its value (an enum member initializer), and constant zero
/// into any enum (and through the shared nullable path, its nullable form). All are constant conversions, not runtime
/// numeric or cross-family narrowing.</summary>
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
        if (shapes.IsEnumType(source))
            return Fits(targetIntegral, constant) ? ConversionKind.Numeric : null;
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

    private static bool Fits(PrimitiveShape target, object constant) {
        if (TryIntegral(constant) is not { } value)
            return false;
        var (min, max) = target switch {
            PrimitiveShape.SByte => ((decimal)sbyte.MinValue, (decimal)sbyte.MaxValue),
            PrimitiveShape.Byte => ((decimal)byte.MinValue, (decimal)byte.MaxValue),
            PrimitiveShape.Int16 => ((decimal)short.MinValue, (decimal)short.MaxValue),
            PrimitiveShape.UInt16 or PrimitiveShape.Character => ((decimal)ushort.MinValue, (decimal)ushort.MaxValue),
            PrimitiveShape.Int32 => ((decimal)int.MinValue, (decimal)int.MaxValue),
            PrimitiveShape.UInt32 => ((decimal)uint.MinValue, (decimal)uint.MaxValue),
            PrimitiveShape.Int64 => ((decimal)long.MinValue, (decimal)long.MaxValue),
            PrimitiveShape.UInt64 => ((decimal)ulong.MinValue, (decimal)ulong.MaxValue),
            PrimitiveShape.NativeInt => ((decimal)int.MinValue, (decimal)int.MaxValue),
            PrimitiveShape.NativeUInt => ((decimal)uint.MinValue, (decimal)uint.MaxValue),
            _ => (0m, -1m),
        };
        return value >= min && value <= max;
    }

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
