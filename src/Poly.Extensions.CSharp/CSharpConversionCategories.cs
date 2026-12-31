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
        var (category, traits) = CategorizeCore(conversion, system);
        return conversion.RangePreserving ? (category, traits & ~ConversionTraits.Lossy) : (category, traits);
    }

    private static (string Category, ConversionTraits Traits) CategorizeCore(
        ConversionMetadata conversion, ITypeSystem system) {
        var (source, target) = (conversion.SourceType, conversion.TargetType);
        if (system.Rule<INullLiteralConversionRules>()?.IsNullLiteral(source) == true)
            return (CSharpConversionNames.Null, ConversionTraits.None);
        return conversion.Kind switch {
            ConversionKind.Identity => (CSharpConversionNames.Identity, ConversionTraits.None),
            ConversionKind.ReferenceOrBoxing => (IsValue(source) ? CSharpConversionNames.Boxing : CSharpConversionNames.Reference, ConversionTraits.None),
            ConversionKind.ExplicitReference =>
                (IsValue(target) ? CSharpConversionNames.Unboxing : CSharpConversionNames.ExplicitReference, ConversionTraits.MayFail),
            ConversionKind.NullableLift => (CSharpConversionNames.NullableLift, ConversionTraits.None),
            ConversionKind.NullableUnwrap =>
                (CSharpConversionNames.NullableUnwrap, ConversionTraits.MayFail | UnderlyingTraits(conversion, system)),
            ConversionKind.NullableLifted => (CSharpConversionNames.NullableLifted, UnderlyingTraits(conversion, system)),
            ConversionKind.Numeric or ConversionKind.NativeInteger => Numeric(source, target, conversion, system),
            ConversionKind.EnumNumeric => (CSharpConversionNames.Enumeration, EnumTraits(source, target, AppliedImplicitly(conversion, source, target, system))),
            // Nullable<T>'s own op_Explicit is how the platform states T? to T; C# defines it as the unwrap.
            ConversionKind.Declared when system.NullableOf(source) is { } underlying && system.IsSame(underlying, target) =>
                (CSharpConversionNames.NullableUnwrap, ConversionTraits.MayFail),
            // decimal's numeric conversions are the CLR's op_* members, and still C#'s numeric conversions.
            ConversionKind.Declared => IsNumeric(source) && IsNumeric(target)
                ? Numeric(source, target, conversion, system)
                : (CSharpConversionNames.UserDefined, ConversionTraits.None),
            ConversionKind.BuiltIn => (CSharpConversionNames.BuiltIn, ConversionTraits.None),
            _ => throw new UnreachableException($"no conversion of kind '{conversion.Kind}' is recorded."),
        };
    }

    public bool IsCrossFamilyConversion(ConversionMetadata conversion) {
        ArgumentNullException.ThrowIfNull(conversion);
        if (!conversion.IsImplicit)
            return false;
        var source = conversion.SourceType;
        var target = conversion.TargetType;
        return conversion.Kind is ConversionKind.EnumNumeric
            || (conversion.Kind is ConversionKind.ReferenceOrBoxing && IsValue(source) && !IsValue(target));
    }

    private static ConversionTraits UnderlyingTraits(ConversionMetadata conversion, ITypeSystem system) {
        var source = system.NullableOf(conversion.SourceType) ?? conversion.SourceType;
        var target = system.NullableOf(conversion.TargetType) ?? conversion.TargetType;
        return conversion.InnerKind switch {
            ConversionKind.Numeric or ConversionKind.NativeInteger => Numeric(source, target, conversion, system).Traits,
            ConversionKind.Declared when IsNumeric(source) && IsNumeric(target) =>
                Numeric(source, target, conversion, system).Traits,
            ConversionKind.EnumNumeric => EnumTraits(source, target, AppliedImplicitly(conversion, source, target, system)),
            _ => ConversionTraits.None,
        };
    }

    private static (string Category, ConversionTraits Traits) Numeric(
        ITypeDefinition source, ITypeDefinition target, ConversionMetadata conversion, ITypeSystem system) {
        var pairIsImplicit = system.Conversion(source, target) is { Kind: ConversionOperatorKind.Implicit };
        var appliedImplicitly = conversion.IsImplicit
            && (pairIsImplicit || ConstantAppliesImplicitly(conversion, source, target, system));
        return CSharpConversionNames.Numeric(ShapeOf(source), ShapeOf(target), pairIsImplicit, appliedImplicitly);
    }

    private static bool AppliedImplicitly(
        ConversionMetadata conversion, ITypeDefinition source, ITypeDefinition target, ITypeSystem system) =>
        conversion.IsImplicit
        && (conversion.Constant is null || ConstantAppliesImplicitly(conversion, source, target, system));

    private static bool ConstantAppliesImplicitly(
        ConversionMetadata conversion, ITypeDefinition source, ITypeDefinition target, ITypeSystem system) =>
        conversion.Constant is { } constant
        && system.Rule<IConstantConversionRules>()?.ConstantConversion(source, target, constant, system)
            is { } kind && kind is not ConversionKind.None;

    private static ConversionTraits EnumTraits(ITypeDefinition source, ITypeDefinition target, bool isImplicit) =>
        CSharpConversionNames.EnumTraits(IntegerShapeOf(source), IntegerShapeOf(target), isImplicit);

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
