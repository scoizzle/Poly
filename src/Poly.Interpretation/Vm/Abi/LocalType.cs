using System.Collections.Concurrent;
using System.Reflection;

using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>
/// What a frame word means: one registered <see cref="LocalType"/> per CLR type.
/// <see cref="Of(Type)"/> is the one classification.
/// <see cref="ValueRepresentationClassifier.KindFor"/> reports <see cref="Kind"/>.
/// A typed read of a stored word is <see cref="FromWord"/>; a typed write is
/// <see cref="Encode"/>. A primitive of at most 64 bits is an
/// <see cref="Int64Local"/>, <see cref="Int32Local"/>, <see cref="IEEELocal"/>, or
/// <see cref="FlagLocal"/>, never a handle. <see cref="TemporalLocal"/> is a word
/// for <c>DateTime</c>, <c>DateOnly</c>, and <c>TimeOnly</c>.
/// </summary>
internal abstract record LocalType(Type Clr) {
    private static readonly ConcurrentDictionary<Type, LocalType> Forms = new();

    public abstract ValueRepresentationKind Kind { get; }

    /// <summary>True when this form is a <c>Nullable&lt;T&gt;</c>.</summary>
    public bool IsNullable => Nullable.GetUnderlyingType(Clr) is not null;

    /// <summary>The local type of <paramref name="clr"/>. Cached. Nullable
    /// wraps the local type of its underlying type.</summary>
    public static LocalType Of(Type clr) => Forms.GetOrAdd(clr, Create);

    /// <summary>Encode <paramref name="value"/> as the frame word of <paramref name="clr"/>. A <c>long</c>
    /// word is a frame word whose source type is not stated here: it cannot be encoded as another type.</summary>
    public static Expression Encode(Expression value, Type clr, Expression heap) {
        if (value.Type == typeof(long) && clr != typeof(long))
            throw new VmCompileRejectedException(
                $"cannot encode a 'long' word as '{clr.Name}' without its source type.");
        var form = Of(clr);
        var nullableValue = Nullable.GetUnderlyingType(value.Type) is not null;
        if (value.Type != clr && value.Type != typeof(long) && !nullableValue
            && (form is NullableLocal || form.Kind == ValueRepresentationKind.StackScalar))
            value = Convert(value, clr);
        return form.ToFrame(value, heap);
    }

    /// <summary>Read a frame word whose meaning is <paramref name="source"/> as <paramref name="target"/>.</summary>
    public static Expression Decode(Expression word, Type? source, Type target, Expression heap) {
        source ??= word.Type;
        return Of(source).FromWord(word, target, heap);
    }

    /// <summary>Read an expression stored at <paramref name="storage"/> (a typed slot's
    /// CLR type or a <c>long</c> frame word) as a CLR value of <paramref name="target"/>.
    /// A mismatched storage/target pair fails closed.</summary>
    public static Expression ReadStorageAs(
        Expression read, Type storage, Type target, Expression heap) {
        if (read.Type != storage)
            throw new VmCompileRejectedException(
                $"cannot read a '{read.Type.Name}' expression stored as '{storage.Name}'.");
        if (target == storage)
            return read;
        if (storage == typeof(long)) {
            var form = Of(target);
            return form.FromWord(read, form.Clr, heap);
        }
        if (target == typeof(long))
            return Encode(read, storage, heap);
        try {
            return Of(storage).FromWord(read, target, heap);
        }
        catch (InvalidOperationException exception) {
            throw new VmCompileRejectedException(
                $"cannot read a '{storage.Name}' slot as '{target.Name}'.", exception);
        }
    }

    /// <summary>The frame word for a runtime value stored where <paramref name="declared"/> is the static type, encoded
    /// by the declared type only. For a value type, a value of another runtime type converts where C# converts it
    /// implicitly at a call site (the type system's answer, <c>ITypeSystem.Conversion</c>); any other value is refused, and
    /// so is null for a non-nullable value type. A reference-typed declaration takes the reference as its handle (a
    /// host object passed for an AST type is dispatched by name); null is the absent sentinel.</summary>
    public static long Write(object? value, Type declared, VmManagedObjectHeap heap, ITypeSystem typeSystem) {
        ArgumentNullException.ThrowIfNull(typeSystem);
        if (declared.IsByRef)
            throw new InvalidOperationException($"VM rejected: by-ref type '{declared}' has no frame word.");
        var target = Nullable.GetUnderlyingType(declared) ?? declared;
        if (value is null)
            return declared.IsValueType && target == declared
                ? throw new InvalidOperationException($"VM rejected: null is not a '{declared.Name}'.")
                : 0L;
        if (target.IsValueType && !target.IsInstanceOfType(value))
            value = ConvertImplicitly(value, target, typeSystem);
        var form = Of(declared);
        return form.Kind == ValueRepresentationKind.HeapRef ? heap.Allocate(value) : form.ToRing(value, heap);
    }

    /// <summary><paramref name="value"/> as <paramref name="target"/> by the caller's implicit conversion: a declared
    /// <c>op_Implicit</c> runs, a built-in numeric widening converts. There is no other conversion. The VM runs CLR
    /// values and asks the type system the analysis supplied (#998 T4c).</summary>
    private static object ConvertImplicitly(object value, Type target, ITypeSystem typeSystem) {
        var registry = ClrTypeDefinitionRegistry.Shared;
        var conversion = typeSystem.Conversion(
            registry.GetTypeDefinition(value.GetType()), registry.GetTypeDefinition(target));
        if (conversion is { Kind: ConversionOperatorKind.Implicit }) {
            if (conversion.Method is ClrMethod declaredMethod)
                return declaredMethod.MethodInfo.Invoke(null, [value])!;
            // A native integer and char to IEEE are not IConvertible pairs: go through the word C# widens them by.
            object source = value switch { nint n => (long)n, nuint n => (ulong)n, char c => (int)c, _ => value };
            if (target == typeof(nint))
                return (nint)System.Convert.ToInt64(source, System.Globalization.CultureInfo.InvariantCulture);
            if (target == typeof(nuint))
                return (nuint)System.Convert.ToUInt64(source, System.Globalization.CultureInfo.InvariantCulture);
            if (source is IConvertible && typeof(IConvertible).IsAssignableFrom(target))
                return System.Convert.ChangeType(source, target, System.Globalization.CultureInfo.InvariantCulture);
        }
        throw new InvalidOperationException(
            $"VM rejected: a '{value.GetType().Name}' does not convert implicitly to '{target.Name}'.");
    }

    /// <summary>The local type of a node, after analysis replacement. A statement is
    /// none. A constant uses <see cref="Of(Type)"/> on the value's type.</summary>
    public static (LocalType? Form, Type? Clr) Of(INodeMetadataProvider? provider, Node? node) {
        if (node is null)
            return (null, null);
        var effective = provider?.GetNodeReplacement(node) ?? node;
        if (effective is Return { Value: { } returned })
            return Of(provider, returned);
        if (effective is Statement)
            return (NoneLocal.Instance, null);
        if (effective is TryCatchFinally tryCatch)
            return Of(provider, tryCatch.TryBlock);
        if (effective is Constant constant) {
            if (constant.Value is null)
                return (Of(typeof(object)), null);
            var valueType = constant.Value.GetType();
            return (Of(valueType), valueType);
        }
        var type = provider?.GetResolvedType(effective)?.GetRuntimeType()
            ?? provider?.GetResolvedMember(effective)?.MemberTypeDefinition.GetRuntimeType()
            ?? InferReturn(provider, effective);
        return type is null ? (null, null) : (Of(type), type);
    }

    private static Type? InferReturn(INodeMetadataProvider? provider, Node node) {
        if (provider is null)
            return null;
        if (node is not Invoke { Delegate: Member member } invoke)
            return null;
        var receiverDefinition = provider.GetResolvedType(member.Value);
        if (receiverDefinition is null or AstTypeDefinition)
            return null;
        var receiver = receiverDefinition.GetRuntimeType();
        if (receiver is null)
            return null;
        var returns = receiver
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Where(method => method.Name == member.MemberName
                && method.GetParameters().Length == invoke.Arguments.Length)
            .Select(method => method.ReturnType)
            .Distinct()
            .ToArray();
        return returns.Length == 1 ? returns[0] : null;
    }

    public static bool TryInline(object? value, out long raw) {
        if (value is null) {
            raw = 0L;
            return true;
        }
        var form = Of(value.GetType());
        if (form.Kind != ValueRepresentationKind.StackScalar) {
            raw = 0L;
            return false;
        }
        raw = form.ToRing(value, heap: null!);
        return true;
    }

    public abstract long ToRing(object value, VmManagedObjectHeap heap);

    /// <summary>The CLR type of a ring local for this form. <c>float</c>,
    /// <c>double</c>, the 32-bit integer family, and <c>Nullable&lt;T&gt;</c> keep
    /// a typed local. Every other form uses the <c>long</c> word.</summary>
    public Type SlotType => this switch {
        IEEELocal => Clr,
        Int32Local => typeof(int),
        NullableLocal => Clr,
        _ => typeof(long),
    };

    /// <summary>True when a ring local of <see cref="SlotType"/> holds the value
    /// rather than the word.</summary>
    public bool IsTyped => SlotType != typeof(long);

    public static bool IsInline(Type type) =>
        Of(type).Kind == ValueRepresentationKind.StackScalar;

    public static bool IsIeee(Type type) => Of(type) is IEEELocal;

    /// <summary>An expression-level value as its frame word. An <c>int</c> widens.
    /// IEEE becomes bits. Anything already a word stays a word.</summary>
    public static Expression ToWord(Expression value) =>
        value.Type == typeof(int) ? Convert(value, typeof(long))
        : Of(value.Type) is IEEELocal ? RingCodec.ToIeee(Convert(value, typeof(double)))
        : value;

    /// <summary>The word as a typed ring slot. Only <c>int</c>, <c>float</c>, and
    /// <c>double</c> slots differ from the word.</summary>
    public static Expression FromSlot(Expression word, Type slotType) =>
        slotType == typeof(int) ? Convert(word, typeof(int))
        : slotType == typeof(float) ? Convert(RingCodec.FromIeee(word), typeof(float))
        : slotType == typeof(double) ? RingCodec.FromIeee(word)
        : word;

    /// <summary><paramref name="value"/> stored at <paramref name="slotType"/>.
    /// Between a word and an IEEE slot this is the bit pattern. Between a word
    /// and an <c>int</c> or <c>uint</c> slot it is numeric.</summary>
    public static Expression AsSlot(Expression value, Type slotType) {
        if (value.Type == slotType)
            return value;
        if (slotType == typeof(int))
            return Convert(Of(value.Type) is IEEELocal ? RingCodec.FromIeee(value) : value, typeof(int));
        if (slotType == typeof(uint))
            return Convert(Of(value.Type) is IEEELocal ? RingCodec.FromIeee(value) : value, typeof(uint));
        if (value.Type == typeof(int))
            return slotType == typeof(double) ? Convert(value, typeof(double))
                : slotType == typeof(float) ? Convert(Convert(value, typeof(double)), typeof(float))
                : Convert(value, typeof(long));
        return FromSlot(ToWord(value), slotType);
    }

    /// <summary><paramref name="value"/> as the number <paramref name="target"/>
    /// denotes. A word widens to <c>double</c>. A <c>double</c> truncates. This
    /// is not the IEEE bitcast. Any target other than the supported numeric types
    /// fails closed.</summary>
    public static Expression Numeric(Expression value, Type target) =>
        value.Type == target ? value
        : target == typeof(double) ? Convert(value, typeof(double))
        : target == typeof(float) ? Convert(Convert(value, typeof(double)), typeof(float))
        : target == typeof(int) ? Convert(value, typeof(int))
        : target == typeof(long) ? Convert(Convert(value, typeof(double)), typeof(long))
        : throw new VmCompileRejectedException($"cannot numerically convert to '{target.Name}'.");

    public abstract Expression ToFrame(Expression value, Expression heap);

    public abstract Expression FromWord(Expression word, Type target, Expression heap);

    private static LocalType Create(Type clr) {
        var underlying = Nullable.GetUnderlyingType(clr);
        if (underlying is not null)
            return new NullableLocal(clr, Of(underlying));
        if (clr == typeof(void))
            return NoneLocal.Instance;
        if (clr == typeof(bool))
            return new FlagLocal(clr);
        if (clr == typeof(float) || clr == typeof(double))
            return new IEEELocal(clr);
        if (IsInt32Family(clr))
            return new Int32Local(clr);
        if (clr.IsPrimitive || clr.IsEnum)
            return new Int64Local(clr);
        if (!clr.IsValueType)
            return new HandleLocal(clr);
        if (clr == typeof(DateTime) || clr == typeof(DateOnly)
            || clr == typeof(TimeOnly) || clr == typeof(DateTimeOffset))
            return new TemporalLocal(clr);
        return new StructLocal(clr);
    }

    /// <summary>Types whose arithmetic is a 32-bit operation, plus an enum with
    /// one of those underlying types. <c>uint</c> is not one of them: mixed with
    /// <c>int</c> it promotes to <c>long</c>.</summary>
    private static bool IsInt32Family(Type clr) {
        var underlying = clr.IsEnum ? Enum.GetUnderlyingType(clr) : clr;
        return underlying == typeof(int) || underlying == typeof(short)
            || underlying == typeof(ushort) || underlying == typeof(byte)
            || underlying == typeof(sbyte) || underlying == typeof(char);
    }

    /// <summary>
    /// The CLR type a word of <paramref name="clr"/> is computed at: a <c>long</c> for <c>nint</c> and a <c>ulong</c> for
    /// <c>nuint</c>, so a native integer has the signedness of its width; every other type is itself. Expression trees
    /// have no arithmetic, comparison or numeric conversion on IntPtr or UIntPtr, only the explicit conversions to and
    /// from that word.
    /// </summary>
    public static Type WordTypeOf(Type clr) =>
        clr == typeof(nint) ? typeof(long) : clr == typeof(nuint) ? typeof(ulong) : clr;

    /// <summary>A native-integer value, or its nullable, at its word type; any other value unchanged.</summary>
    public static Expression AsWordType(Expression value) {
        var underlying = Nullable.GetUnderlyingType(value.Type);
        var word = WordTypeOf(underlying ?? value.Type);
        if (word == (underlying ?? value.Type))
            return value;
        return Convert(value, underlying is null ? word : typeof(Nullable<>).MakeGenericType(word));
    }

    /// <summary>A scalar word brought to <paramref name="target"/>. A native integer converts through its word type.</summary>
    protected Expression Finish(Expression value, Type target) {
        if (value.Type == target)
            return value;
        if (target == typeof(bool))
            return NotEqual(RingCodec.ToWord(value), Constant(0L));
        value = AsWordType(value);
        var word = WordTypeOf(target);
        return word == target ? Convert(value, target) : Convert(value.Type == word ? value : Convert(value, word), target);
    }

    /// <summary>An inline integer wider than 32 bits, a <c>uint</c>, an enum with
    /// a 64-bit underlying type, <c>nint</c>, or <c>nuint</c>. The frame holds the
    /// number. <c>ulong</c> and <c>nuint</c> are bitcasts. The 32-bit family is
    /// <see cref="Int32Local"/>.</summary>
    internal sealed record Int64Local(Type Clr) : LocalType(Clr) {
        public override ValueRepresentationKind Kind => ValueRepresentationKind.StackScalar;

        public override Expression ToFrame(Expression value, Expression heap) {
            value = AsWordType(value);
            var word = WordTypeOf(Clr);
            if (word == typeof(ulong) || value.Type == typeof(ulong))
                return value.Type == typeof(long) ? value : Convert(value, typeof(long));
            if (value.Type == typeof(long))
                return value;
            if (value.Type != word && (word.IsPrimitive || word == typeof(char) || word.IsEnum))
                value = Convert(value, word);
            return Convert(value, typeof(long));
        }

        public override Expression FromWord(Expression word, Type target, Expression heap) =>
            Finish(Materialize(word), target);

        public override long ToRing(object value, VmManagedObjectHeap heap) => value switch {
            byte b => b,
            sbyte sb => sb,
            short s => s,
            ushort us => us,
            int i => i,
            uint ui => ui,
            long l => l,
            ulong ul => unchecked((long)ul),
            char c => c,
            nint p => p,
            nuint p => unchecked((long)p),
            Enum e => EnumToWord(e),
            _ => throw new VmCompileRejectedException(
                $"'{value.GetType()}' is not an inline word."),
        };

        private static long EnumToWord(Enum value) {
            var under = System.Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()));
            return under is ulong ul ? unchecked((long)ul) : System.Convert.ToInt64(under);
        }

        /// <summary>The word at <see cref="WordTypeOf"/>: <c>ulong</c> and <c>nuint</c> are the unsigned bitcast.</summary>
        private Expression Materialize(Expression word) {
            if (word.Type == Clr)
                return word;
            return Convert(RingCodec.ToWord(word), WordTypeOf(Clr));
        }
    }

    /// <summary>The 32-bit integer family: <c>int</c> and every integral type C#
    /// promotes to <c>int</c>, plus an enum with such an underlying type. The local
    /// is <c>int</c>. The frame holds the word. A store into a smaller member of
    /// the family narrows with the unchecked cast.</summary>
    internal sealed record Int32Local(Type Clr) : LocalType(Clr) {
        public override ValueRepresentationKind Kind => ValueRepresentationKind.StackScalar;

        public override Expression ToFrame(Expression value, Expression heap) {
            value = AsWordType(value);
            if (value.Type == typeof(ulong))
                return Convert(value, typeof(long));
            if (value.Type == typeof(long))
                return value;
            if (value.Type != Clr)
                value = Convert(value, Clr);
            return Convert(value, typeof(long));
        }

        public override Expression FromWord(Expression word, Type target, Expression heap) =>
            Finish(word.Type == Clr ? word : Convert(RingCodec.ToWord(word), Clr), target);

        public override long ToRing(object value, VmManagedObjectHeap heap) => value switch {
            byte b => b,
            sbyte sb => sb,
            short s => s,
            ushort us => us,
            int i => i,
            uint ui => ui,
            long l => l,
            ulong ul => unchecked((long)ul),
            char c => c,
            nint p => p,
            nuint p => unchecked((long)p),
            Enum e => EnumToWord(e),
            _ => throw new VmCompileRejectedException(
                $"'{value.GetType()}' is not an inline word."),
        };

        private static long EnumToWord(Enum value) {
            var under = System.Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()));
            return under is ulong ul ? unchecked((long)ul) : System.Convert.ToInt64(under);
        }
    }

    /// <summary><c>float</c> or <c>double</c>. The frame holds the IEEE bits.
    /// Both widths use a <c>double</c>'s bit pattern.</summary>
    internal sealed record IEEELocal(Type Clr) : LocalType(Clr) {
        public override ValueRepresentationKind Kind => ValueRepresentationKind.StackScalar;

        public override Expression ToFrame(Expression value, Expression heap) =>
            RingCodec.ToIeee(Convert(value, typeof(double)));

        public override long ToRing(object value, VmManagedObjectHeap heap) => value switch {
            float f => BitConverter.DoubleToInt64Bits(f),
            double d => BitConverter.DoubleToInt64Bits(d),
            _ => throw new VmCompileRejectedException(
                $"'{value.GetType()}' is not an IEEE value."),
        };

        public override Expression FromWord(Expression word, Type target, Expression heap) {
            Expression value = word.Type == Clr
                ? word
                : RingCodec.FromIeee(RingCodec.ToWord(word));
            if (Clr == typeof(float) && value.Type != typeof(float))
                value = Convert(value, typeof(float));
            return Finish(value, target);
        }
    }

    /// <summary><c>bool</c>. The frame holds 0 or 1.</summary>
    internal sealed record FlagLocal(Type Clr) : LocalType(Clr) {
        public override ValueRepresentationKind Kind => ValueRepresentationKind.StackScalar;

        public override Expression ToFrame(Expression value, Expression heap) =>
            value.Type == typeof(bool)
                ? Condition(value, Constant(1L), Constant(0L))
                : value;

        public override long ToRing(object value, VmManagedObjectHeap heap) =>
            value is bool flag
                ? flag ? 1L : 0L
                : throw new InvalidOperationException($"VM rejected: '{value.GetType()}' is not a Boolean.");

        public override Expression FromWord(Expression word, Type target, Expression heap) =>
            Finish(word.Type == typeof(bool) ? word : NotEqual(RingCodec.ToWord(word), Constant(0L)), target);
    }

    /// <summary>A heap handle: a reference type, or a value that does not fit in
    /// 64 bits. <see cref="TemporalLocal"/> and <see cref="StructLocal"/> are the
    /// value-type registrations and share this encoding.</summary>
    internal record HandleLocal(Type Clr) : LocalType(Clr) {
        public override ValueRepresentationKind Kind => ValueRepresentationKind.HeapRef;

        public override Expression ToFrame(Expression value, Expression heap) =>
            RingCodec.Box(Convert(value, typeof(object)), heap);

        public override long ToRing(object value, VmManagedObjectHeap heap) =>
            heap.Allocate(value);

        public override Expression FromWord(Expression word, Type target, Expression heap) {
            if (Nullable.GetUnderlyingType(target) is not null)
                return RingCodec.UnboxToNullable(word, target, heap);
            if (target == typeof(long)) {
                // Only a reference type is a handle; a boxed value type's word is not the value's long form.
                if (Clr.IsValueType)
                    throw new VmCompileRejectedException(
                        $"cannot read a '{Clr.Name}' handle as 'long'.");
                return RingCodec.ToWord(word);
            }
            if (word.Type != typeof(long))
                throw new VmCompileRejectedException(
                    $"cannot read a '{word.Type.Name}' slot as '{Clr.Name}'.");
            return Convert(RingCodec.DerefObject(heap, word), target);
        }
    }

    /// <summary>A temporal value. <c>DateTime</c> (<see cref="DateTime.ToBinary"/>,
    /// which keeps <see cref="DateTimeKind"/>), <c>DateOnly</c> (<see cref="DateOnly.DayNumber"/>),
    /// and <c>TimeOnly</c> (<see cref="TimeOnly.Ticks"/>) are one word.
    /// <c>DateTimeOffset</c> is 16 bytes and stays a heap handle.</summary>
    internal sealed record TemporalLocal(Type Clr) : HandleLocal(Clr) {
        private static readonly MethodInfo DateTimeToBinary =
            typeof(DateTime).GetMethod(nameof(DateTime.ToBinary), Type.EmptyTypes)!;
        private static readonly MethodInfo DateTimeFromBinary =
            typeof(DateTime).GetMethod(nameof(DateTime.FromBinary), [typeof(long)])!;
        private static readonly MethodInfo DateOnlyFromDayNumber =
            typeof(DateOnly).GetMethod(nameof(DateOnly.FromDayNumber), [typeof(int)])!;
        private static readonly ConstructorInfo TimeOnlyFromTicks =
            typeof(TimeOnly).GetConstructor([typeof(long)])!;

        /// <summary>True when the value is a single frame word, not a handle.</summary>
        public bool IsWord => Clr != typeof(DateTimeOffset);

        public override ValueRepresentationKind Kind =>
            IsWord ? ValueRepresentationKind.StackScalar : ValueRepresentationKind.HeapRef;

        public override Expression ToFrame(Expression value, Expression heap) {
            if (!IsWord)
                return base.ToFrame(value, heap);
            if (value.Type == typeof(long))
                return value;
            if (value.Type != Clr)
                value = Convert(value, Clr);
            if (Clr == typeof(DateTime))
                return Call(value, DateTimeToBinary);
            if (Clr == typeof(DateOnly))
                return Convert(Property(value, nameof(DateOnly.DayNumber)), typeof(long));
            return Property(value, nameof(TimeOnly.Ticks));
        }

        public override long ToRing(object value, VmManagedObjectHeap heap) {
            if (!IsWord)
                return base.ToRing(value, heap);
            return value switch {
                DateTime dateTime => dateTime.ToBinary(),
                DateOnly date => date.DayNumber,
                TimeOnly time => time.Ticks,
                _ => throw new VmCompileRejectedException(
                    $"'{value.GetType()}' is not a {Clr.Name}."),
            };
        }

        public override Expression FromWord(Expression word, Type target, Expression heap) {
            if (!IsWord)
                return base.FromWord(word, target, heap);
            if (word.Type == Clr)
                return Finish(word, target);
            var bits = RingCodec.ToWord(word);
            Expression value = Clr == typeof(DateTime)
                ? Call(DateTimeFromBinary, bits)
                : Clr == typeof(DateOnly)
                    ? Call(DateOnlyFromDayNumber, Convert(bits, typeof(int)))
                    : New(TimeOnlyFromTicks, bits);
            return Finish(value, target);
        }

        /// <summary>The CLR value of a frame word. A zero word is the default value.</summary>
        public object Read(long word) =>
            Clr == typeof(DateTime) ? DateTime.FromBinary(word)
            : Clr == typeof(DateOnly) ? DateOnly.FromDayNumber(checked((int)word))
            : new TimeOnly(word);
    }

    /// <summary>A value type that does not fit one word: <c>decimal</c>,
    /// <c>Guid</c>, <c>Int128</c>, <c>UInt128</c>, or any other non-temporal
    /// struct. The frame holds a heap handle.</summary>
    internal sealed record StructLocal(Type Clr) : HandleLocal(Clr);

    /// <summary>A <c>Nullable&lt;T&gt;</c> whose underlying value is <see cref="Inner"/>.
    /// The frame holds a handle, and 0 is absent.</summary>
    internal sealed record NullableLocal(Type Clr, LocalType Inner) : LocalType(Clr) {
        public override ValueRepresentationKind Kind => ValueRepresentationKind.HeapRef;

        public override Expression ToFrame(Expression value, Expression heap) {
            if (value.Type == typeof(long))
                return value;
            if (value.Type != Clr)
                value = Convert(value, Clr);
            return RingCodec.BoxNullable(value, heap);
        }

        public override long ToRing(object value, VmManagedObjectHeap heap) =>
            heap.Allocate(value);

        public override Expression FromWord(Expression word, Type target, Expression heap) {
            if (word.Type != Clr) {
                var present = RingCodec.UnboxToNullable(word, Clr, heap);
                return target == Clr ? present : Convert(present, target);
            }
            if (Nullable.GetUnderlyingType(target) is not null)
                return RingCodec.UnboxToNullable(word, target, heap);
            if (target == typeof(long))
                return RingCodec.ToWord(word);
            return Convert(RingCodec.DerefObject(heap, word), target);
        }
    }

    /// <summary><c>void</c> has no frame word.</summary>
    internal sealed record NoneLocal : LocalType {
        public static readonly NoneLocal Instance = new();

        private NoneLocal() : base(typeof(void)) { }

        public override ValueRepresentationKind Kind => ValueRepresentationKind.Void;

        public override long ToRing(object value, VmManagedObjectHeap heap) =>
            throw new VmCompileRejectedException("void has no frame word.");

        public override Expression ToFrame(Expression value, Expression heap) =>
            throw new VmCompileRejectedException("void has no frame word.");

        public override Expression FromWord(Expression word, Type target, Expression heap) =>
            throw new VmCompileRejectedException("void has no frame word.");
    }
}