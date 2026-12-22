using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>What a fact says about a conversion.</summary>
internal readonly record struct Classification(
    ConversionKind Kind, string Category, ConversionTraits Traits = ConversionTraits.None,
    ConversionKind Inner = ConversionKind.None, string? Method = null, bool IsKnown = true);

/// <summary>
/// Restates the compiler's <see cref="Conversion"/> in the neutral vocabulary, the way Poly's own rule table states the
/// same pair (<see cref="CSharpConversionNames"/> owns the shared names and numeric traits).
/// </summary>
internal sealed class ConversionClassifier(CSharpCompilation compilation) {
    /// <param name="source">The converted type, or null when the operand has none.</param>
    /// <param name="target">The type converted to.</param>
    /// <param name="conversion">The compiler's own verdict, neither an identity nor missing.</param>
    /// <param name="isUnwritten">False for a cast. A written cast of a constant is not the implicit constant conversion.</param>
    /// <param name="elementsReported">True for a tuple literal, whose elements are conversions of their own.</param>
    public Classification Classify(
        ITypeSymbol? source, ITypeSymbol target, Conversion conversion, bool isUnwritten, bool elementsReported) {
        if (conversion.IsUserDefined)
            return UserDefined(source, target, conversion.MethodSymbol);
        if (conversion.IsUnion)
            return new(ConversionKind.BuiltIn, CSharpConversionNames.Union, Method: MethodName(conversion.MethodSymbol));
        if (conversion.IsDefaultLiteral)
            return BuiltIn(CSharpConversionNames.Default);
        if (conversion.IsObjectCreation)
            return BuiltIn(CSharpConversionNames.TargetTypedNew);
        if (conversion.IsCollectionExpression)
            return BuiltIn(CSharpConversionNames.CollectionExpression);
        if (conversion.IsSwitchExpression)
            return BuiltIn(CSharpConversionNames.Switch);
        if (conversion.IsConditionalExpression)
            return BuiltIn(CSharpConversionNames.Conditional);
        if (conversion.IsThrow)
            return BuiltIn(CSharpConversionNames.Throw);
        if (conversion.IsStackAlloc)
            return BuiltIn(CSharpConversionNames.StackAlloc);
        if (conversion.IsInterpolatedStringHandler)
            return BuiltIn(CSharpConversionNames.InterpolatedStringHandler);
        if (conversion.IsInterpolatedString)
            return BuiltIn(CSharpConversionNames.InterpolatedString);
        if (conversion.IsAnonymousFunction)
            return BuiltIn(CSharpConversionNames.Lambda);
        if (conversion.IsMethodGroup)
            return BuiltIn(CSharpConversionNames.MethodGroup);
        if (conversion.IsDynamic)
            return BuiltIn(CSharpConversionNames.Dynamic, ConversionTraits.MayFail);
        if (source is null)
            return conversion.IsReference
                ? new(ConversionKind.ReferenceOrBoxing, CSharpConversionNames.Null)
                : conversion.IsNullLiteral || conversion.IsPointer ? BuiltIn(CSharpConversionNames.Null) : Unknown;
        if (conversion.IsInlineArray)
            return BuiltIn(CSharpConversionNames.InlineArray);
        if (conversion.IsSpan)
            return BuiltIn(CSharpConversionNames.Span);
        if (conversion.IsPointer)
            return BuiltIn(CSharpConversionNames.Pointer, CSharpConversionNames.NumericTraits(ShapeOf(source), ShapeOf(target)));
        if (conversion.IsBoxing)
            return new(ConversionKind.ReferenceOrBoxing, CSharpConversionNames.Boxing);
        if (conversion.IsUnboxing)
            return new(ConversionKind.ExplicitReference, CSharpConversionNames.Unboxing, ConversionTraits.MayFail);
        if (conversion.IsReference)
            return conversion.IsImplicit
                ? new(ConversionKind.ReferenceOrBoxing, CSharpConversionNames.Reference)
                : new(ConversionKind.ExplicitReference, CSharpConversionNames.ExplicitReference, ConversionTraits.MayFail);
        return Nullable(source, target, isUnwritten && conversion.IsImplicit, elementsReported);
    }

    private static Classification Unknown => BuiltIn(CSharpConversionNames.BuiltIn) with { IsKnown = false };

    private static Classification BuiltIn(string category, ConversionTraits traits = ConversionTraits.None) =>
        new(ConversionKind.BuiltIn, category, traits);

    private static Classification UserDefined(ITypeSymbol? source, ITypeSymbol target, IMethodSymbol? method) {
        var name = MethodName(method);
        if (UnderlyingOf(source) is null || UnderlyingOf(method?.Parameters[0].Type) is not null)
            return new(ConversionKind.Declared, CSharpConversionNames.UserDefined, Method: name);
        return UnderlyingOf(target) is not null
            ? new(ConversionKind.NullableLifted, CSharpConversionNames.NullableLifted, Inner: ConversionKind.Declared, Method: name)
            : new(ConversionKind.NullableUnwrap, CSharpConversionNames.NullableUnwrap, ConversionTraits.MayFail,
                ConversionKind.Declared, name);
    }

    private Classification Nullable(ITypeSymbol source, ITypeSymbol target, bool isImplicit, bool elementsReported) {
        var (from, to) = (UnderlyingOf(source), UnderlyingOf(target));
        if (from is null && to is null)
            return Value(source, target, isImplicit, elementsReported);
        if (SymbolEqualityComparer.Default.Equals(from ?? source, to ?? target))
            return from is null
                ? new(ConversionKind.NullableLift, CSharpConversionNames.NullableLift)
                : new(ConversionKind.NullableUnwrap, CSharpConversionNames.NullableUnwrap, ConversionTraits.MayFail, ConversionKind.Identity);
        var inner = Value(from ?? source, to ?? target, isImplicit, elementsReported);
        return to is null
            ? inner with {
                Kind = ConversionKind.NullableUnwrap, Inner = inner.Kind, Category = CSharpConversionNames.NullableUnwrap,
                Traits = inner.Traits | ConversionTraits.MayFail,
            }
            : inner with { Kind = ConversionKind.NullableLifted, Inner = inner.Kind, Category = CSharpConversionNames.NullableLifted };
    }

    private Classification Value(ITypeSymbol source, ITypeSymbol target, bool isImplicit, bool elementsReported) {
        if (source is INamedTypeSymbol { IsTupleType: true } fromTuple && target is INamedTypeSymbol { IsTupleType: true } toTuple)
            return BuiltIn(CSharpConversionNames.Tuple,
                elementsReported ? ConversionTraits.None : ElementTraits(fromTuple, toTuple));
        if (source.TypeKind is TypeKind.Enum || target.TypeKind is TypeKind.Enum)
            return new(ConversionKind.EnumNumeric, CSharpConversionNames.Enumeration,
                CSharpConversionNames.EnumTraits(ShapeOf(source), ShapeOf(target), isImplicit));
        if (ShapeOf(source) is not { } from || ShapeOf(target) is not { } to)
            return Unknown;
        var pairIsImplicit = compilation.ClassifyConversion(source, target).IsImplicit;
        var (category, traits) = CSharpConversionNames.Numeric(from, to, pairIsImplicit, isImplicit);
        if (from is PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt || to is PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt)
            return new(ConversionKind.NativeInteger, category, traits);
        // decimal's conversions are methods the compiler calls, though it classifies them as numeric.
        return from is PrimitiveShape.Decimal || to is PrimitiveShape.Decimal
            ? new(ConversionKind.Declared, category, traits,
                Method: pairIsImplicit ? "System.Decimal.op_Implicit" : "System.Decimal.op_Explicit")
            : new(ConversionKind.Numeric, category, traits);
    }

    private ConversionTraits ElementTraits(INamedTypeSymbol source, INamedTypeSymbol target) {
        var traits = ConversionTraits.None;
        foreach (var (from, to) in source.TupleElements.Zip(target.TupleElements)) {
            var conversion = compilation.ClassifyConversion(from.Type, to.Type);
            if (conversion is { Exists: true, IsIdentity: false })
                traits |= Classify(from.Type, to.Type, conversion, conversion.IsImplicit, elementsReported: false).Traits;
        }
        return traits;
    }

    public static ITypeSymbol? UnderlyingOf(ITypeSymbol? type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0] : null;

    private static string? MethodName(IMethodSymbol? method) =>
        method is null ? null : $"{method.ContainingType.ToDisplayString(CSharpSpelling.ClrType)}.{method.MetadataName}";

    /// <summary>The numeric shape of a type: an enum's is its underlying integer's, and a pointer is a native integer.</summary>
    private static PrimitiveShape? ShapeOf(ITypeSymbol type) => type switch {
        INamedTypeSymbol { EnumUnderlyingType: { } underlying } => ShapeOf(underlying),
        IPointerTypeSymbol or IFunctionPointerTypeSymbol => PrimitiveShape.NativeUInt,
        _ => type.SpecialType switch {
            SpecialType.System_Char => PrimitiveShape.Character,
            SpecialType.System_SByte => PrimitiveShape.SByte,
            SpecialType.System_Byte => PrimitiveShape.Byte,
            SpecialType.System_Int16 => PrimitiveShape.Int16,
            SpecialType.System_UInt16 => PrimitiveShape.UInt16,
            SpecialType.System_Int32 => PrimitiveShape.Int32,
            SpecialType.System_UInt32 => PrimitiveShape.UInt32,
            SpecialType.System_Int64 => PrimitiveShape.Int64,
            SpecialType.System_UInt64 => PrimitiveShape.UInt64,
            SpecialType.System_IntPtr => PrimitiveShape.NativeInt,
            SpecialType.System_UIntPtr => PrimitiveShape.NativeUInt,
            SpecialType.System_Single => PrimitiveShape.Float32,
            SpecialType.System_Double => PrimitiveShape.Float64,
            SpecialType.System_Decimal => PrimitiveShape.Decimal,
            _ => null,
        },
    };
}
