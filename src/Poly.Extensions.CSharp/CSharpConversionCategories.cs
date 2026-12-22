using System.Diagnostics;

using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Extensions.CSharp;

/// <summary>
/// C#'s names for its conversions and what each can do to a value (C# standard §10.2, §10.3). The shared rule table owns
/// the kind; this only describes it. A nullable form carries the traits of the conversion underneath, and a user-defined
/// operator carries none, because its body, not the language, decides what it does.
/// </summary>
internal sealed class CSharpConversionCategories : IConversionCategoryRule {
    public static CSharpConversionCategories Instance { get; } = new();

    public (string Category, ConversionTraits Traits) Categorize(ConversionMetadata conversion, ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(conversion);
        ArgumentNullException.ThrowIfNull(system);
        var (source, target) = (conversion.SourceType, conversion.TargetType);
        return conversion.Kind switch {
            ConversionKind.Identity => ("csharp.identity", ConversionTraits.None),
            ConversionKind.ReferenceOrBoxing => (IsValue(source) ? "csharp.boxing" : "csharp.reference", ConversionTraits.None),
            ConversionKind.ExplicitReference =>
                (IsValue(target) ? "csharp.unboxing" : "csharp.reference.explicit", ConversionTraits.MayFail),
            ConversionKind.NullableLift => ("csharp.nullable.lift", ConversionTraits.None),
            ConversionKind.NullableUnwrap =>
                ("csharp.nullable.unwrap", ConversionTraits.MayFail | UnderlyingTraits(conversion, system)),
            ConversionKind.NullableLifted => ("csharp.nullable.lifted", UnderlyingTraits(conversion, system)),
            ConversionKind.Numeric or ConversionKind.NativeInteger => Numeric(source, target, conversion.IsImplicit, system),
            ConversionKind.EnumNumeric => ("csharp.enum", EnumTraits(source, target, conversion.IsImplicit)),
            // Nullable<T>'s own op_Explicit is how the platform states T? to T; C# defines it as the unwrap.
            ConversionKind.Declared when system.NullableOf(source) is { } underlying && system.IsSame(underlying, target) =>
                ("csharp.nullable.unwrap", ConversionTraits.MayFail),
            // decimal's numeric conversions are the CLR's op_* members, and still C#'s numeric conversions.
            ConversionKind.Declared => IsNumeric(source) && IsNumeric(target)
                ? Numeric(source, target, conversion.IsImplicit, system)
                : ("csharp.user-defined", ConversionTraits.None),
            ConversionKind.BuiltIn => ("csharp.built-in", ConversionTraits.None),
            _ => throw new UnreachableException($"no conversion of kind '{conversion.Kind}' is recorded."),
        };
    }

    private static ConversionTraits UnderlyingTraits(ConversionMetadata conversion, ITypeSystem system) {
        var source = system.NullableOf(conversion.SourceType) ?? conversion.SourceType;
        var target = system.NullableOf(conversion.TargetType) ?? conversion.TargetType;
        return conversion.InnerKind switch {
            ConversionKind.Numeric or ConversionKind.NativeInteger => Numeric(source, target, conversion.IsImplicit, system).Traits,
            ConversionKind.Declared when IsNumeric(source) && IsNumeric(target) =>
                Numeric(source, target, conversion.IsImplicit, system).Traits,
            ConversionKind.EnumNumeric => EnumTraits(source, target, conversion.IsImplicit),
            _ => ConversionTraits.None,
        };
    }

    private static (string Category, ConversionTraits Traits) Numeric(
        ITypeDefinition source, ITypeDefinition target, bool isImplicit, ITypeSystem system) {
        var traits = NumericTraits(ShapeOf(source), ShapeOf(target));
        if (system.Conversion(source, target) is { Kind: ConversionOperatorKind.Implicit })
            return (traits.HasFlag(ConversionTraits.Lossy) ? "csharp.numeric.lossy" : "csharp.numeric.widening", traits);
        // An implicit site the pair does not convert implicitly at is §10.2.11's constant expression, which the compiler
        // accepts only when the target holds the value.
        return isImplicit
            ? ("csharp.numeric.constant", ConversionTraits.None)
            : ("csharp.numeric.explicit", traits);
    }

    /// <summary>§10.2.4 converts only the constant zero implicitly; every other enum conversion converts the underlying
    /// integers.</summary>
    private static ConversionTraits EnumTraits(ITypeDefinition source, ITypeDefinition target, bool isImplicit) =>
        isImplicit ? ConversionTraits.None : NumericTraits(IntegerShapeOf(source), IntegerShapeOf(target));

    /// <summary>What a numeric conversion can do, from the values each side holds. An unknown side is reported lossy.</summary>
    private static ConversionTraits NumericTraits(PrimitiveShape? source, PrimitiveShape? target) {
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
        _ => throw new UnreachableException($"'{shape}' is not an integer shape."),
    };

    private static PrimitiveShape? ShapeOf(ITypeDefinition definition) => CSharpTypeSystem.Shared.ShapeOf(definition);

    /// <summary>An enum's underlying integer, or the definition's own shape. A declaration has no syntax for the
    /// underlying type, so a declared enum's is C#'s default, <c>int</c> (§19.2).</summary>
    private static PrimitiveShape? IntegerShapeOf(ITypeDefinition definition) => definition switch {
        ClrTypeDefinition { RuntimeType: { IsEnum: true } type } clr =>
            ShapeOf(clr.Provider.GetTypeDefinition(Enum.GetUnderlyingType(type))),
        _ when CSharpTypeSystem.Shared.IsEnumType(definition) => PrimitiveShape.Int32,
        _ => ShapeOf(definition),
    };

    private static bool IsNumeric(ITypeDefinition definition) =>
        ShapeOf(definition) is not null and not PrimitiveShape.Boolean;

    private static bool IsValue(ITypeDefinition definition) =>
        CSharpTypeSystem.Shared.HasValueSemantics(definition) || CSharpTypeSystem.Shared.IsEnumType(definition);
}
