using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Extensions.CSharp;

/// <summary>
/// C#'s name for each conversion and what a numeric one can do to a value, stated over <see cref="PrimitiveShape"/> so
/// that every C# front end, whatever its type model, describes the same pair the same way.
/// </summary>
public static class CSharpConversionNames {
    public const string Identity = "csharp.identity";
    public const string Reference = "csharp.reference";
    public const string ExplicitReference = "csharp.reference.explicit";
    public const string Boxing = "csharp.boxing";
    public const string Unboxing = "csharp.unboxing";
    public const string NullableLift = "csharp.nullable.lift";
    public const string NullableUnwrap = "csharp.nullable.unwrap";
    public const string NullableLifted = "csharp.nullable.lifted";
    public const string NumericWidening = "csharp.numeric.widening";
    public const string NumericLossy = "csharp.numeric.lossy";
    public const string NumericConstant = "csharp.numeric.constant";
    public const string NumericExplicit = "csharp.numeric.explicit";
    public const string Enumeration = "csharp.enum";
    public const string UserDefined = "csharp.user-defined";
    public const string BuiltIn = "csharp.built-in";
    public const string Null = "csharp.null";
    public const string Default = "csharp.default";
    public const string MethodGroup = "csharp.method-group";
    public const string Lambda = "csharp.lambda";
    public const string Tuple = "csharp.tuple";
    public const string InterpolatedString = "csharp.interpolated-string";
    public const string InterpolatedStringHandler = "csharp.interpolated-string-handler";
    public const string CollectionExpression = "csharp.collection-expression";
    public const string TargetTypedNew = "csharp.target-typed-new";
    public const string Conditional = "csharp.conditional";
    public const string Switch = "csharp.switch";
    public const string Throw = "csharp.throw";
    public const string StackAlloc = "csharp.stackalloc";
    public const string Span = "csharp.span";
    public const string InlineArray = "csharp.inline-array";
    public const string Pointer = "csharp.pointer";
    public const string Dynamic = "csharp.dynamic";
    public const string Union = "csharp.union";

    /// <summary>The name and traits of a conversion between two numeric types.</summary>
    /// <param name="source">The type converted from; null when its shape is unknown.</param>
    /// <param name="target">The type converted to; null when its shape is unknown.</param>
    /// <param name="pairIsImplicit">Whether C# converts every value of the pair implicitly.</param>
    /// <param name="appliedImplicitly">Whether the rule applied here is an implicit one.</param>
    public static (string Category, ConversionTraits Traits) Numeric(
        PrimitiveShape? source, PrimitiveShape? target, bool pairIsImplicit, bool appliedImplicitly) {
        var traits = NumericTraits(source, target);
        if (pairIsImplicit)
            return (traits.HasFlag(ConversionTraits.Lossy) ? NumericLossy : NumericWidening, traits);
        // An implicit site the pair does not convert implicitly at is §10.2.11's constant expression, which the compiler
        // accepts only when the target holds the value.
        return appliedImplicitly ? (NumericConstant, ConversionTraits.None) : (NumericExplicit, traits);
    }

    /// <summary>What an enum conversion can do, from the integers underneath. §10.2.4 converts only the constant zero
    /// implicitly; every other enum conversion converts the underlying integers.</summary>
    public static ConversionTraits EnumTraits(PrimitiveShape? source, PrimitiveShape? target, bool appliedImplicitly) =>
        appliedImplicitly ? ConversionTraits.None : NumericTraits(source, target);

    /// <summary>What a numeric conversion can do, from the values each side holds. An unknown side is reported lossy.</summary>
    public static ConversionTraits NumericTraits(PrimitiveShape? source, PrimitiveShape? target) {
        if (source is not { } from || target is not { } to)
            return ConversionTraits.Lossy;
        if (from == to)
            return ConversionTraits.None;
        // decimal throws outside its target's range (and so do float and double outside decimal's), checked or not.
        if (from is PrimitiveShape.Decimal)
            return to is PrimitiveShape.Float32 or PrimitiveShape.Float64
                ? ConversionTraits.Lossy : ConversionTraits.Lossy | ConversionTraits.MayFail;
        if (from is PrimitiveShape.Float32 or PrimitiveShape.Float64)
            return to switch {
                PrimitiveShape.Float64 => ConversionTraits.None,
                PrimitiveShape.Decimal => ConversionTraits.Lossy | ConversionTraits.MayFail,
                _ => ConversionTraits.Lossy,
            };
        var (signed, bits) = IntegerRange(from, asSource: true);
        var exact = to switch {
            PrimitiveShape.Decimal => true,
            PrimitiveShape.Float32 => bits <= 24,
            PrimitiveShape.Float64 => bits <= 53,
            _ => IntegerRange(to, asSource: false) is var (targetSigned, targetBits)
                && bits <= targetBits && (targetSigned || !signed),
        };
        return exact ? ConversionTraits.None : ConversionTraits.Lossy;
    }

    /// <summary>Whether the integer is signed, and its value bits. A native integer is as wide as the process, so it counts
    /// as 64-bit when it is read and 32-bit when it is written.</summary>
    private static (bool Signed, int Bits) IntegerRange(PrimitiveShape shape, bool asSource) => shape switch {
        PrimitiveShape.SByte => (true, 7),
        PrimitiveShape.Byte => (false, 8),
        PrimitiveShape.Int16 => (true, 15),
        PrimitiveShape.UInt16 or PrimitiveShape.Character => (false, 16),
        PrimitiveShape.Int32 => (true, 31),
        PrimitiveShape.UInt32 => (false, 32),
        PrimitiveShape.Int64 => (true, 63),
        PrimitiveShape.UInt64 => (false, 64),
        PrimitiveShape.NativeInt => (true, asSource ? 63 : 31),
        PrimitiveShape.NativeUInt => (false, asSource ? 64 : 32),
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "Not a numeric shape."),
    };
}
