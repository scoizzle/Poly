using System.Linq.Expressions;

using static System.Linq.Expressions.Expression;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>
/// A value the emitter is operating on: its static <see cref="LocalType"/> form plus
/// where it lives. The producing <see cref="Code"/> is kept separate from the pure
/// <see cref="Read"/> expression so a conversion can evaluate the value once without
/// duplicating side effects. Emitter arms use this handle for reading, writing, word
/// bridging and conversions instead of asking an expression's CLR type.
/// </summary>
internal readonly record struct EmitterValue(
    LocalType Form, Expression Code, Expression Read, SlotLocation? Place) {

    public Type Clr => Form.Clr;

    /// <summary>True when this value has producing code to evaluate before its read.</summary>
    public bool HasCode => Code is not DefaultExpression { Type: var type } || type != typeof(void);

    public static EmitterValue Pure(LocalType form, Expression read, SlotLocation? place = null) =>
        new(form, Empty(), read, place);

    /// <summary>Read the stored value as <paramref name="target"/>'s CLR type,
    /// decoding a word or typed slot by the value's static form.</summary>
    public Expression ReadAs(Type target, AbiEmitter.Context ctx) =>
        Place is { } place
            ? place.ReadAs(ctx, target)
            : LocalType.ReadStorageAs(Read, Read.Type, target, ctx.HeapLocal);

    public Expression ReadClr(AbiEmitter.Context ctx) => ReadAs(Form.Clr, ctx);

    /// <summary>The frame word this value encodes to. A typed ring slot crosses the
    /// word bridge here once; a word slot is already its word.</summary>
    public Expression Word(AbiEmitter.Context ctx) =>
        Place is SlotLocation.Ring ring
            ? ctx.RingWord(ring.Slot, ring.Representation)
            : LocalType.Encode(Read, Read.Type, ctx.HeapLocal);

    /// <summary>Convert this value to <paramref name="target"/> and return the cast
    /// result at the cast storage shape.</summary>
    public Expression ConvertTo(
        LocalType target, ValueConversionRequest request, AbiEmitter.Context ctx) =>
        ValueConversionEmitter.ApplyCast(this,
            ValueConversion.Resolve(Form, target, request, ctx.Analysis?.TypeSystem), ctx);

    /// <summary>Convert this value to <paramref name="destinationForm"/> and store it
    /// in <paramref name="destination"/>.</summary>
    public Expression WriteTo(
        SlotLocation destination, LocalType destinationForm, AbiEmitter.Context ctx) =>
        ValueConversionEmitter.Write(this, destinationForm, destination, ctx);

    /// <summary>The value after its producing code, or the read alone when it has none.</summary>
    public Expression Evaluate() => HasCode ? Block(Code, Read) : Read;
}
