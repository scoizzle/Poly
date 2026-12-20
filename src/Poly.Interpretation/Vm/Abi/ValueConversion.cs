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
    Lifted,
    Lift,
    Unwrap,
    Boxing,
    CastToNullable,
    RuntimeCast,
    Unsupported,
}

/// <summary>A resolved conversion between two static value forms. Validity and kind are
/// decided once from the front end's <see cref="ITypeSystem"/> and the forms; the
/// executor only spells the expression tree. A <see cref="ValueConversionKind.Numeric"/>
/// with a <see cref="Method"/> is a declared conversion method.</summary>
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
            if (su is null && tu is not null && s.IsValueType) {
                return new(ValueConversionKind.Lift, source, target, request,
                    Inner: new(ValueConversionKind.Identity, source, LocalType.Of(tu), request));
            }
            return source.Kind == ValueRepresentationKind.StackScalar
                && target.Kind == ValueRepresentationKind.HeapRef
                ? new(ValueConversionKind.Boxing, source, target, request)
                : new(ValueConversionKind.Identity, source, target, request);
        }
        if (su is not null && tu is not null) {
            var inner = Resolve(LocalType.Of(su), LocalType.Of(tu), request, typeSystem);
            return inner.Kind is ValueConversionKind.Identity or ValueConversionKind.Numeric
                ? new(ValueConversionKind.Lifted, source, target, request, Inner: inner)
                : Unsupported(source, target, request);
        }
        if (su is not null) {
            if (!request.Explicit)
                return Unsupported(source, target, request);
            var inner = Resolve(LocalType.Of(su), target, request, typeSystem);
            return inner.Kind == ValueConversionKind.Unsupported
                ? Unsupported(source, target, request)
                : new(ValueConversionKind.Unwrap, source, target, request, Inner: inner);
        }
        if (tu is not null) {
            if (!s.IsValueType)
                return request.Explicit
                    ? new(ValueConversionKind.CastToNullable, source, target, request)
                    : Unsupported(source, target, request);
            var inner = Resolve(source, LocalType.Of(tu), request, typeSystem);
            return inner.Kind == ValueConversionKind.Unsupported
                ? Unsupported(source, target, request)
                : new(ValueConversionKind.Lift, source, target, request, Inner: inner);
        }
        if (TryScalar(s, t, source, target, request, typeSystem, out var scalar))
            return scalar;
        if (!request.Explicit)
            return Unsupported(source, target, request);
        if (!s.IsValueType && source.Kind == ValueRepresentationKind.HeapRef
            && target.Kind is ValueRepresentationKind.HeapRef or ValueRepresentationKind.StackScalar)
            return new(ValueConversionKind.RuntimeCast, source, target, request);
        return Unsupported(source, target, request);
    }

    private static bool TryScalar(
        Type s, Type t, LocalType source, LocalType target,
        ValueConversionRequest request, ITypeSystem? typeSystem, out ValueConversion conversion) {
        conversion = Unsupported(source, target, request);
        var sourceDef = typeSystem?.ClrDefinitionOf(s);
        var targetDef = typeSystem?.ClrDefinitionOf(t);
        var declared = sourceDef is not null && targetDef is not null
            ? typeSystem!.Conversion(sourceDef, targetDef)
            : null;
        if (declared is not null) {
            if (!request.Explicit && declared.Kind is not ConversionOperatorKind.Implicit)
                return false;
            var nativePair = LocalType.WordTypeOf(s) != s || LocalType.WordTypeOf(t) != t;
            if (nativePair && IsNumericDefinition(typeSystem, sourceDef, s)
                && IsNumericDefinition(typeSystem, targetDef, t)) {
                conversion = new(ValueConversionKind.Numeric, source, target, request);
                return true;
            }
            if (declared.Method is ClrMethod { MethodInfo: { } method }
                && method.IsStatic && method.GetParameters().Length == 1) {
                conversion = new(ValueConversionKind.Numeric, source, target, request, Method: method);
                return true;
            }
            if (declared.Method is not null
                || !IsNumericDefinition(typeSystem, sourceDef, s)
                || !IsNumericDefinition(typeSystem, targetDef, t))
                return false;
            conversion = new(ValueConversionKind.Numeric, source, target, request);
            return true;
        }
        if (request.Explicit
            && IsNumericDefinition(typeSystem, sourceDef, s)
            && IsNumericDefinition(typeSystem, targetDef, t)) {
            conversion = new(ValueConversionKind.Numeric, source, target, request);
            return true;
        }
        return false;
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

    private static ValueConversion Unsupported(
        LocalType source, LocalType target, ValueConversionRequest request) =>
        new(ValueConversionKind.Unsupported, source, target, request);
}

/// <summary>The one emit-time executor for resolved conversions. Raw word/typed-slot
/// bridges live here and in the value handle; emitter arms call the handle.</summary>
internal static class ValueConversionEmitter {
    private static readonly MethodInfo CastAbiInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, Type, long>>)((h, r, t) => RingCodec.Cast(h, r, t)));
    private static readonly MethodInfo CastToNullableAbiInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, Type, object?>>)((h, r, t) => RingCodec.CastToNullable(h, r, t)));

    /// <summary>Emit the cast result for <paramref name="conversion"/>: a typed nullable
    /// expression when the target is nullable, otherwise the target's frame word.</summary>
    public static Expression ApplyCast(
        Value source, ValueConversion conversion, AbiEmitter.Context ctx) {
        var target = conversion.Target;
        switch (conversion.Kind) {
            case ValueConversionKind.Identity:
                return source.ReadAs(target.Clr, ctx);
            case ValueConversionKind.Numeric: {
                var raw = source.ReadAs(
                    conversion.Method is null ? LocalType.WordTypeOf(conversion.Source.Clr) : conversion.Source.Clr,
                    ctx);
                var value = ConvertScalar(raw, conversion);
                return EncodeTarget(value, target, ctx);
            }
            case ValueConversionKind.Lifted: {
                var sourceNullable = source.ReadAs(conversion.Source.Clr, ctx);
                var inner = conversion.Inner!;
                var targetUnderlying = Nullable.GetUnderlyingType(target.Clr)!;
                if (inner.Method is not null) {
                    // A lifted declared conversion: null stays absent, a present value
                    // calls the declared method and lifts its result.
                    var sourceLocal = Variable(conversion.Source.Clr, "_lifted");
                    var converted = ConvertInner(Property(sourceLocal, "Value"), inner);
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
                var value = ConvertInner(source.ReadAs(conversion.Source.Clr, ctx), conversion.Inner!);
                return LiftNullable(value, target.Clr, Nullable.GetUnderlyingType(target.Clr)!);
            }
            case ValueConversionKind.Unwrap: {
                var present = Property(source.ReadAs(conversion.Source.Clr, ctx), "Value");
                return EncodeTarget(ConvertInner(present, conversion.Inner!), target, ctx);
            }
            case ValueConversionKind.Boxing: {
                var sourceClr = source.ReadAs(conversion.Source.Clr, ctx);
                return EncodeTarget(Convert(sourceClr, typeof(object)), target, ctx);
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

    private static Expression ConvertInner(Expression sourceClr, ValueConversion inner) =>
        inner.Kind switch {
            ValueConversionKind.Identity => sourceClr,
            ValueConversionKind.Numeric => ConvertScalar(LocalType.AsWordType(sourceClr), inner),
            _ => throw Unsupported(inner),
        };

    private static Expression ConvertScalar(Expression value, ValueConversion conversion) {
        if (conversion.Method is { } method) {
            var parameter = method.GetParameters()[0].ParameterType;
            var argument = value.Type == parameter ? value : Convert(value, parameter);
            return Call(null, method, argument);
        }
        var sourceWord = LocalType.WordTypeOf(conversion.Source.Clr);
        var targetWord = LocalType.WordTypeOf(conversion.Target.Clr);
        var from = value.Type == sourceWord ? value : LocalType.AsWordType(value);
        Expression converted = conversion.Request.Checked
            ? ConvertChecked(from, targetWord)
            : Convert(from, targetWord);
        return targetWord == conversion.Target.Clr ? converted : Convert(converted, conversion.Target.Clr);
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
