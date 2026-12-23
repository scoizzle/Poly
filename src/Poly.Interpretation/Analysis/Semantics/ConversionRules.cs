using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.ConstantFolding;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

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
/// and <see cref="ITypeShapeRules"/>). Analysis and the value emitter both ask this table, so they share one
/// classification of whether a conversion exists and what kind it is. The table names no CLR type or spelling.
/// </summary>
internal static class ConversionRules {
    /// <summary>Classify the conversion from <paramref name="source"/> to <paramref name="target"/>. When
    /// <paramref name="explicitAllowed"/> is false only an implicit conversion is answered; an explicit-only one is
    /// <see cref="ConversionKind.None"/>.</summary>
    public static ConversionClassification Classify(
        ITypeSystem system, ITypeDefinition source, ITypeDefinition target, bool explicitAllowed,
        object? constant = null) {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        if (system.IsSame(source, target))
            return new(ConversionKind.Identity);

        // A bare null literal has no runtime type; the language system owns whether it converts and as what kind.
        if (source is NullLiteralTypeDefinition)
            return system.Rule<INullLiteralConversionRules>()?.NullLiteralConversion(target) is { } nullKind
                && nullKind is not ConversionKind.None
                ? new ConversionClassification(nullKind)
                : ConversionClassification.None;

        var sourceUnderlying = system.NullableOf(source);
        var targetUnderlying = system.NullableOf(target);

        // Assignability without conversion: reference/boxing conversions, and the lift from T to T?.
        if (system.IsAssignableWithoutConversion(target, source)) {
            if (targetUnderlying is not null && system.IsSame(targetUnderlying, source))
                return new(ConversionKind.NullableLift);
            return new(ConversionKind.ReferenceOrBoxing);
        }

        // C# user-defined conversions are considered before the built-in nullable conversions: a declared operator
        // to the nullable target itself, or (for a value-type source) to its underlying type lifted to the nullable target.
        if (sourceUnderlying is not null || targetUnderlying is not null) {
            if (TryDeclaredConversion(system, source, target, explicitAllowed) is { } direct)
                return direct;
            if (sourceUnderlying is null && targetUnderlying is not null && IsValueType(system, source)
                && TryDeclaredConversion(system, source, targetUnderlying, explicitAllowed) is { } lifted)
                return new(ConversionKind.NullableLifted, lifted.Method, ConversionKind.Declared);
        }

        if (sourceUnderlying is not null && targetUnderlying is not null) {
            if (system.IsSame(sourceUnderlying, targetUnderlying))
                return new(ConversionKind.Identity);
            var inner = Classify(system, sourceUnderlying, targetUnderlying, explicitAllowed, constant);
            return inner.Exists
                ? new(ConversionKind.NullableLifted, inner.Method, inner.Kind)
                : ConversionClassification.None;
        }
        if (sourceUnderlying is not null) {
            // T? -> interface/base boxing: the nullable boxes to T, then T boxes to the reference target.
            if (targetUnderlying is null
                && system.Conversion(source, target) is { Kind: ConversionOperatorKind.Implicit, Method: null })
                return new(ConversionKind.ReferenceOrBoxing);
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
                // A form that states a conversion of its own (a null literal, a target-typed expression) answers first.
                if (system.Conversion(source, target) is { Kind: ConversionOperatorKind.Implicit, Method: null })
                    return new(ConversionKind.BuiltIn);
                // A reference unboxes into a nullable value type only when its underlying type is assignable to it.
                return explicitAllowed && system.IsAssignableWithoutConversion(source, targetUnderlying)
                    ? new(ConversionKind.ExplicitReference)
                    : ConversionClassification.None;
            }
            // S -> U? where S -> U is a conversion (S -> S? was the lift above).
            var inner = Classify(system, source, targetUnderlying, explicitAllowed, constant);
            if (!inner.Exists || inner.Kind is ConversionKind.Identity or ConversionKind.ReferenceOrBoxing
                or ConversionKind.ExplicitReference or ConversionKind.NullableLift
                or ConversionKind.NullableUnwrap or ConversionKind.NullableLifted)
                return inner.Kind is ConversionKind.Identity ? new(ConversionKind.NullableLift) : ConversionClassification.None;
            return new(ConversionKind.NullableLifted, inner.Method, inner.Kind);
        }

        // Explicit reference conversions: downcasts and unboxing into a non-nullable value type. A platform that states its
        // own implicit conversion for the pair (a value narrowed into a constrained subtype) answers below instead.
        if (system.IsAssignableWithoutConversion(source, target)
            && system.Conversion(source, target) is not { Kind: ConversionOperatorKind.Implicit, Method: null })
            return explicitAllowed ? new(ConversionKind.ExplicitReference) : ConversionClassification.None;

        // Native integer built-in conversions (C# 11): the target's numeric rule answers.
        if (system.Rule<INumericConversionRules>()?.ImplicitConversion(target, source, system) is { } nativeKind) {
            if (!explicitAllowed && nativeKind is not ConversionOperatorKind.Implicit)
                return ConversionClassification.None;
            return new(ConversionKind.NativeInteger);
        }

        if (ConstantConversion(system, source, target, constant) is { } constantKind)
            return constantKind;

        if (explicitAllowed
            && system.Conversion(source, target) is { Kind: ConversionOperatorKind.Explicit, Method: null }
            && !IsValueType(system, source) && !IsValueType(system, target))
            return new(ConversionKind.ExplicitReference);

        // The platform's conversion: a declared method, or one it applies itself. The latter is numeric only between
        // two numeric types; anything else (text to a number, a date to text) is a built-in conversion.
        if (system.Conversion(source, target) is { } conversion) {
            if (!explicitAllowed && conversion.Kind is not ConversionOperatorKind.Implicit)
                return ConversionClassification.None;
            return conversion.Method is { } method
                ? new(ConversionKind.Declared, method)
                : new(IsNumeric(system, source) && IsNumeric(system, target)
                    ? ConversionKind.Numeric : ConversionKind.BuiltIn);
        }

        // Enum <-> numeric (and enum <-> enum) explicit conversions: the platform states no operator for them.
        if (explicitAllowed
            && (IsEnum(system, source) || IsEnum(system, target))
            && IsEnumNumeric(system, source) && IsEnumNumeric(system, target))
            return new(ConversionKind.EnumNumeric);

        return ConversionClassification.None;
    }

    /// <summary>The compile-time constant value of a node: a literal, a folded replacement, a const
    /// local's or const field's declared value, or null when not constant.</summary>
    internal static object? ConstantValueOf(INodeMetadataProvider? provider, Poly.AbstractSyntax.Node? node) {
        if (provider is null || node is null)
            return null;
        var effective = provider.GetEffectiveNode(node);
        if (effective is Constant { Value: { } literal })
            return literal;
        if (provider.GetMetadata<ConstantValueMetadata>(node)?.Value is { } direct)
            return direct;
        if (provider.GetMetadata<ConstantValueMetadata>(effective)?.Value is { } folded)
            return folded;
        if (node is Poly.AbstractSyntax.Nodes.Variable variable
            && provider.GetMetadata<VariableAnalysisMetadata>(variable) is { } meta
            && meta.VariableReferences.TryGetValue(variable, out var declaration)
            && declaration is { IsConst: true }
            && provider.GetMetadata<ConstantValueMetadata>(declaration)?.Value is { } variableValue)
            return variableValue;
        if (node is Poly.AbstractSyntax.Nodes.Member member) {
            if (provider.GetResolvedMember(member) is AstFieldDefinition { Definition: { IsConst: true, DefaultValue: { } fieldValue } })
                return ConstantValueOf(provider, fieldValue);
            if (provider.GetResolvedMember(member) is Poly.Introspection.CommonLanguageRuntime.ClrTypeField { FieldInfo.IsLiteral: true } clrLiteral
                && clrLiteral.FieldInfo.GetRawConstantValue() is { } clrLiteralValue)
                return clrLiteralValue;
        }
        return null;
    }

    /// <summary>C#'s implicit constant-expression conversions: an int constant into the integral
    /// targets whose range holds it, a non-negative long constant into ulong, and constant zero
    /// into any enum (and through the nullable path, its nullable form).</summary>
    private static ConversionClassification? ConstantConversion(
        ITypeSystem system, ITypeDefinition source, ITypeDefinition target, object? constant) {
        if (constant is null || system.Rule<ITypeShapeRules>() is not { } shapes)
            return null;
        var sourceShape = shapes.ShapeOf(source);
        var targetShape = shapes.ShapeOf(target);
        if (sourceShape is PrimitiveShape.Int32 && constant is int i) {
            if (i == 0 && shapes.IsEnumType(target))
                return new(ConversionKind.EnumNumeric);
            var fits = targetShape switch {
                PrimitiveShape.SByte => i is >= sbyte.MinValue and <= sbyte.MaxValue,
                PrimitiveShape.Byte => i is >= byte.MinValue and <= byte.MaxValue,
                PrimitiveShape.Int16 => i is >= short.MinValue and <= short.MaxValue,
                PrimitiveShape.UInt16 => i is >= ushort.MinValue and <= ushort.MaxValue,
                PrimitiveShape.UInt32 => i >= 0,
                PrimitiveShape.UInt64 => i >= 0,
                _ => false,
            };
            return fits ? new(ConversionKind.Numeric) : null;
        }
        if (sourceShape is PrimitiveShape.Int64 && constant is long l) {
            if (l == 0 && shapes.IsEnumType(target))
                return new(ConversionKind.EnumNumeric);
            return targetShape is PrimitiveShape.UInt64 && l >= 0
                ? new(ConversionKind.Numeric) : null;
        }
        return null;
    }

    private static ConversionClassification? TryDeclaredConversion(
        ITypeSystem system, ITypeDefinition source, ITypeDefinition target, bool explicitAllowed) {
        if (system.Conversion(source, target) is not { Method: { } method } conversion)
            return null;
        if (!explicitAllowed && conversion.Kind is not ConversionOperatorKind.Implicit)
            return null;
        return new(ConversionKind.Declared, method);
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

    private static bool IsEnumNumeric(ITypeSystem system, ITypeDefinition definition) =>
        IsEnum(system, definition) || IsNumeric(system, definition);

    // Every primitive shape but Boolean; Character is C#'s char, a 16-bit integral type. A system that states no shapes
    // has no numeric type.
    private static bool IsNumeric(ITypeSystem system, ITypeDefinition definition) =>
        system.Rule<ITypeShapeRules>()?.ShapeOf(definition) is not null and not PrimitiveShape.Boolean;
}
