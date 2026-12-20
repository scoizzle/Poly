using System.Linq.Expressions;
using System.Reflection;

using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>
/// The single definition of the VM's long-slot ABI: how a value is classified
/// (inline word — numeric, boolean 0/non-zero, or IEEE bit pattern — and heap
/// handle) and converted in both directions — at compile time (<see cref="Expression"/> factories) and at
/// runtime (<see cref="LocalType.Write(object?, Type, VmManagedObjectHeap)"/>, by the declared type).
/// </summary>
/// <remarks>
/// Every ABI site delegates here. Analysis passes use <see cref="IsInline(Type)"/>
/// to predict the same classification the emitter applies. Handle 0 is the ABI
/// null sentinel; it is never a live object.
/// </remarks>
internal static class RingCodec {
    private static readonly MethodInfo HeapUnsafeGet = Ref<VmManagedObjectHeap>.Method(h => h.UnsafeGet(0));
    private static readonly MethodInfo HeapAllocate = Ref<VmManagedObjectHeap>.Method(h => h.Allocate(default!));
    private static readonly MethodInfo ArrayGetValue = Ref<Array>.Method(a => a.GetValue(0));
    private static readonly MethodInfo ArraySetValue = Ref<Array>.Method(a => a.SetValue(null, 0));
    private static readonly MethodInfo BitConverterInt64BitsToDouble =
        Ref.Method((Expression<Func<long, double>>)(v => BitConverter.Int64BitsToDouble(v)));
    private static readonly MethodInfo BitConverterDoubleToInt64Bits =
        Ref.Method((Expression<Func<double, long>>)(v => BitConverter.DoubleToInt64Bits(v)));

    // ── Classification ───────────────────────────────────────────

    /// <summary>True when <see cref="ValueRepresentationClassifier.KindFor(Type)"/>
    /// stores the value as an inline word. A nullable is a handle, so it is not
    /// inline. <see cref="ToFrame"/> and <see cref="FromFrame"/> convert it.</summary>
    public static bool IsInline(Type type) => LocalType.IsInline(type);

    /// <summary>True when the type stores its IEEE bit pattern in the slot.
    /// Exact <c>float</c>/<c>double</c> only; a nullable wraps the value in a
    /// heap cell, matching <see cref="FromClr"/>.</summary>
    public static bool IsIeee(Type type) => LocalType.IsIeee(type);

    /// <summary>True for the types C# performs an arithmetic operator on at 32 bits:
    /// <c>int</c>, plus every smaller integral type, which C# promotes to <c>int</c>
    /// before the operator runs (<c>short + short</c> is an <c>int</c> addition).
    /// <c>uint</c> is excluded: it is 32-bit but does not fit the signed <c>int</c>
    /// representation, so it keeps the word.</summary>
    public static bool IsInt32Width(Type type) =>
        type == typeof(int) || type == typeof(short) || type == typeof(byte)
        || type == typeof(sbyte) || type == typeof(ushort) || type == typeof(char);

    /// <summary>True for the types C# performs an arithmetic operator on at 64 bits.</summary>
    public static bool IsInt64Width(Type type) =>
        type == typeof(long) || type == typeof(ulong);

    /// <summary>The width an integer arithmetic operation runs at, from the two operand
    /// types analysis resolved. C# promotes to the wider operand, so one <c>long</c> makes
    /// the operation 64-bit; two 32-bit-width operands make it <c>int</c>, and the CLR then
    /// wraps the result at 32 bits.
    /// <para>An operand whose width analysis could not name has no width: this throws
    /// rather than answering the word, because a silent 64-bit guess is how
    /// [#289](https://github.com/scoizzle/Poly/issues/289) arose. A resolved non-integer
    /// type (a <c>bool</c>, a <c>decimal</c>) keeps the word it has always had.</para></summary>
    public static Type IntegerArithmeticWidth(Type? left, Type? right) {
        if (left is null || right is null)
            throw new VmCompileRejectedException(
                "cannot resolve the integer width of an arithmetic "
                + $"operand (left={left?.Name ?? "unresolved"}, right={right?.Name ?? "unresolved"}).");
        if (IsInt64Width(left) || IsInt64Width(right))
            return typeof(long);
        if (IsInt32Width(left) && IsInt32Width(right))
            return typeof(int);
        // C#'s unsigned 32-bit set: uint beside a byte, a ushort, a char or a uint promotes to uint, so the
        // operation wraps at 32 bits. Beside an int, an sbyte, a short or a long it promotes to long instead.
        if ((left == typeof(uint) && IsUnsigned32OrSmaller(right)) || (right == typeof(uint) && IsUnsigned32OrSmaller(left)))
            return typeof(uint);
        return typeof(long);
    }

    /// <summary>The types C# keeps in <c>uint</c> beside a <c>uint</c>: the unsigned types narrower than
    /// <c>uint</c>, plus <c>uint</c> itself and <c>char</c>, which converts to it.</summary>
    private static bool IsUnsigned32OrSmaller(Type type) =>
        type == typeof(uint) || type == typeof(byte) || type == typeof(ushort) || type == typeof(char);

    /// <summary>An IEEE <c>double</c> expression as its ring slot: the raw bit
    /// pattern. The one writer of the double-to-long bitcast.</summary>
    public static Expression ToIeee(Expression ieeeDouble) =>
        Call(BitConverterDoubleToInt64Bits, ieeeDouble);

    /// <summary>A ring slot holding IEEE bits, as a CLR <c>double</c>. The one
    /// reader of the long-to-double bitcast.</summary>
    public static Expression FromIeee(Expression ringVal) =>
        Call(BitConverterInt64BitsToDouble, ringVal);

    /// <summary>The CLR type of a ring local holding a value of
    /// <paramref name="clrType"/>: <c>double</c>, <c>float</c> and <c>int</c> keep their
    /// own type, and every other shape — a wider integer, a smaller integral type C#
    /// promotes to <c>int</c> before an operator, a handle, or a type analysis could not
    /// resolve — uses the <c>long</c> word.</summary>
    public static Type SlotTypeOf(Type? clrType) =>
        clrType is null ? typeof(long) : LocalType.Of(clrType).SlotType;

    /// <summary>True when a ring local's own type is the value, rather than the word.</summary>
    public static bool IsTypedSlot(Type slotType) =>
        LocalType.Of(slotType).IsTyped;

    /// <summary>A typed slot expression as the word. The one place an expression-level
    /// IEEE value becomes its bit pattern; a <c>float</c> widens first because the word
    /// form of both IEEE widths is a <c>double</c>'s bits, and an <c>int</c> widens
    /// numerically because it is a number, not a bit pattern.</summary>
    public static Expression ToWord(Expression value) => LocalType.ToWord(value);

    /// <summary>The frame word of a local. <c>Nullable&lt;T&gt;</c> becomes a handle
    /// here: absent is 0, present is the boxed underlying value.</summary>


    /// <summary>Encode a CLR value of <paramref name="clr"/> as its frame word.
    /// The representation for <paramref name="clr"/> owns the spelling.</summary>
    public static Expression ToFrame(Expression value, Type clr, Expression heap) =>
        LocalType.Encode(value, clr, heap);

    /// <summary>Read a frame word as <paramref name="target"/>. <paramref name="source"/>
    /// is what the word means, which is the same representation <see cref="ToFrame"/> wrote.</summary>
    public static Expression FromFrame(Expression word, Type? source, Type target, Expression heap) =>
        LocalType.Decode(word, source, target, heap);

    private static readonly MethodInfo ReadNullableInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, Type, object?>>)(
            (h, v, t) => ReadNullable(h, v, t)));

    /// <summary>A frame handle as <paramref name="nullableType"/>. Handle 0 is
    /// <c>default</c>.</summary>
    public static Expression UnboxToNullable(Expression handle, Type nullableType, Expression heap) {
        var underlying = Nullable.GetUnderlyingType(nullableType)
            ?? throw new VmCompileRejectedException(
                $"'{nullableType}' is not a nullable value.");
        // ReadNullable requires the boxed value to be the underlying type (or a C# char/native-integer word
        // conversion); a wider boxed integer is a mismatched pair and throws InvalidCastException.
        var word = ToWord(handle);
        var payload = Convert(
            Call(ReadNullableInfo, heap, word, Constant(underlying, typeof(Type))),
            underlying);
        return Condition(
            Equal(word, Constant(0L)),
            Default(nullableType),
            Convert(payload, nullableType));
    }

    /// <summary>Box a <c>Nullable&lt;T&gt;</c> as its frame word.</summary>
    public static Expression BoxNullable(Expression value, Expression heap) {
        var boxed = Variable(typeof(object), "_nullable");
        return Block([boxed],
            Assign(boxed, Convert(value, typeof(object))),
            Condition(
                Equal(boxed, Constant(null, typeof(object))),
                Constant(0L),
                Convert(Call(heap, HeapAllocate, boxed), typeof(long))));
    }

    /// <summary>The word as a typed slot expression: the mirror of
    /// <see cref="ToWord"/>, for a local whose own type is <paramref name="slotType"/>.</summary>
    public static Expression FromWord(Expression word, Type slotType) =>
        LocalType.FromSlot(word, slotType);

    /// <summary>The value at a slot's storage type. IEEE is the bit pattern.
    /// <c>int</c> is numeric.</summary>
    public static Expression AsRepresentation(Expression value, Type representation) =>
        LocalType.AsSlot(value, representation);

    /// <summary>The value as the number <paramref name="representation"/> denotes,
    /// not its bit pattern.</summary>
    public static Expression NumericTo(Expression value, Type representation) =>
        LocalType.Numeric(value, representation);

    /// <summary>Fold a compile-time constant into its inline ring slot. Null is
    /// the null sentinel 0; float and double are IEEE bit patterns; <c>ulong</c>
    /// uses an unchecked 64-bit bitcast so <c>ulong.MaxValue</c> round-trips.</summary>
    public static bool TryInlineConstant(object? value, out long raw) =>
        LocalType.TryInline(value, out raw);

    /// <summary>True when a node's value is an IEEE bit pattern (float/double).</summary>
    public static bool IsIeee(Node node, AnalysisResult? analysis) =>
        ValueRepresentationClassifier.ClrTypeOf(analysis, node) is { } clr && IsIeee(clr);

    /// <summary>True when a node's slot uses the ABI null sentinel: a literal
    /// null, a heap reference, or a nullable value type.</summary>
    public static bool UsesNullSentinel(Node node, AnalysisResult? analysis) {
        var (kind, clr) = ValueRepresentationClassifier.Classify(analysis, node);
        if (kind == ValueRepresentationKind.HeapRef) return true;
        return clr is Type t && Nullable.GetUnderlyingType(t) is not null;
    }

    /// <summary>Whether a call argument sits in its slot as a raw scalar (not a
    /// heap handle). The value representation decides; without one, the
    /// argument's resolved type does. An argument the emitter cannot place is a
    /// compile error — there is no "treat unknown as a handle" fallback.</summary>
    public static bool IsStackScalar(Node node, AnalysisResult? analysis) {
        switch (ValueRepresentationClassifier.KindOf(analysis, node)) {
            case ValueRepresentationKind.StackScalar:
                return true;
            case ValueRepresentationKind.HeapRef:
                return false;
        }
        var type = analysis?.GetResolvedType(node)
            ?? throw new VmCompileRejectedException(
                $"cannot tell whether argument '{node}' is a scalar or a reference.");
        return type.GetRuntimeType() is { IsValueType: true };
    }

    // ── Compile-time conversion ──────────────────────────────────

    /// <summary>Read a ring slot as a CLR value of <paramref name="targetType"/>.
    /// A <c>bool</c> target is the 0/1 test. A <c>float</c> or <c>double</c>
    /// target converts the word numerically unless the source is itself IEEE.
    /// Anything else is <see cref="FromFrame"/>.</summary>
    public static Expression ToClr(
        Expression ringVal, Type targetType, Node? source, AnalysisResult? analysis, Expression heap) {
        var (kind, sourceClr) = ValueRepresentationClassifier.Classify(analysis, source);
        if (targetType == typeof(double) || targetType == typeof(float)) {
            if (sourceClr is not null && IsIeee(sourceClr))
                return FromFrame(ringVal, sourceClr, targetType, heap);
            return Convert(ringVal, targetType);
        }
        if (targetType == typeof(bool))
            return NotEqual(ringVal, Constant(0L));
        if (sourceClr is null) {
            if (targetType.IsValueType && IsInline(targetType))
                return Convert(ringVal, targetType);
            return Convert(DerefObject(heap, ringVal), targetType);
        }
        return FromFrame(ringVal, sourceClr, targetType, heap);
    }

    /// <summary>A CLR value crossing into the frame as a word of <paramref name="declared"/> (an array element, an
    /// enumerator's current, a delegate's argument), classified at compile time. A scalar is unboxed as the declared
    /// type and encoded; a handle-typed value type is checked by its unbox, a reference is its own handle, and null is
    /// the absent sentinel. A value of another value type is the CLR's <see cref="InvalidCastException"/>.</summary>
    public static Expression WriteAs(Expression value, Type declared, Expression heap) {
        if (LocalType.Of(declared).Kind != ValueRepresentationKind.HeapRef)
            return LocalType.Encode(Convert(value, declared), declared, heap);
        var boxed = Variable(typeof(object), "_written");
        var target = Nullable.GetUnderlyingType(declared) ?? declared;
        Expression handle = target.IsValueType
            ? Block(Convert(boxed, target), Box(boxed, heap))
            : Box(boxed, heap);
        return Block([boxed],
            Assign(boxed, Convert(value, typeof(object))),
            Condition(Equal(boxed, Constant(null)), Constant(0L), handle));
    }

    /// <summary>A frame word of <paramref name="source"/> as the CLR object an <c>object[]</c> element holds.
    /// A word whose type is unknown has no object form: it fails closed.</summary>
    private static Expression AsElementObject(Expression word, Type? source, Expression heap) =>
        source is null
            ? throw new VmCompileRejectedException(
                "cannot store a value of unresolved type into an array element.")
            : Convert(LocalType.Decode(word, source, source, heap), typeof(object));

    /// <summary>Allocate a value on the heap and return its ring handle. Use for
    /// a value whose representation is known to be heap-resident.</summary>
    public static Expression Box(Expression value, Expression heap) =>
        Convert(Call(heap, HeapAllocate, value), typeof(long));

    // ── Runtime conversion ───────────────────────────────────────

    /// <summary>Runtime cast of a heap handle to <paramref name="target"/>.
    /// A non-matching value fails closed as an <see cref="InvalidCastException"/>.</summary>
    public static long Cast(VmManagedObjectHeap heap, long raw, Type target) {
        if (raw == 0L) {
            if (target.IsValueType)
                throw new InvalidCastException($"Cannot convert null to '{target}'.");
            return 0L;
        }
        var value = heap.UnsafeGet((int)raw);
        if (value is null) {
            if (target.IsValueType)
                throw new InvalidCastException($"Cannot convert null to '{target}'.");
            return 0L;
        }
        if (target.IsInstanceOfType(value))
            return raw;
        // Entity types publish IDictionary<string, object>. The instance is
        // IDictionary<string, object?> (invariance blocks the CLR cast).
        if (target == typeof(IDictionary<string, object>) && value is IDictionary<string, object?>)
            return raw;
        throw new InvalidCastException($"Cannot convert '{value.GetType()}' to '{target}'.");
    }

    /// <summary>Runtime cast of a heap handle to a <c>Nullable&lt;U&gt;</c> target, the
    /// way <c>(U?)obj</c> reads it: a null handle or null heap value is absent, a boxed
    /// <c>U</c> is present, and anything else fails closed. The caller stores the result in
    /// a <c>Nullable&lt;U&gt;</c> ring local, so absence is the nullable's own default
    /// rather than the word 0, which a nullable slot reads as a present zero.</summary>
    public static object? CastToNullable(VmManagedObjectHeap heap, long raw, Type target) {
        if (raw == 0L)
            return null;
        var value = heap.UnsafeGet((int)raw);
        if (value is null)
            return null;
        if (Nullable.GetUnderlyingType(target)!.IsInstanceOfType(value))
            return value;
        throw new InvalidCastException($"Cannot convert '{value.GetType()}' to '{target}'.");
    }

    /// <summary>The boxed underlying value of a nullable frame slot, or null
    /// when the handle is the absent sentinel. A boxed value of the wrong type fails
    /// closed as an <see cref="InvalidCastException"/>, except the C# conversions the
    /// frame can carry: a char widens by its code point and a native integer goes
    /// through its word.</summary>
    public static object? ReadNullable(VmManagedObjectHeap heap, long handle, Type underlying) {
        if (handle == 0L) return null;
        var obj = heap.UnsafeGet((int)handle);
        if (obj is null) return null;
        if (underlying.IsInstanceOfType(obj))
            return obj;
        // IntPtr and UIntPtr are not IConvertible: a native integer goes through its word (LocalType.WordTypeOf).
        // A char is not IConvertible to IEEE or decimal: C# widens it by its code point.
        if (obj is char code) {
            if (underlying == typeof(nint) || underlying == typeof(nuint)) {
                var bits = (long)code;
                return underlying == typeof(nint) ? (nint)bits : (nuint)bits;
            }
            if (IsNumericUnderlying(underlying))
                return System.Convert.ChangeType((int)code, underlying, System.Globalization.CultureInfo.InvariantCulture);
            throw new InvalidCastException($"Cannot convert '{typeof(char)}' to '{underlying}'.");
        }
        if (obj is nint or nuint) {
            var native = obj.GetType();
            obj = obj is nint signed ? (long)signed : (ulong)(nuint)obj;
            if (underlying == typeof(nint) || underlying == typeof(nuint)) {
                var bits = obj is ulong unsigned ? unchecked((long)unsigned)
                    : System.Convert.ToInt64(obj, System.Globalization.CultureInfo.InvariantCulture);
                return underlying == typeof(nint) ? (nint)bits : unchecked((nuint)(ulong)bits);
            }
            if (IsNumericUnderlying(underlying))
                return System.Convert.ChangeType(obj, underlying, System.Globalization.CultureInfo.InvariantCulture);
            throw new InvalidCastException($"Cannot convert '{native}' to '{underlying}'.");
        }
        throw new InvalidCastException($"Cannot convert '{obj.GetType()}' to '{underlying}'.");
    }

    private static bool IsNumericUnderlying(Type type) =>
        type == typeof(sbyte) || type == typeof(byte) || type == typeof(short) || type == typeof(ushort)
        || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong)
        || type == typeof(float) || type == typeof(double) || type == typeof(decimal)
        || type == typeof(nint) || type == typeof(nuint);

    public static long UnboxNullable(VmManagedObjectHeap heap, long handle) {
        if (handle == 0L) return 0L;
        var obj = heap.UnsafeGet((int)handle);
        if (obj is null) return 0L;
        return System.Convert.ToInt64(obj);
    }

    /// <summary>Runtime <c>as</c>: the same handle when the heap value is
    /// assignable to <paramref name="target"/>, otherwise the null sentinel.</summary>
    public static long TypeAs(VmManagedObjectHeap heap, long raw, Type target) {
        if (raw == 0L) return 0L;
        var obj = heap.UnsafeGet((int)raw);
        return obj is not null && target.IsInstanceOfType(obj) ? raw : 0L;
    }

    // ── Heap shapes ──────────────────────────────────────────────

    /// <summary>Slot 0 of a closure array holds the boxed lambda index.</summary>
    public const int ClosureIndexSlot = 0;

    /// <summary>Index of the first capture cell in a closure array.</summary>
    public const int FirstCaptureIndex = 1;

    /// <summary>Dereference a heap handle as an object — the one deref idiom used
    /// by the emitter (see <see cref="VmManagedObjectHeap.UnsafeGet"/>).</summary>
    public static Expression DerefObject(Expression heap, Expression handle) =>
        Call(heap, HeapUnsafeGet, Convert(handle, typeof(int)));

    /// <summary>Dereference a heap handle as the closure <c>object[]</c>.</summary>
    public static Expression ObjectArray(Expression heap, Expression handle) =>
        Convert(DerefObject(heap, handle), typeof(object[]));

    /// <summary>Dereference a heap handle as a <c>long[]</c> (a VM array of
    /// value-type elements, or a <c>long[1]</c> capture cell).</summary>
    public static Expression LongArray(Expression heap, Expression handle) =>
        Convert(DerefObject(heap, handle), typeof(long[]));

    /// <summary>The <c>long[1]</c> cell a captured variable's slot points at, or a
    /// closure's capture entry. <see cref="SlotLocation.Cell"/> is the one
    /// read/write path for it.</summary>
    public static Expression CellArray(Expression heap, Expression handle) =>
        LongArray(heap, handle);

    /// <summary>The capture cell at <paramref name="captureIndex"/> in a closure.
    /// The <see cref="FirstCaptureIndex"/> header offset is applied here.</summary>
    public static Expression ClosureCell(
        Expression heap, Expression closureHandle, int captureIndex) =>
        Convert(
            ArrayAccess(
                ObjectArray(heap, closureHandle),
                Constant(FirstCaptureIndex + captureIndex)),
            typeof(long[]));

    /// <summary>The VM array storage for an element type: <c>long[]</c> for a
    /// value-type element (a scalar slot or a handle), <c>object[]</c> for a
    /// reference element. Creation-side only; <c>null</c> (unknown) is not an
    /// array shape — see <see cref="ArrayElementRead"/> for the read fallback.</summary>
    public static Type ArraySlotElementType(Type? elementClr) =>
        elementClr is { IsValueType: true } ? typeof(long) : typeof(object);

    /// <summary>The CLR array type a VM array of <paramref name="elementClr"/> is created
    /// as: <c>long[]</c> when the element is a slot word, <c>object[]</c> when it is a
    /// handle. One definition, so a promoted local's type cannot disagree with creation.</summary>
    public static Type ArrayClrType(Type? elementClr) =>
        ArraySlotElementType(elementClr).MakeArrayType();

    /// <summary>Read one element of a VM array. A null
    /// <paramref name="elementClr"/> means the element type is unknown at compile
    /// time, so the arm dispatches on the runtime array shape (<c>long[]</c> vs
    /// <c>object[]</c>).</summary>
    public static Expression ArrayElementRead(
        Expression heap, Expression handle, Expression index, Type? elementClr) {
        var idx = Convert(index, typeof(int));
        // Only a host array has a nullable element (the VM creates none): it is read as the CLR array it is.
        if (elementClr is not null && Nullable.GetUnderlyingType(elementClr) is not null)
            return WriteAs(Call(Convert(DerefObject(heap, handle), typeof(Array)), ArrayGetValue, idx), elementClr, heap);
        if (elementClr is { IsValueType: true }) {
            var longArr = Variable(typeof(long[]), "_longArr");
            return Block([longArr],
                Assign(longArr, LongArray(heap, handle)),
                ArrayAccess(longArr, idx));
        }
        if (elementClr is not null) {
            var objArr = Variable(typeof(object[]), "_objArr");
            return Block([objArr],
                Assign(objArr, ObjectArray(heap, handle)),
                WriteAs(ArrayAccess(objArr, idx), elementClr, heap));
        }
        var raw = DerefObject(heap, handle);
        var longArrU = Variable(typeof(long[]), "_longArr");
        var objArrU = Variable(typeof(object[]), "_objArr");
        return Condition(
            TypeIs(raw, typeof(long[])),
            Block([longArrU],
                Assign(longArrU, Convert(raw, typeof(long[]))),
                ArrayAccess(longArrU, idx)),
            Block([objArrU],
                Assign(objArrU, Convert(raw, typeof(object[]))),
                WriteAs(ArrayAccess(objArrU, idx), typeof(object), heap)));
    }

    /// <summary>Store one element of a VM array. A value-type element
    /// (<c>long[]</c> array) composes with <see cref="CoerceIndexStore"/>; a
    /// reference element (<c>object[]</c> array) boxes. A null
    /// <paramref name="elementClr"/> dispatches on the runtime array shape and
    /// stores the raw slot in the <c>long[]</c> arm.</summary>
    public static Expression ArrayElementWrite(
        Expression heap, Expression handle, Expression index, Expression value,
        Type? elementClr, Type? valueClr, bool valueIsIeee) {
        var idx = Convert(index, typeof(int));
        if (elementClr is not null && Nullable.GetUnderlyingType(elementClr) is not null)
            return Call(Convert(DerefObject(heap, handle), typeof(Array)), ArraySetValue,
                AsElementObject(value, valueClr, heap), idx);
        if (elementClr is { IsValueType: true }) {
            var longArr = Variable(typeof(long[]), "_assignLongArr");
            return Block([longArr],
                Assign(longArr, LongArray(heap, handle)),
                Assign(ArrayAccess(longArr, idx),
                    CoerceIndexStore(value, elementClr, valueIsIeee)));
        }
        if (elementClr is not null) {
            var objArr = Variable(typeof(object[]), "_assignObjArr");
            return Block([objArr],
                Assign(objArr, ObjectArray(heap, handle)),
                Assign(ArrayAccess(objArr, idx), AsElementObject(value, valueClr, heap)));
        }
        var raw = DerefObject(heap, handle);
        var longArrU = Variable(typeof(long[]), "_assignLongArr");
        var objArrU = Variable(typeof(object[]), "_assignObjArr");
        return IfThenElse(
            TypeIs(raw, typeof(long[])),
            Block([longArrU],
                Assign(longArrU, Convert(raw, typeof(long[]))),
                Assign(ArrayAccess(longArrU, idx), value)),
            Block([objArrU],
                Assign(objArrU, Convert(raw, typeof(object[]))),
                Assign(ArrayAccess(objArrU, idx), AsElementObject(value, valueClr, heap))));
    }

    /// <summary>Store a value into a value-type VM array element: bit-encode an
    /// integer into an IEEE slot, and fail closed on the reverse (where C#
    /// rejects the conversion).</summary>
    public static Expression CoerceIndexStore(
        Expression value, Type elementClr, bool valueIsIeee) {
        bool elementIeee = elementClr == typeof(double) || elementClr == typeof(float);
        if (elementIeee == valueIsIeee)
            return value;
        if (!elementIeee)
            throw new VmCompileRejectedException(
                $"cannot store a floating-point value into a '{elementClr.Name}' array element.");
        return ToIeee(Convert(value, typeof(double)));
    }

    /// <summary>Read one element through a promoted array's typed CLR local: the array
    /// object itself is indexed, so there is no handle deref and no <c>castclass</c>. The
    /// local's own type is the array shape the heap holds — <c>long[]</c> for a value-type
    /// element (its slot word), <c>object[]</c> for a reference element — so this answers
    /// exactly what <see cref="ArrayElementRead"/> answers, without the deref.</summary>
    public static Expression CachedElementRead(
        Expression arrayLocal, Expression index, Expression heap) {
        var idx = Convert(index, typeof(int));
        return arrayLocal.Type == typeof(long[])
            ? ArrayAccess(arrayLocal, idx)
            : WriteAs(ArrayAccess(Convert(arrayLocal, typeof(object[])), idx), typeof(object), heap);
    }

    /// <summary>Store one element through a promoted array's typed CLR local. The element
    /// coercion is <see cref="CoerceIndexStore"/>'s, unchanged, so a promoted write encodes
    /// the same bits the heap path wrote.</summary>
    public static Expression CachedElementWrite(
        Expression arrayLocal, Expression index, Expression value,
        Type? elementClr, Type? valueClr, bool valueIsIeee, Expression heap) {
        var idx = Convert(index, typeof(int));
        if (arrayLocal.Type == typeof(long[]))
            return Assign(ArrayAccess(arrayLocal, idx),
                elementClr is null ? value : CoerceIndexStore(value, elementClr, valueIsIeee));
        return Assign(ArrayAccess(Convert(arrayLocal, typeof(object[])), idx),
            AsElementObject(value, valueClr, heap));
    }
}