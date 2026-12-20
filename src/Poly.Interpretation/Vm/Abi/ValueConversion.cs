using System.Linq.Expressions;
using System.Reflection;

using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>A conversion request: implicit or explicit, and whether an explicit numeric
/// conversion checks overflow.</summary>
internal readonly record struct ValueConversionRequest(bool Explicit, bool Checked) {
    public static ValueConversionRequest Implicit => new(Explicit: false, Checked: false);
    public static ValueConversionRequest Cast(bool @checked) => new(Explicit: true, Checked: @checked);
}

internal enum ValueConversionKind {
    Identity,
    Numeric,
    Method,
    LiftedNumeric,
    Lift,
    Unwrap,
    Boxing,
    CastToNullable,
    RuntimeCast,
    Unsupported,
}

/// <summary>A resolved conversion between two static value forms. Validity and kind are
/// decided once from the front end's <see cref="ITypeSystem"/> and the forms; the
/// executor only spells the expression tree.</summary>
internal sealed record ValueConversion(
    ValueConversionKind Kind, LocalType Source, LocalType Target,
    ValueConversionRequest Request, ValueConversion? Inner = null, MethodInfo? Method = null) {

    public static ValueConversion Resolve(
        LocalType source, LocalType target, ValueConversionRequest request, ITypeSystem? typeSystem) {
        var s = source.Clr;
        var t = target.Clr;
        if (s == t)
            return new(ValueConversionKind.Identity, source, target, request);
        var su = Nullable.GetUnderlyingType(s);
        var tu = Nullable.GetUnderlyingType(t);
        if (IsAssignableWithoutConversion(typeSystem, s, t)) {
            if (su is null && tu is not null && s.IsValueType)
                return new(ValueConversionKind.Lift, source, target, request,
                    Inner: Identity(source, LocalType.Of(tu)));
            if (source.Kind == ValueRepresentationKind.StackScalar && target.Kind == ValueRepresentationKind.HeapRef)
                return new(ValueConversionKind.Boxing, source, target, request);
            return new(ValueConversionKind.Identity, source, target, request);
        }
        if (su is not null && tu is not null) {
            var inner = ResolveScalar(su, tu, request, typeSystem);
            if (inner is not { Kind: ValueConversionKind.Identity or ValueConversionKind.Numeric or ValueConversionKind.Method })
                return Unsupported(source, target, request);
            return new(ValueConversionKind.LiftedNumeric, source, target, request, Inner: inner);
        }
        if (su is not null) {
            if (!request.Explicit)
                return Unsupported(source, target, request);
            var inner = ResolveScalar(su, t, request, typeSystem);
            if (inner.Kind == ValueConversionKind.Unsupported)
                return Unsupported(source, target, request);
            return new(ValueConversionKind.Unwrap, source, target, request, Inner: inner);
        }
        if (tu is not null) {
            if (!s.IsValueType) {
                if (!request.Explicit)
                    return Unsupported(source, target, request);
                return new(ValueConversionKind.CastToNullable, source, target, request);
            }
            var inner = ResolveScalar(s, tu, request, typeSystem);
            if (inner.Kind == ValueConversionKind.Unsupported)
                return Unsupported(source, target, request);
            return new(ValueConversionKind.Lift, source, target, request, Inner: inner);
        }
        var scalar = ResolveScalar(s, t, request, typeSystem);
        if (scalar.Kind != ValueConversionKind.Unsupported)
            return scalar with { Source = source, Target = target };
        if (!request.Explicit)
            return Unsupported(source, target, request);
        if (!s.IsValueType && source.Kind == ValueRepresentationKind.HeapRef
            && target.Kind == ValueRepresentationKind.HeapRef)
            return new(ValueConversionKind.RuntimeCast, source, target, request);
        if (!s.IsValueType && source.Kind == ValueRepresentationKind.HeapRef
            && target.Kind == ValueRepresentationKind.StackScalar)
            return new(ValueConversionKind.RuntimeCast, source, target, request);
        return Unsupported(source, target, request);
    }

    private static ValueConversion ResolveScalar(
        Type source, Type target, ValueConversionRequest request, ITypeSystem? typeSystem) {
        if (source == target)
            return new(ValueConversionKind.Identity, LocalType.Of(source), LocalType.Of(target), request);
        if (IsAssignableWithoutConversion(typeSystem, source, target)) {
            return LocalType.Of(source).Kind == ValueRepresentationKind.StackScalar
                && LocalType.Of(target).Kind == ValueRepresentationKind.HeapRef
                ? new(ValueConversionKind.Boxing, LocalType.Of(source), LocalType.Of(target), request)
                : new(ValueConversionKind.Identity, LocalType.Of(source), LocalType.Of(target), request);
        }
        var sourceDef = typeSystem?.ClrDefinitionOf(source);
        var targetDef = typeSystem?.ClrDefinitionOf(target);
        ITypeConversion? declared = sourceDef is not null && targetDef is not null
            ? typeSystem!.Conversion(sourceDef, targetDef)
            : null;
        if (declared is not null) {
            if (!request.Explicit && declared.Kind is not ConversionOperatorKind.Implicit)
                return Unsupported(LocalType.Of(source), LocalType.Of(target), request);
            var nativePair = LocalType.WordTypeOf(source) != source
                || LocalType.WordTypeOf(target) != target;
            if (nativePair && IsNumericDefinition(typeSystem, sourceDef, source)
                && IsNumericDefinition(typeSystem, targetDef, target))
                return new(ValueConversionKind.Numeric, LocalType.Of(source), LocalType.Of(target), request);
            if (declared.Method is ClrMethod { MethodInfo: { } method }
                && method.IsStatic && method.GetParameters().Length == 1) {
                return new(ValueConversionKind.Method, LocalType.Of(source), LocalType.Of(target), request,
                    Method: method);
            }
            if (declared.Method is not null)
                return Unsupported(LocalType.Of(source), LocalType.Of(target), request);
            if (!IsNumericDefinition(typeSystem, sourceDef, source)
                || !IsNumericDefinition(typeSystem, targetDef, target))
                return Unsupported(LocalType.Of(source), LocalType.Of(target), request);
            return new(ValueConversionKind.Numeric, LocalType.Of(source), LocalType.Of(target), request);
        }
        if (IsNumericDefinition(typeSystem, sourceDef, source)
            && IsNumericDefinition(typeSystem, targetDef, target)
            && request.Explicit) {
            return new(ValueConversionKind.Numeric, LocalType.Of(source), LocalType.Of(target), request);
        }
        return Unsupported(LocalType.Of(source), LocalType.Of(target), request);
    }

    private static bool IsNumericDefinition(ITypeSystem? typeSystem, ITypeDefinition? definition, Type clr) {
        var shapes = typeSystem?.Rule<ITypeShapeRules>();
        if (shapes is not null && definition is not null) {
            if (shapes.IsEnumType(definition))
                return true;
            var shape = shapes.ShapeOf(definition);
            return shape is not null and not PrimitiveShape.Boolean;
        }
        return clr != typeof(bool) && (clr.IsPrimitive || clr.IsEnum
            || clr == typeof(decimal) || clr == typeof(nint) || clr == typeof(nuint));
    }

    private static bool IsAssignableWithoutConversion(ITypeSystem? typeSystem, Type source, Type target) {
        if (typeSystem is not null) {
            var sourceDef = typeSystem.ClrDefinitionOf(source);
            var targetDef = typeSystem.ClrDefinitionOf(target);
            if (sourceDef is not null && targetDef is not null)
                return typeSystem.IsAssignableWithoutConversion(targetDef, sourceDef);
        }
        return target.IsAssignableFrom(source)
            || Nullable.GetUnderlyingType(target) == source;
    }

    private static ValueConversion Identity(LocalType source, LocalType target) =>
        new(ValueConversionKind.Identity, source, target, ValueConversionRequest.Cast(false));

    private static ValueConversion Unsupported(
        LocalType source, LocalType target, ValueConversionRequest request) =>
        new(ValueConversionKind.Unsupported, source, target, request);
}

/// <summary>The one emit-time executor for resolved conversions. All raw word/typed-slot
/// bridges live here and in the value handle; emitter arms call the handle.</summary>
internal static class ValueConversionEmitter {
    private static readonly MethodInfo CastAbiInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, Type, long>>)((h, r, t) => RingCodec.Cast(h, r, t)));
    private static readonly MethodInfo CastToNullableAbiInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, Type, object?>>)((h, r, t) => RingCodec.CastToNullable(h, r, t)));

    /// <summary>Emit the cast result for <paramref name="conversion"/>: a typed nullable
    /// expression when the target is nullable, otherwise the target's frame word.</summary>
    public static Expression ApplyCast(
        EmitterValue source, ValueConversion conversion, AbiEmitter.Context ctx) {
        var target = conversion.Target;
        switch (conversion.Kind) {
            case ValueConversionKind.Identity:
                return source.ReadAs(target.Clr, ctx);
            case ValueConversionKind.Numeric: {
                var value = ConvertScalarClr(
                    source.ReadAs(LocalType.WordTypeOf(conversion.Source.Clr), ctx),
                    conversion.Source.Clr, target.Clr, conversion.Request.Checked);
                return EncodeTarget(value, target, ctx);
            }
            case ValueConversionKind.Method: {
                var value = ApplyMethod(source, conversion, ctx);
                return EncodeTarget(value, target, ctx);
            }
            case ValueConversionKind.LiftedNumeric: {
                var sourceNullable = source.ReadAs(conversion.Source.Clr, ctx);
                var targetUnderlying = Nullable.GetUnderlyingType(target.Clr)!;
                var inner = conversion.Inner!;
                if (inner.Kind == ValueConversionKind.Method) {
                    // A lifted declared conversion: null stays absent, a present value calls
                    // the declared method and lifts its result.
                    var sourceLocal = Variable(conversion.Source.Clr, "_lifted");
                    var present = Property(sourceLocal, "Value");
                    var converted = ApplyMethodToClr(present, inner, ctx);
                    return Block([sourceLocal],
                        Assign(sourceLocal, sourceNullable),
                        Condition(
                            Property(sourceLocal, "HasValue"),
                            LiftNullable(converted, target.Clr, targetUnderlying),
                            Default(target.Clr)));
                }
                var sourceWord = LocalType.AsWordType(sourceNullable);
                var wordTarget = typeof(Nullable<>).MakeGenericType(LocalType.WordTypeOf(targetUnderlying));
                Expression lifted = conversion.Request.Checked
                    ? ConvertChecked(sourceWord, wordTarget)
                    : Convert(sourceWord, wordTarget);
                return wordTarget == target.Clr ? lifted : Convert(lifted, target.Clr);
            }
            case ValueConversionKind.Lift: {
                var inner = conversion.Inner!;
                var underlyingType = Nullable.GetUnderlyingType(target.Clr)!;
                var sourceClr = source.ReadAs(conversion.Source.Clr, ctx);
                var value = inner.Kind switch {
                    ValueConversionKind.Identity => sourceClr,
                    ValueConversionKind.Numeric => ConvertScalarClr(
                        LocalType.AsWordType(sourceClr),
                        inner.Source.Clr, inner.Target.Clr, inner.Request.Checked),
                    ValueConversionKind.Method => ApplyMethodToClr(sourceClr, inner, ctx),
                    _ => throw Unsupported(conversion),
                };
                return LiftNullable(value, target.Clr, underlyingType);
            }
            case ValueConversionKind.Unwrap: {
                var sourceNullable = source.ReadAs(conversion.Source.Clr, ctx);
                var present = Property(sourceNullable, "Value");
                var inner = conversion.Inner!;
                var value = inner.Kind switch {
                    ValueConversionKind.Identity => present,
                    ValueConversionKind.Numeric => ConvertScalarClr(
                        LocalType.AsWordType(present),
                        inner.Source.Clr, inner.Target.Clr, inner.Request.Checked),
                    ValueConversionKind.Method => ApplyMethodToClr(present, inner, ctx),
                    _ => throw Unsupported(conversion),
                };
                return EncodeTarget(value, target, ctx);
            }
            case ValueConversionKind.Boxing: {
                var sourceClr = source.ReadAs(conversion.Source.Clr, ctx);
                return LocalType.Encode(Convert(sourceClr, typeof(object)), target.Clr, ctx.HeapLocal);
            }
            case ValueConversionKind.CastToNullable: {
                var handle = source.ReadAs(typeof(long), ctx);
                return Convert(
                    Call(null, CastToNullableAbiInfo, ctx.HeapLocal, handle, Constant(target.Clr, typeof(Type))),
                    target.Clr);
            }
            case ValueConversionKind.RuntimeCast: {
                var handle = source.ReadAs(typeof(long), ctx);
                var checkedHandle = Call(null, CastAbiInfo, ctx.HeapLocal, handle, Constant(target.Clr, typeof(Type)));
                if (target.Kind == ValueRepresentationKind.HeapRef)
                    return checkedHandle;
                var unboxed = Convert(RingCodec.DerefObject(ctx.HeapLocal, checkedHandle), target.Clr);
                return EncodeTarget(unboxed, target, ctx);
            }
            case ValueConversionKind.Unsupported:
                throw Unsupported(conversion);
            default:
                throw new InvalidOperationException($"unsupported conversion kind '{conversion.Kind}'.");
        }
    }

    /// <summary>Convert <paramref name="source"/> and store it in <paramref name="destination"/>.
    /// The source's producing code runs once before the read and store.</summary>
    public static Expression Write(
        EmitterValue source, LocalType destinationForm, SlotLocation destination, AbiEmitter.Context ctx) {
        var shaped = ShapeConvert(source, destinationForm, ctx);
        var store = destination.WriteValue(ctx, destinationForm, shaped);
        return source.HasCode ? Block(source.Code, store) : store;
    }

    private static Expression ShapeConvert(
        EmitterValue source, LocalType target, AbiEmitter.Context ctx) {
        var conversion = ValueConversion.Resolve(
            source.Form, target, ValueConversionRequest.Implicit, ctx.Analysis?.TypeSystem);
        if (conversion.Kind == ValueConversionKind.Unsupported)
            throw new VmCompileRejectedException(
                $"cannot convert '{source.Clr.Name}' to '{target.Clr.Name}'.");
        if (conversion.Kind == ValueConversionKind.Identity) {
            var shape = target.IsNullable ? target.Clr : target.SlotType;
            return source.ReadAs(shape, ctx);
        }
        var cast = ApplyCast(source, conversion, ctx);
        if (target.IsNullable || target.SlotType == typeof(long))
            return cast;
        // Cast results are words; a typed storage slot wants its shaped value.
        return LocalType.ReadStorageAs(cast, typeof(long), target.SlotType, ctx.HeapLocal);
    }

    private static Expression ConvertScalarClr(
        Expression value, Type sourceClr, Type targetClr, bool @checked) {
        var sourceWord = LocalType.WordTypeOf(sourceClr);
        var targetWord = LocalType.WordTypeOf(targetClr);
        var from = value.Type == sourceWord ? value : LocalType.AsWordType(value);
        Expression converted = @checked ? ConvertChecked(from, targetWord) : Convert(from, targetWord);
        return targetWord == targetClr ? converted : Convert(converted, targetClr);
    }

    private static Expression ApplyMethod(
        EmitterValue source, ValueConversion conversion, AbiEmitter.Context ctx) {
        var sourceClr = source.ReadAs(conversion.Source.Clr, ctx);
        return ApplyMethodToClr(sourceClr, conversion, ctx);
    }

    private static Expression ApplyMethodToClr(
        Expression sourceClr, ValueConversion conversion, AbiEmitter.Context ctx) {
        var method = conversion.Method ?? throw Unsupported(conversion);
        var parameter = method.GetParameters()[0].ParameterType;
        var argument = sourceClr.Type == parameter ? sourceClr : Convert(sourceClr, parameter);
        return Call(null, method, argument);
    }

    private static Expression EncodeTarget(Expression clrValue, LocalType target, AbiEmitter.Context ctx) =>
        LocalType.Encode(clrValue, target.Clr, ctx.HeapLocal);

    private static Expression LiftNullable(Expression value, Type nullableType, Type underlyingType) {
        if (LocalType.WordTypeOf(underlyingType) == underlyingType)
            return Convert(value, nullableType);
        var ctor = nullableType.GetConstructor([underlyingType])
            ?? throw new InvalidOperationException($"'{nullableType}' has no (T) constructor.");
        return New(ctor, value);
    }

    private static VmCompileRejectedException Unsupported(ValueConversion conversion) =>
        new($"no conversion from '{conversion.Source.Clr.Name}' to '{conversion.Target.Clr.Name}'.");
}
