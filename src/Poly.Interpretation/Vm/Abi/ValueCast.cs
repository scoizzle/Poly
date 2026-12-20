using System.Linq.Expressions;
using System.Reflection;

using Poly.AbstractSyntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>The one cast conversion path for a <see cref="Value"/>: validity and kind
/// come from the front end's <see cref="ITypeSystem"/> and the two forms, and this
/// class emits the translation directly. A cast result is a typed nullable expression
/// when the target is nullable, otherwise the target frame word.</summary>
internal static class ValueCast {
    private static readonly MethodInfo CastAbiInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, Type, long>>)((h, r, t) => RingCodec.Cast(h, r, t)));
    private static readonly MethodInfo CastToNullableAbiInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, Type, object?>>)((h, r, t) => RingCodec.CastToNullable(h, r, t)));

    public static Expression Cast(
        Value source, LocalType target, bool @checked, AbiEmitter.Context ctx, Node? at) {
        var s = source.Form ?? throw Unsupported(source.ClrType.Name, target.Clr.Name, at);
        var sClr = s.Clr;
        var tClr = target.Clr;
        if (sClr == tClr)
            return source.ReadAs(tClr, ctx);
        if (IsAssignableWithoutConversion(ctx.Analysis?.TypeSystem, sClr, tClr)) {
            if (!s.IsNullable && target.IsNullable && sClr.IsValueType)
                return LiftNullable(source.ReadAs(sClr, ctx), tClr, Nullable.GetUnderlyingType(tClr)!);
            if (s.Kind == ValueRepresentationKind.StackScalar && target.Kind == ValueRepresentationKind.HeapRef)
                return EncodeTarget(Convert(source.ReadAs(sClr, ctx), typeof(object)), target, ctx);
            return source.ReadAs(typeof(long), ctx);
        }
        var su = Nullable.GetUnderlyingType(sClr);
        var tu = Nullable.GetUnderlyingType(tClr);
        if (su is not null && tu is not null)
            return ConvertNullable(source.ReadAs(sClr, ctx), sClr, target, @checked, ctx, at);
        if (su is not null) {
            var present = Property(source.ReadAs(sClr, ctx), "Value");
            var converted = ConvertClr(present, su, tClr, @checked, ctx, at);
            return EncodeTarget(converted, target, ctx);
        }
        if (tu is not null) {
            if (!sClr.IsValueType) {
                var handle = source.ReadAs(typeof(long), ctx);
                return Convert(
                    Call(null, CastToNullableAbiInfo, ctx.HeapLocal, handle, Constant(tClr, typeof(Type))),
                    tClr);
            }
            var converted = ConvertClr(source.ReadAs(sClr, ctx), sClr, tu, @checked, ctx, at);
            return LiftNullable(converted, tClr, tu);
        }
        if (s.Kind == ValueRepresentationKind.HeapRef) {
            if (target.Kind == ValueRepresentationKind.HeapRef && !sClr.IsValueType) {
                var handle = source.ReadAs(typeof(long), ctx);
                return Call(null, CastAbiInfo, ctx.HeapLocal, handle, Constant(tClr, typeof(Type)));
            }
            if (target.Kind == ValueRepresentationKind.StackScalar && !sClr.IsValueType) {
                var handle = source.ReadAs(typeof(long), ctx);
                var checkedHandle = Call(null, CastAbiInfo, ctx.HeapLocal, handle, Constant(tClr, typeof(Type)));
                var unboxed = Convert(RingCodec.DerefObject(ctx.HeapLocal, checkedHandle), tClr);
                return EncodeTarget(unboxed, target, ctx);
            }
        }
        var value = ConvertClr(source.ReadAs(sClr, ctx), sClr, tClr, @checked, ctx, at);
        return EncodeTarget(value, target, ctx);
    }

    private static Expression ConvertNullable(
        Expression sourceNullable, Type sourceClr, LocalType target, bool @checked,
        AbiEmitter.Context ctx, Node? at) {
        var su = Nullable.GetUnderlyingType(sourceClr)!;
        var tu = Nullable.GetUnderlyingType(target.Clr)!;
        if (!TryScalarConversion(su, tu, ctx.Analysis?.TypeSystem, out var method, out var numeric))
            throw Unsupported(su.Name, tu.Name, at);
        if (method is not null) {
            var local = Variable(sourceClr, "_lifted");
            var present = Property(local, "Value");
            var parameter = method.GetParameters()[0].ParameterType;
            Expression argument = present.Type == parameter ? present : Convert(present, parameter);
            return Block([local],
                Assign(local, sourceNullable),
                Condition(
                    Property(local, "HasValue"),
                    LiftNullable(Call(null, method, argument), target.Clr, tu),
                    Default(target.Clr)));
        }
        if (!numeric)
            throw Unsupported(su.Name, tu.Name, at);
        var sourceWord = LocalType.AsWordType(sourceNullable);
        var wordTarget = typeof(Nullable<>).MakeGenericType(LocalType.WordTypeOf(tu));
        Expression lifted = @checked
            ? ConvertChecked(sourceWord, wordTarget)
            : Convert(sourceWord, wordTarget);
        return wordTarget == target.Clr ? lifted : Convert(lifted, target.Clr);
    }

    private static Expression ConvertClr(
        Expression sourceClr, Type sourceType, Type targetType, bool @checked,
        AbiEmitter.Context ctx, Node? at) {
        if (sourceType == targetType)
            return sourceClr;
        if (IsAssignableWithoutConversion(ctx.Analysis?.TypeSystem, sourceType, targetType))
            return Convert(sourceClr, targetType);
        if (!TryScalarConversion(sourceType, targetType, ctx.Analysis?.TypeSystem, out var method, out var numeric))
            throw Unsupported(sourceType.Name, targetType.Name, at);
        if (method is not null) {
            var parameter = method.GetParameters()[0].ParameterType;
            var argument = sourceClr.Type == parameter ? sourceClr : Convert(sourceClr, parameter);
            return Call(null, method, argument);
        }
        if (!numeric)
            throw Unsupported(sourceType.Name, targetType.Name, at);
        var sourceWord = LocalType.WordTypeOf(sourceType);
        var targetWord = LocalType.WordTypeOf(targetType);
        var from = sourceClr.Type == sourceWord ? sourceClr : LocalType.AsWordType(sourceClr);
        Expression converted = @checked ? ConvertChecked(from, targetWord) : Convert(from, targetWord);
        return targetWord == targetType ? converted : Convert(converted, targetType);
    }

    private static bool TryScalarConversion(
        Type source, Type target, ITypeSystem? typeSystem, out MethodInfo? method, out bool numeric) {
        method = null;
        numeric = false;
        var sourceDef = typeSystem?.ClrDefinitionOf(source);
        var targetDef = typeSystem?.ClrDefinitionOf(target);
        var declared = sourceDef is not null && targetDef is not null
            ? typeSystem!.Conversion(sourceDef, targetDef)
            : null;
        if (declared is not null) {
            var nativePair = LocalType.WordTypeOf(source) != source || LocalType.WordTypeOf(target) != target;
            if (nativePair && IsNumericDefinition(typeSystem, sourceDef, source)
                && IsNumericDefinition(typeSystem, targetDef, target)) {
                numeric = true;
                return true;
            }
            if (declared.Method is ClrMethod { MethodInfo: { } info }
                && info.IsStatic && info.GetParameters().Length == 1) {
                method = info;
                return true;
            }
            if (declared.Method is not null
                || !IsNumericDefinition(typeSystem, sourceDef, source)
                || !IsNumericDefinition(typeSystem, targetDef, target))
                return false;
            numeric = true;
            return true;
        }
        if (!IsNumericDefinition(typeSystem, sourceDef, source)
            || !IsNumericDefinition(typeSystem, targetDef, target))
            return false;
        numeric = true;
        return true;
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

    private static Expression EncodeTarget(Expression clrValue, LocalType target, AbiEmitter.Context ctx) =>
        LocalType.Encode(clrValue, target.Clr, ctx.HeapLocal);

    private static Expression LiftNullable(Expression value, Type nullableType, Type underlyingType) {
        if (LocalType.WordTypeOf(underlyingType) == underlyingType)
            return Convert(value, nullableType);
        var ctor = nullableType.GetConstructor([underlyingType])
            ?? throw new InvalidOperationException($"'{nullableType}' has no (T) constructor.");
        return New(ctor, value);
    }

    private static VmCompileRejectedException Unsupported(string source, string target, Node? at) =>
        new($"cannot convert '{source}' to '{target}'.", at: at);
}
