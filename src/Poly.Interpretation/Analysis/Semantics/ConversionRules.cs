using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>The closed classification of one conversion between two type definitions.</summary>
internal enum ConversionKind {
    None,
    Identity,
    ReferenceOrBoxing,
    ExplicitReference,
    NullableLift,
    NullableUnwrap,
    NullableLifted,
    Numeric,
    NativeInteger,
    EnumIntegral,
    Declared,
}

/// <summary>The conversion rule table's verdict: what kind of conversion applies, the declared method when
/// <see cref="ConversionKind.Declared"/> (or the underlying declared method of a lifted/unwrapped conversion), and
/// the underlying conversion kind for a nullable form.</summary>
internal readonly record struct ConversionClassification(
    ConversionKind Kind, ITypeMethod? Method = null, ConversionKind Inner = ConversionKind.None) {
    public static readonly ConversionClassification None = new(ConversionKind.None);
    public bool Exists => Kind is not ConversionKind.None;
}

/// <summary>
/// The one conversion rule table: whether and how <paramref name="source"/> converts to <paramref name="target"/> is
/// answered here from the platform's answers (<see cref="ITypeSystem.IsAssignableWithoutConversion"/>,
/// <see cref="ITypeSystem.Conversion"/>, <see cref="ITypeSystem.NullableOf"/>, <see cref="INumericConversionRules"/>
/// and <see cref="ITypeShapeRules"/>). Analysis and the value emitter both ask this table, so they cannot disagree on
/// whether a conversion exists or what kind it is. The table names no CLR type or spelling.
/// </summary>
internal static class ConversionRules {
    /// <summary>Classify the conversion from <paramref name="source"/> to <paramref name="target"/>. When
    /// <paramref name="explicitAllowed"/> is false only an implicit conversion is answered; an explicit-only one is
    /// <see cref="ConversionKind.None"/>.</summary>
    public static ConversionClassification Classify(
        ITypeSystem system, ITypeDefinition source, ITypeDefinition target, bool explicitAllowed) {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        if (system.IsSame(source, target))
            return new(ConversionKind.Identity);

        var sourceUnderlying = system.NullableOf(source);
        var targetUnderlying = system.NullableOf(target);

        // Assignability without conversion: reference/boxing conversions, and the lift from T to T?.
        if (system.IsAssignableWithoutConversion(target, source)) {
            if (targetUnderlying is not null && system.IsSame(targetUnderlying, source))
                return new(ConversionKind.NullableLift);
            return new(ConversionKind.ReferenceOrBoxing);
        }

        if (sourceUnderlying is not null && targetUnderlying is not null) {
            if (system.IsSame(sourceUnderlying, targetUnderlying))
                return new(ConversionKind.Identity);
            var inner = Classify(system, sourceUnderlying, targetUnderlying, explicitAllowed);
            return inner.Exists
                ? new(ConversionKind.NullableLifted, inner.Method, inner.Kind)
                : ConversionClassification.None;
        }
        if (sourceUnderlying is not null) {
            // S? -> T (or S? -> U through an underlying conversion): C# explicit nullable conversion.
            if (!explicitAllowed)
                return ConversionClassification.None;
            var inner = Classify(system, sourceUnderlying, target, explicitAllowed: true);
            if (!inner.Exists || inner.Kind is ConversionKind.ExplicitReference or ConversionKind.NullableLift
                or ConversionKind.NullableUnwrap or ConversionKind.NullableLifted)
                return ConversionClassification.None;
            return new(ConversionKind.NullableUnwrap, inner.Method, inner.Kind);
        }
        if (targetUnderlying is not null) {
            if (!IsValueType(system, source)) {
                // A reference unboxes into a nullable value type only when its underlying type is assignable to it.
                return explicitAllowed && system.IsAssignableWithoutConversion(source, targetUnderlying)
                    ? new(ConversionKind.ExplicitReference)
                    : ConversionClassification.None;
            }
            // S -> U? where S -> U is a conversion (S -> S? was the lift above).
            var inner = Classify(system, source, targetUnderlying, explicitAllowed);
            if (!inner.Exists || inner.Kind is ConversionKind.Identity or ConversionKind.ReferenceOrBoxing
                or ConversionKind.ExplicitReference or ConversionKind.NullableLift
                or ConversionKind.NullableUnwrap or ConversionKind.NullableLifted)
                return inner.Kind is ConversionKind.Identity ? new(ConversionKind.NullableLift) : ConversionClassification.None;
            return new(ConversionKind.NullableLifted, inner.Method, inner.Kind);
        }

        // Explicit reference conversions: downcasts and unboxing into a non-nullable value type.
        if (system.IsAssignableWithoutConversion(source, target))
            return explicitAllowed ? new(ConversionKind.ExplicitReference) : ConversionClassification.None;

        // Native integer built-in conversions (C# 11): the target's numeric rule answers.
        if (system.Rule<INumericConversionRules>()?.ImplicitConversion(target, source, system) is { } nativeKind) {
            if (!explicitAllowed && nativeKind is not ConversionOperatorKind.Implicit)
                return ConversionClassification.None;
            return new(ConversionKind.NativeInteger);
        }

        // The platform's conversion: a declared method, or a built-in numeric conversion.
        if (system.Conversion(source, target) is { } conversion) {
            if (!explicitAllowed && conversion.Kind is not ConversionOperatorKind.Implicit)
                return ConversionClassification.None;
            return conversion.Method is { } method
                ? new(ConversionKind.Declared, method)
                : new(ConversionKind.Numeric);
        }

        // Enum <-> integral explicit conversions: the platform states no operator for them.
        if (explicitAllowed
            && ((IsEnum(system, source) && IsIntegral(system, target))
                || (IsIntegral(system, source) && IsEnum(system, target))))
            return new(ConversionKind.EnumIntegral);

        return ConversionClassification.None;
    }

    private static bool IsValueType(ITypeSystem system, ITypeDefinition definition) {
        var shapes = system.Rule<ITypeShapeRules>();
        return shapes is not null
            && (shapes.IsEnumType(definition)
                || shapes.ShapeOf(definition) is not null
                || shapes.HasValueSemantics(definition));
    }

    private static bool IsEnum(ITypeSystem system, ITypeDefinition definition) =>
        system.Rule<ITypeShapeRules>()?.IsEnumType(definition) == true;

    private static bool IsIntegral(ITypeSystem system, ITypeDefinition definition) =>
        system.Rule<ITypeShapeRules>()?.ShapeOf(definition) is PrimitiveShape.SByte or PrimitiveShape.Byte
            or PrimitiveShape.Int16 or PrimitiveShape.UInt16 or PrimitiveShape.Int32 or PrimitiveShape.UInt32
            or PrimitiveShape.Int64 or PrimitiveShape.UInt64 or PrimitiveShape.Character
            or PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt;
}
