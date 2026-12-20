using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;

using Poly.AbstractSyntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>The one cast conversion path for a <see cref="Value"/>: the conversion rule table
/// (<see cref="ConversionRules"/>) decides validity and kind from the front end's
/// <see cref="ITypeSystem"/> and the two forms, and this class emits the translation directly. A cast result is a
/// typed nullable expression when the target is nullable, otherwise the target frame word.</summary>
internal static class ValueCast {
    private static readonly MethodInfo CastAbiInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, Type, long>>)((h, r, t) => RingCodec.Cast(h, r, t)));
    private static readonly MethodInfo CastToNullableAbiInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, Type, object?>>)((h, r, t) => RingCodec.CastToNullable(h, r, t)));

    public static Expression Cast(
        Value source, LocalType target, bool @checked, AbiEmitter.Context ctx, Node? at,
        bool explicitAllowed = true) {
        var s = source.Form ?? throw Unsupported(source.ClrType.Name, target.Clr.Name, at);
        var sClr = s.Clr;
        var tClr = target.Clr;
        var system = ctx.Analysis?.TypeSystem
            ?? throw new VmCompileRejectedException("cannot convert without an analysis type system.", at: at);
        var sourceDef = system.ClrDefinitionOf(sClr)
            ?? throw Unsupported(sClr.Name, tClr.Name, at);
        var targetDef = system.ClrDefinitionOf(tClr)
            ?? throw Unsupported(sClr.Name, tClr.Name, at);
        var classification = ConversionRules.Classify(system, sourceDef, targetDef, explicitAllowed);
        switch (classification.Kind) {
            case ConversionKind.Identity:
                return source.ReadAs(tClr, ctx);
            case ConversionKind.NullableLift:
                return LiftNullable(source.ReadAs(sClr, ctx), tClr, Nullable.GetUnderlyingType(tClr)!);
            case ConversionKind.ReferenceOrBoxing:
                if (s.Kind == ValueRepresentationKind.StackScalar && target.Kind == ValueRepresentationKind.HeapRef)
                    return EncodeTarget(Convert(source.ReadAs(sClr, ctx), typeof(object)), target, ctx);
                return source.ReadAs(typeof(long), ctx);
            case ConversionKind.ExplicitReference:
                return CastReference(source, target, ctx);
            case ConversionKind.NullableUnwrap: {
                var present = Property(source.ReadAs(sClr, ctx), "Value");
                var converted = ConvertScalar(
                    present, Nullable.GetUnderlyingType(sClr)!, tClr,
                    classification.Inner, classification.Method, @checked, ctx, at);
                return EncodeTarget(converted, target, ctx);
            }
            case ConversionKind.NullableLifted:
                return CastNullableLifted(source, s, target, classification, @checked, ctx, at);
            case ConversionKind.Numeric:
            case ConversionKind.NativeInteger:
            case ConversionKind.EnumNumeric: {
                var value = ConvertScalar(
                    source.ReadAs(sClr, ctx), sClr, tClr,
                    classification.Kind, classification.Method, @checked, ctx, at);
                return EncodeTarget(value, target, ctx);
            }
            case ConversionKind.Declared: {
                var value = ConvertScalar(
                    source.ReadAs(sClr, ctx), sClr, tClr,
                    classification.Kind, classification.Method, @checked, ctx, at);
                return target.IsNullable
                    ? value.Type == tClr ? value : Convert(value, tClr)
                    : EncodeTarget(value, target, ctx);
            }
            case ConversionKind.None:
                throw Unsupported(sClr.Name, tClr.Name, at);
        }
        throw new UnreachableException($"unhandled conversion kind '{classification.Kind}'.");
    }

    /// <summary>Whether the conversion rule table accepts <paramref name="source"/> to <paramref name="target"/>.</summary>
    internal static bool CanConvert(
        Value source, LocalType target, bool explicitAllowed, AbiEmitter.Context ctx) {
        if (source.Form is not { } s || target.Clr == typeof(void)
            || ctx.Analysis?.TypeSystem is not { } system)
            return false;
        var sourceDef = system.ClrDefinitionOf(s.Clr);
        var targetDef = system.ClrDefinitionOf(target.Clr);
        return sourceDef is not null && targetDef is not null
            && ConversionRules.Classify(system, sourceDef, targetDef, explicitAllowed).Exists;
    }

    /// <summary>Cast <paramref name="source"/> and return the target's frame word (a nullable target is
    /// boxed to its handle word, a scalar target is encoded by its local type).</summary>
    internal static Expression CastToFrame(
        Value source, LocalType target, bool @checked, AbiEmitter.Context ctx, Node? at,
        bool explicitAllowed = true) {
        var result = Cast(source, target, @checked, ctx, at, explicitAllowed);
        return result.Type == typeof(long) ? result : EncodeTarget(result, target, ctx);
    }

    /// <summary>Cast <paramref name="source"/> and return a CLR value of <paramref name="targetClr"/>.</summary>
    internal static Expression CastToClr(
        Value source, Type targetClr, bool @checked, AbiEmitter.Context ctx, Node? at,
        bool explicitAllowed = true) {
        var target = LocalType.Of(targetClr);
        var result = Cast(source, target, @checked, ctx, at, explicitAllowed);
        if (result.Type == targetClr)
            return result;
        if (result.Type == typeof(long))
            return LocalType.ReadStorageAs(result, typeof(long), targetClr, ctx.HeapLocal);
        return Convert(result, targetClr);
    }

    private static Expression CastReference(Value source, LocalType target, AbiEmitter.Context ctx) {
        var tClr = target.Clr;
        var handle = source.ReadAs(typeof(long), ctx);
        if (target.IsNullable)
            return Convert(Call(null, CastToNullableAbiInfo, ctx.HeapLocal, handle, Constant(tClr, typeof(Type))), tClr);
        if (target.Kind == ValueRepresentationKind.HeapRef)
            return Call(null, CastAbiInfo, ctx.HeapLocal, handle, Constant(tClr, typeof(Type)));
        var checkedHandle = Call(null, CastAbiInfo, ctx.HeapLocal, handle, Constant(tClr, typeof(Type)));
        var unboxed = Convert(RingCodec.DerefObject(ctx.HeapLocal, checkedHandle), tClr);
        return EncodeTarget(unboxed, target, ctx);
    }

    private static Expression CastNullableLifted(
        Value source, LocalType s, LocalType target, ConversionClassification classification,
        bool @checked, AbiEmitter.Context ctx, Node? at) {
        var sClr = s.Clr;
        var tClr = target.Clr;
        var su = Nullable.GetUnderlyingType(sClr);
        var tu = Nullable.GetUnderlyingType(tClr)!;
        if (su is null) {
            var converted = ConvertScalar(
                source.ReadAs(sClr, ctx), sClr, tu,
                classification.Inner, classification.Method, @checked, ctx, at);
            return LiftNullable(converted, tClr, tu);
        }
        var sourceNullable = source.ReadAs(sClr, ctx);
        if (classification.Inner is ConversionKind.Declared && classification.Method is ClrMethod { MethodInfo: { } info }
            && info.IsStatic && info.GetParameters().Length == 1) {
            var local = Variable(sClr, "_lifted");
            var present = Property(local, "Value");
            var parameter = info.GetParameters()[0].ParameterType;
            Expression argument = present.Type == parameter ? present : Convert(present, parameter);
            return Block([local],
                Assign(local, sourceNullable),
                Condition(
                    Property(local, "HasValue"),
                    LiftNullable(Call(null, info, argument), tClr, tu),
                    Default(tClr)));
        }
        if (classification.Inner is ConversionKind.EnumNumeric) {
            var sourceNumeric = su.IsEnum ? Enum.GetUnderlyingType(su) : su;
            var targetNumeric = tu.IsEnum ? Enum.GetUnderlyingType(tu) : tu;
            Expression sourceValue = su.IsEnum
                ? Convert(sourceNullable, typeof(Nullable<>).MakeGenericType(sourceNumeric))
                : sourceNullable;
            var numericTarget = typeof(Nullable<>).MakeGenericType(LocalType.WordTypeOf(targetNumeric));
            Expression lifted = @checked
                ? ConvertChecked(sourceValue, numericTarget)
                : Convert(sourceValue, numericTarget);
            if (tu.IsEnum)
                lifted = Convert(lifted, typeof(Nullable<>).MakeGenericType(tu));
            return lifted.Type == tClr ? lifted : Convert(lifted, tClr);
        }
        if (classification.Inner is ConversionKind.Numeric or ConversionKind.NativeInteger) {
            var sourceWord = LocalType.AsWordType(sourceNullable);
            var wordTarget = typeof(Nullable<>).MakeGenericType(LocalType.WordTypeOf(tu));
            Expression lifted = @checked ? ConvertChecked(sourceWord, wordTarget) : Convert(sourceWord, wordTarget);
            return wordTarget == tClr ? lifted : Convert(lifted, tClr);
        }
        if (classification.Inner is ConversionKind.Identity)
            return Convert(sourceNullable, tClr);
        throw Unsupported(sClr.Name, tClr.Name, at);
    }

    private static Expression ConvertScalar(
        Expression sourceClr, Type sourceType, Type targetType, ConversionKind kind, ITypeMethod? method,
        bool @checked, AbiEmitter.Context ctx, Node? at) {
        switch (kind) {
            case ConversionKind.Identity:
            case ConversionKind.ReferenceOrBoxing:
                return sourceClr.Type == targetType ? sourceClr : Convert(sourceClr, targetType);
            case ConversionKind.Numeric:
            case ConversionKind.NativeInteger: {
                var sourceWord = LocalType.WordTypeOf(sourceType);
                var targetWord = LocalType.WordTypeOf(targetType);
                var from = sourceClr.Type == sourceWord ? sourceClr : LocalType.AsWordType(sourceClr);
                Expression converted = @checked ? ConvertChecked(from, targetWord) : Convert(from, targetWord);
                return targetWord == targetType ? converted : Convert(converted, targetType);
            }
            case ConversionKind.EnumNumeric: {
                var sourceNumeric = sourceType.IsEnum ? Enum.GetUnderlyingType(sourceType) : sourceType;
                var targetNumeric = targetType.IsEnum ? Enum.GetUnderlyingType(targetType) : targetType;
                Expression from = sourceType.IsEnum ? Convert(sourceClr, sourceNumeric) : sourceClr;
                Expression converted = @checked
                    ? ConvertChecked(from, targetNumeric)
                    : Convert(from, targetNumeric);
                return targetType.IsEnum ? Convert(converted, targetType) : converted;
            }
            case ConversionKind.Declared: {
                if (method is not ClrMethod { MethodInfo: { } info }
                    || !info.IsStatic || info.GetParameters().Length != 1)
                    throw Unsupported(sourceType.Name, targetType.Name, at);
                var parameter = info.GetParameters()[0].ParameterType;
                var argument = sourceClr.Type == parameter ? sourceClr : Convert(sourceClr, parameter);
                return Call(null, info, argument);
            }
            case ConversionKind.ExplicitReference:
            case ConversionKind.NullableLift:
            case ConversionKind.NullableUnwrap:
            case ConversionKind.NullableLifted:
            case ConversionKind.None:
                throw Unsupported(sourceType.Name, targetType.Name, at);
        }
        throw new UnreachableException($"unhandled conversion kind '{kind}'.");
    }

    internal static Expression EncodeTarget(Expression clrValue, LocalType target, AbiEmitter.Context ctx) =>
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
