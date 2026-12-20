using System.Linq.Expressions;
using System.Reflection;

using Poly.Interpretation.Analysis;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax.Analysis;

namespace Poly.Interpretation.Vm.Abi;

public static partial class AbiEmitter {
    private static readonly ConstructorInfo InvalidCastExceptionStringCtor =
        Ref.Constructor(() => new InvalidCastException(""));
    private static readonly MethodInfo SyntaxIsInstanceInfo =
        Ref.Method((Expression<Func<object?, AstTypeDefinition, bool>>)((value, target) => SyntaxRuntime.IsInstance(value, target)));
    private static readonly MethodInfo SyntaxTypeAsHandleInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, AstTypeDefinition, long>>)(
            (heap, handle, target) => SyntaxRuntime.TypeAsHandle(heap, handle, target)));
    private static readonly MethodInfo SyntaxCastHandleInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, AstTypeDefinition, long>>)(
            (heap, handle, target) => SyntaxRuntime.CastHandle(heap, handle, target)));
    private static readonly MethodInfo SyntaxTagInfo =
        Ref.Method((Expression<Func<object?, AstTypeDefinition, object?>>)((value, type) => TagSyntax(value, type)));
    private static readonly MethodInfo SyntaxHasTypeInfo =
        Ref.Method((Expression<Func<object?, bool>>)(value => SyntaxRuntime.HasRecordedType(value)));
    private static readonly MethodInfo SyntaxIsRuntimeTypeInfo =
        Ref.Method((Expression<Func<object?, AstTypeDefinition, bool>>)((value, type) => SyntaxRuntime.IsRuntimeType(value, type)));
    private static readonly MethodInfo SyntaxTagHandleInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, AstTypeDefinition, object?>>)(
            (heap, handle, type) => TagHandleSyntax(heap, handle, type)));

    private static object? TagHandleSyntax(VmManagedObjectHeap heap, long handle, AstTypeDefinition type) {
        SyntaxRuntime.TagHandle(heap, handle, type);
        return null;
    }

    private static object? TagSyntax(object? value, AstTypeDefinition type) {
        SyntaxRuntime.Tag(value, type);
        return value;
    }

    private static AstTypeDefinition? TargetSyntaxType(Node typeRef, Node typedNode, Context ctx) {
        var target = (ctx.Analysis?.GetResolvedType(typeRef) as AstTypeDefinition)
            ?? (ctx.Analysis?.GetResolvedType(typedNode) as AstTypeDefinition);
        if (target?.HasOpenTypeArguments == true)
            throw new VmCompileRejectedException(
                $"type test, cast or 'as' to generic type '{target.FullName}' with open type arguments is not supported on the VM.",
                at: typedNode);
        // A Syntax-declared enum is a lowered string-member family, not a bag class: keep
        // its cast/`is` on the existing CLR-type representation rule.
        return target?.Form == TypeDeclarationForm.Enum ? null : target;
    }

    /// <summary>Comparison as a bool Expression (no 0/1 long).</summary>
    private static Expression CompileCompareTest(
        Node left, Node right,
        Func<Expression, Expression, BinaryExpression> cf,
        Context ctx) {
        if ((cf == Equal || cf == NotEqual)
            && EmitUserDefinedEquality(left, right, cf == Equal ? OperatorKind.Equal : OperatorKind.NotEqual, ctx) is { } declared)
            return declared;
        var lv = ValueOf(left, ctx);
        var rv = ValueOf(right, ctx);
        bool eq = cf == Equal || cf == NotEqual;
        if (!eq && (IsNullConstant(left) || IsNullConstant(right)))
            throw new VmCompileRejectedException(
                "no ordering comparison with null.");
        if (Nullable.GetUnderlyingType(lv.Type) is not null
            || Nullable.GetUnderlyingType(rv.Type) is not null)
            return CompileNullableCompare(left, right, lv, rv, cf, eq, ctx);
        // A required value cannot be null. The answer is a constant, and the word
        // is not a handle: dereferencing it is how `x != null` came back false.
        if (eq && (IsNullConstant(left) || IsNullConstant(right))) {
            if (IsNullConstant(left) && IsNullConstant(right))
                return Constant(cf == Equal);
            var otherNode = IsNullConstant(left) ? right : left;
            var otherVal = IsNullConstant(left) ? rv : lv;
            var otherClr = ctx.ClrTypeOf(otherNode);
            if (otherClr is { IsValueType: true } && Nullable.GetUnderlyingType(otherClr) is null)
                return Block(otherVal, Constant(cf == NotEqual));
        }
        if (!eq && (IsBoolOperand(left, lv, ctx) || IsBoolOperand(right, rv, ctx)))
            throw new VmCompileRejectedException(
                "ordering comparison of 'Boolean' is not supported.");
        if (TryDecimalCompare(left, right, lv, rv, cf, ctx) is { } decimalCompare)
            return decimalCompare;
        if (eq && AreHeapValues(ctx, left, right)) {
            var lo = CompareObject(left, lv, ctx);
            var ro = CompareObject(right, rv, ctx);
            var ec = Call(ObjectEquals, lo, ro);
            return cf == Equal ? ec : Not(ec);
        }
        if (!eq && ctx.Analysis is not null
            && ctx.KindOf(left) == ValueRepresentationKind.HeapRef
            && ctx.KindOf(right) == ValueRepresentationKind.HeapRef) {
            // Relational comparison of heap-resident values (Guid, string, decimal):
            // compare the boxed values, not the raw handles.
            // Analysis-known HeapRef on BOTH operands only — unresolved bag reads
            // (Unknown) keep the scalar path.
            var lo = CompareObject(left, lv, ctx);
            var ro = CompareObject(right, rv, ctx);
            var cmp = Call(VmHeapCompare, lo, ro);
            return cf(cmp, Constant(0));
        }
        bool leftIeee = RingCodec.IsIeee(left, ctx.Analysis);
        bool rightIeee = RingCodec.IsIeee(right, ctx.Analysis);
        if (leftIeee || rightIeee) {
            var target = IeeeArithmeticType(
                leftIeee ? ctx.ClrTypeOf(left) : null,
                rightIeee ? ctx.ClrTypeOf(right) : null);
            return cf(
                RingCodec.FromFrame(lv, ctx.ClrTypeOf(left) ?? lv.Type, target, ctx.HeapLocal),
                RingCodec.FromFrame(rv, ctx.ClrTypeOf(right) ?? rv.Type, target, ctx.HeapLocal));
        }
        // A temporal word orders as the CLR value. ToBinary packs Kind into the
        // high bits, so a raw-word compare is not DateTime's own order.
        if (TemporalWord(ctx.ClrTypeOf(left)) || TemporalWord(ctx.ClrTypeOf(right)))
            return CompareTemporal(left, right, lv, rv, cf, eq, ctx);
        // C# promotes a ulong pair to ulong and a ulong/signed pair to a domain that
        // holds both. The word is a bitcast, so comparing the raw long would read
        // ulong.MaxValue as -1.
        var leftClr = UnderlyingOf(left, lv, ctx) ?? lv.Type;
        var rightClr = UnderlyingOf(right, rv, ctx) ?? rv.Type;
        if (SameEnumUnderlying(leftClr, rightClr) is { } enumUnderlying)
            leftClr = rightClr = enumUnderlying;
        if (leftClr == typeof(ulong) || rightClr == typeof(ulong)) {
            var target = IsUnsignedOrChar(leftClr) && IsUnsignedOrChar(rightClr)
                ? typeof(ulong)
                : typeof(decimal);
            return cf(
                RingCodec.FromFrame(lv, leftClr, target, ctx.HeapLocal),
                RingCodec.FromFrame(rv, rightClr, target, ctx.HeapLocal));
        }
        // The operands must compare at one width: `Expression.Equal(int, long)` has no
        // such overload. Two ints compare as ints; one long makes it a 64-bit compare.
        var width = lv.Type == rv.Type ? lv.Type
            : lv.Type == typeof(int) || rv.Type == typeof(int) ? typeof(long)
            : lv.Type;
        return cf(RingCodec.AsRepresentation(lv, width), RingCodec.AsRepresentation(rv, width));
    }

    /// <summary>A user-defined <c>==</c> / <c>!=</c> operator declared on a Syntax class
    /// (for example <c>DomainResult</c> / <c>DomainFailure</c>): run its static operator
    /// method body instead of comparing bag references. Only a Syntax-declared operator is
    /// taken here; CLR operators keep their existing comparison path.</summary>
    private static Expression? EmitUserDefinedEquality(
        Node left, Node right, OperatorKind kind, Context ctx) {
        if (ctx.Analysis is not { } analysis)
            return null;
        var leftDef = analysis.GetResolvedType(analysis.GetEffectiveNode(left));
        var rightDef = analysis.GetResolvedType(analysis.GetEffectiveNode(right));
        if (leftDef is null || rightDef is null)
            return null;
        var resolution = ctx.TypeSystem.Operator(kind, leftDef, rightDef);
        if (resolution?.Method is AstSynthesizedRecordMethod recordOperator
            && recordOperator.Kind is AstSynthesizedRecordMemberKind.EqualityOperator or AstSynthesizedRecordMemberKind.InequalityOperator) {
            return EmitRecordEqualityOperator(
                left, right, kind == OperatorKind.NotEqual, recordOperator.DeclaringTypeDefinition, ctx);
        }
        if (resolution?.Method is null || resolution.Method.DeclaringTypeDefinition is not AstTypeDefinition)
            return null;
        if (resolution.Method is not AstMethodDefinition method || !HasExecutableBody(method.DefinitionNode.Body))
            throw new VmCompileRejectedException(
                $"user-defined operator '{kind}' on '{leftDef.Name}' has no executable body.");
        var table = TryCompileAstCallable(
            method.DefinitionNode,
            method.DefinitionNode.Body!,
            method.DefinitionNode.Parameters ?? [],
            ctx,
            instanceSlot: false,
            rejection: out var rejection,
            closedOwner: ClosedMemberOwner(
                leftDef as AstTypeDefinition ?? ClosedOwnerForType(method.DeclaringTypeDefinition as AstTypeDefinition, ctx),
                method.DeclaringTypeDefinition as AstTypeDefinition));
        if (table is null)
            throw new VmCompileRejectedException(
                $"user-defined operator '{kind}' on '{leftDef.Name}' could not be compiled. {Reason(rejection)}");
        var seq = new List<Expression>();
        var parameters = method.DefinitionNode.Parameters ?? [];
        var argumentPlan = EmitAstArguments(
            new Constant(0L), [left, right], parameters, method.Parameters.ToArray(),
            $"operator '{kind}' on '{leftDef.Name}'", seq, ctx,
            method.DeclaringTypeDefinition as AstTypeDefinition);
        int resultSlot = ctx.AllocSlot();
        ctx.RingDepth = resultSlot + 1;
        seq.Add(Assign(ctx.RingVar(resultSlot), EmitCallFrame(
            ArrayIndex(Constant(table), Constant(0)), argumentPlan.Words, ctx)));
        return Block([.. seq, NotEqual(ctx.RingVar(resultSlot), Constant(0L))]);
    }

    /// <summary>Two operands of the same enum type compare as C# compares them: at the underlying
    /// integer type, with its width and signedness. Any other pair is not the enum rule.</summary>
    private static Type? SameEnumUnderlying(Type? left, Type? right) =>
        left is { IsEnum: true } && left == right ? Enum.GetUnderlyingType(left) : null;

    private static bool IsNullConstant(Node node) => node is Constant { Value: null };

    private static bool IsBoolOperand(Node node, Expression value, Context ctx) =>
        UnderlyingOf(node, value, ctx) == typeof(bool);

    /// <summary>Lifted comparison. Equality of <c>bool?</c> stays bool. Ordering of
    /// bool, and a pair C# has no operator for, fail closed.</summary>
    private static Expression CompileNullableCompare(
        Node left, Node right, Expression lv, Expression rv,
        Func<Expression, Expression, BinaryExpression> cf, bool eq, Context ctx) {
        var leftType = UnderlyingOf(left, lv, ctx);
        var rightType = UnderlyingOf(right, rv, ctx);
        if (leftType is null)
            leftType = rightType;
        if (rightType is null)
            rightType = leftType;
        if (leftType is null || rightType is null)
            throw new VmCompileRejectedException(
                "cannot resolve a nullable comparison.");
        if (SameEnumUnderlying(leftType, rightType) is { } enumUnderlying)
            leftType = rightType = enumUnderlying;
        Type promoted;
        if (leftType == typeof(bool) || rightType == typeof(bool)) {
            if (!eq || leftType != typeof(bool) || rightType != typeof(bool))
                throw RejectBinary(leftType, rightType);
            promoted = typeof(bool);
        }
        else if (leftType == typeof(ulong) || rightType == typeof(ulong)) {
            promoted = IsUnsignedOrChar(leftType) && IsUnsignedOrChar(rightType)
                ? typeof(ulong)
                : typeof(decimal);
        }
        else {
            promoted = BinaryNumericType(leftType, rightType, shift: false);
        }
        var nullable = typeof(Nullable<>).MakeGenericType(promoted);
        return cf(
            AsNullableOperand(left, lv, nullable, ctx),
            AsNullableOperand(right, rv, nullable, ctx));
    }

    /// <summary>A required <c>decimal</c> compared with an integral converts the
    /// integral. <c>decimal</c> against <c>float</c> or <c>double</c> runs in
    /// <c>double</c>, the conversion C# binary promotion picks; the decimal is
    /// converted, never the floating value. Same-type decimal stays on the heap
    /// path.</summary>
    private static Expression? TryDecimalCompare(
        Node left, Node right, Expression lv, Expression rv,
        Func<Expression, Expression, BinaryExpression> cf, Context ctx) {
        var leftType = UnderlyingOf(left, lv, ctx);
        var rightType = UnderlyingOf(right, rv, ctx);
        if (leftType != typeof(decimal) && rightType != typeof(decimal))
            return null;
        bool leftIeee = leftType is not null && RingCodec.IsIeee(leftType);
        bool rightIeee = rightType is not null && RingCodec.IsIeee(rightType);
        if (leftIeee || rightIeee) {
            Expression AsDouble(Node node, Expression value, Type? clr) {
                var actual = clr ?? value.Type;
                if (actual == typeof(decimal)) {
                    var dec = RingCodec.FromFrame(value, typeof(decimal), typeof(decimal), ctx.HeapLocal);
                    return Convert(dec, typeof(double));
                }
                return RingCodec.FromFrame(value, actual, typeof(double), ctx.HeapLocal);
            }
            return cf(AsDouble(left, lv, leftType), AsDouble(right, rv, rightType));
        }
        if (leftType == typeof(decimal) && rightType == typeof(decimal))
            return null;
        if (!ConvertsToDecimal(leftType) || !ConvertsToDecimal(rightType))
            return null;
        return cf(
            RingCodec.FromFrame(lv, leftType ?? lv.Type, typeof(decimal), ctx.HeapLocal),
            RingCodec.FromFrame(rv, rightType ?? rv.Type, typeof(decimal), ctx.HeapLocal));
    }

    /// <summary>Comparison as a ring value: the bool test the condition path already uses,
    /// materialised as 0/1. One body means the two forms cannot drift apart.</summary>
    private static Expression EmitComparisonValue(
        Node left, Node right,
        Func<Expression, Expression, BinaryExpression> cf,
        Context ctx) =>
        Condition(CompileCompareTest(left, right, cf, ctx), Constant(1L), Constant(0L));

    /// <summary>Comparison in ring form: the value form, spilled.</summary>
    private static Expression EmitComparison(
        Node left, Node right,
        Func<Expression, Expression, BinaryExpression> cf,
        Context ctx) =>
        SpillToRing(EmitComparisonValue(left, right, cf, ctx), ctx);

    // ── Ring-based expression helpers ──

    /// <summary>Binary arithmetic in ring form: the value form, spilled. Keeping
    /// one body means the IEEE and shift rules cannot drift between the two.</summary>
    private static Expression EmitBinaryArithmetic(
        Node left, Node right,
        Func<Expression, Expression, BinaryExpression> factory,
        Context ctx) =>
        SpillToRing(EmitBinaryArithmeticValue(left, right, factory, ctx), ctx);

    /// <summary>Converts a long value (heap handle or 0 for null) to an object
    /// reference suitable for comparison. Handle 0 maps to CLR null rather
    /// than being dereferenced via <c>Heap.UnsafeGet</c>.</summary>
    private static Expression HeapValueToObject(Expression handle, Context ctx) {
        var intHandle = Convert(handle, typeof(int));
        var deref = Call(ctx.HeapLocal,
            HeapUnsafeGet, intHandle);
        return Condition(Equal(handle, Constant(0L)),
            Constant(null, typeof(object)),
            deref);
    }

    /// <summary>One side of a heap comparison. A temporal word is the CLR value;
    /// a handle is still the heap object (0 is null).</summary>
    private static Expression CompareObject(Node node, Expression value, Context ctx) {
        var clr = ctx.ClrTypeOf(node);
        if (TemporalWord(clr))
            return Convert(LocalType.Decode(value, clr, clr!, ctx.HeapLocal), typeof(object));
        // A required value type lives in the heap, but handle 0 means the parameter
        // was never seeded, not a legitimate default. A reference type and a nullable
        // keep null as a value.
        if (clr is { IsValueType: true } && Nullable.GetUnderlyingType(clr) is null)
            return RequiredHeapValue(value, clr, ctx);
        return HeapValueToObject(value, ctx);
    }

    private static Expression RequiredHeapValue(Expression value, Type clr, Context ctx) =>
        Condition(
            Equal(value, Constant(0L)),
            Throw(New(InvalidOperationExceptionStringCtor,
                Constant($"VM: required {clr.Name} value is absent")), typeof(object)),
            HeapValueToObject(value, ctx));

    private static Expression CompareTemporal(
        Node left, Node right, Expression lv, Expression rv,
        Func<Expression, Expression, BinaryExpression> cf, bool eq, Context ctx) {
        var leftClr = ctx.ClrTypeOf(left);
        var rightClr = ctx.ClrTypeOf(right);
        var l = TemporalWord(leftClr)
            ? LocalType.Decode(lv, leftClr, leftClr!, ctx.HeapLocal)
            : lv;
        var r = TemporalWord(rightClr)
            ? LocalType.Decode(rv, rightClr, rightClr!, ctx.HeapLocal)
            : rv;
        if (l.Type == r.Type)
            return cf(l, r);
        var lo = Convert(l, typeof(object));
        var ro = Convert(r, typeof(object));
        if (!eq)
            return cf(Call(VmHeapCompare, lo, ro), Constant(0));
        var same = Call(ObjectEquals, lo, ro);
        return cf == Equal ? same : Not(same);
    }

    /// <summary>Check if both nodes likely produce heap reference values that
    /// should be compared by value rather than handle.</summary>
    private static bool AreHeapValues(Context ctx, Node left, Node right) {
        if (ctx.Analysis is not null) {
            var leftRep = ctx.KindOf(left);
            var rightRep = ctx.KindOf(right);
            if (leftRep == ValueRepresentationKind.HeapRef
                || rightRep == ValueRepresentationKind.HeapRef)
                return true;
            // Both representations known and neither is a heap ref (StackScalar) →
            // the comparison is scalar. Do NOT fall through to the Member heuristic:
            // a value-typed (e.g. long) member read produces a scalar, and treating it
            // as a heap handle reads garbage heap slots (broken `== 0` in quantifiers).
            if (leftRep != ValueRepresentationKind.Unknown
                && rightRep != ValueRepresentationKind.Unknown)
                return false;
        }
        if (left is Constant cl && cl.Value is string) return true;
        if (right is Constant cr && cr.Value is string) return true;
        if (left is Member) return true;
        if (right is Member) return true;
        return false;
    }

    /// <summary>Short-circuit AND: if left is false, skip right. Answers in the left
    /// operand's ring slot — an in-place shape, not a spill of a value form.</summary>
    private static Expression EmitLogicalAnd(And and, Context ctx) {
        var ring = ctx.OpenRing();
        var left = ctx.RingVar(ring.AddValue(TruthWord(and.LeftHandValue, CompileNode(and.LeftHandValue, ctx), ctx)));

        var right = TruthWord(and.RightHandValue, CompileNode(and.RightHandValue, ctx), ctx);

        var result = Assign(ctx.RingVar(ring.Base),
            ring.Then(
                Condition(
                    Equal(left, Constant(0L)),
                    Constant(0L),
                    right)));
        ctx.RingDepth = ring.Base + 1;
        return result;
    }

    /// <summary>Short-circuit OR: if left is true, skip right. Answers in the left
    /// operand's ring slot — an in-place shape, not a spill of a value form.</summary>
    private static Expression EmitLogicalOr(Or or, Context ctx) {
        var ring = ctx.OpenRing();
        var left = ctx.RingVar(ring.AddValue(TruthWord(or.LeftHandValue, CompileNode(or.LeftHandValue, ctx), ctx)));

        var right = TruthWord(or.RightHandValue, CompileNode(or.RightHandValue, ctx), ctx);

        var result = Assign(ctx.RingVar(ring.Base),
            ring.Then(
                Condition(
                    NotEqual(left, Constant(0L)),
                    Constant(1L),
                    right)));
        ctx.RingDepth = ring.Base + 1;
        return result;
    }

    /// <summary>A logical operand's code, then its truth as a 0/1 word. A <c>bool?</c> operand (its static type, however
    /// it arrives: a typed nullable local or a handle word) is true only when it holds true: the owner's reading of an
    /// optional Boolean condition, <c>X == true</c> (#862). Any other operand is its own word.</summary>
    private static Expression TruthWord(Node operand, Value compiled, Context ctx) {
        if (ctx.ClrTypeOf(operand) != typeof(bool?))
            return Block(compiled.Code, ctx.Word(compiled));
        Expression flag = compiled.Place?.Representation == typeof(bool?)
            ? compiled.Read
            : LocalType.Decode(ctx.Word(compiled), typeof(bool?), typeof(bool?), ctx.HeapLocal);
        return Block(compiled.Code,
            Condition(Equal(flag, Constant(true, typeof(bool?))), Constant(1L), Constant(0L)));
    }

    /// <summary>Logical NOT: 0→1, anything else→0, in the operand's own ring slot — an
    /// in-place shape, not a spill of a value form.</summary>
    private static Expression EmitNot(Not not, Context ctx) {
        var ring = ctx.OpenRing();
        var slot = ring.AddValue(CompileNode(not.Value, ctx));
        var result = Assign(slot.Read,
            Condition(Equal(slot.Read, Constant(0L)), Constant(1L), Constant(0L)));
        return ring.Then(result);
    }

    /// <summary>Unary minus: negate the operand in its own ring slot — an in-place shape,
    /// not a spill of a value form. A nullable operand is already the value, so negating
    /// the frame word would negate the handle.</summary>
    private static Expression EmitUnaryMinus(UnaryMinus unaryMinus, Context ctx) {
        var ring = ctx.OpenRing();
        var compiled = CompileNode(unaryMinus.Operand, ctx);
        if (NullableValue(compiled, ctx) is { } nullable)
            return SpillToRing(Negate(LocalType.AsWordType(nullable)), ctx);
        if (HeapUnary(unaryMinus.Operand, compiled, Negate, "-", ctx) is { } heap)
            return heap;
        var slot = ring.AddValue(compiled);
        Expression result;
        if (RingCodec.IsIeee(unaryMinus.Operand, ctx.Analysis)) {
            var dbl = RingCodec.FromIeee(slot.Read);
            result = Assign(slot.Read,
                RingCodec.ToIeee(Negate(dbl)));
        }
        else if (IntegerWidthOf(unaryMinus.Operand, ctx) == typeof(int)) {
            // C# negates a 32-bit-width operand at 32 bits, so -int.MinValue wraps.
            result = Assign(slot.Read, RingCodec.AsRepresentation(
                Negate(RingCodec.AsRepresentation(slot.Read, typeof(int))), slot.Read.Type));
        }
        else {
            result = Assign(slot.Read, Negate(slot.Read));
        }
        return ring.Then(result);
    }

    /// <summary>Bitwise NOT in the operand's own ring slot — an in-place shape, not a spill
    /// of a value form. A nullable operand uses the lifted operator. A <c>uint</c> is 32 bits
    /// wide, so its complement is the 32-bit one, zero-extended into the word.</summary>
    private static Expression EmitBitwiseNot(BitwiseNot n, Context ctx) {
        var ring = ctx.OpenRing();
        var compiled = CompileNode(n.Operand, ctx);
        if (NullableValue(compiled, ctx) is { } nullable)
            return SpillToRing(Not(LocalType.AsWordType(nullable)), ctx);
        if (HeapUnary(n.Operand, compiled, OnesComplement, "~", ctx) is { } heap)
            return heap;
        var slot = ring.AddValue(compiled);
        if (IntegerWidthOf(n.Operand, ctx) == typeof(uint))
            return ring.Then(Assign(slot.Read,
                RingCodec.ToFrame(Not(RingCodec.AsRepresentation(slot.Read, typeof(uint))), typeof(uint), ctx.HeapLocal)));
        return ring.Then(Assign(slot.Read, Not(slot.Read)));
    }

    /// <summary>A unary operator on a value-type operand held behind a handle: a struct wider than a word
    /// (<c>decimal</c>, <c>TimeSpan</c>, <c>Int128</c>, <c>BigInteger</c>) or a nullable that arrives as a word (a call
    /// or member result). The word is read as the operand's own type and that type's operator runs, so the handle is
    /// never the operand. A type with no such operator fails closed. Null when the operand is a word.</summary>
    private static Expression? HeapUnary(
        Node operand, Value compiled, Func<Expression, UnaryExpression> op, string symbol, Context ctx) {
        var clr = ctx.ClrTypeOf(operand);
        if (clr is not { IsValueType: true } || LocalType.Of(clr).Kind != ValueRepresentationKind.HeapRef)
            return null;
        var value = LocalType.AsWordType(LocalType.Decode(ctx.Word(compiled), clr, clr, ctx.HeapLocal));
        Expression result;
        try {
            result = op(value);
        }
        catch (InvalidOperationException) {
            throw new VmCompileRejectedException($"no unary '{symbol}' operator for '{clr.Name}'.");
        }
        return SpillToRing(Block(compiled.Code, result), ctx);
    }

    /// <summary>The operand's <c>Nullable&lt;T&gt;</c> value, or null when the slot is a word.</summary>
    private static Expression? NullableValue(Value compiled, Context ctx) =>
        compiled.Place?.Representation is { } rep && Nullable.GetUnderlyingType(rep) is not null
            ? Block(compiled.Code, compiled.Read)
            : null;

    /// <summary>PopCount via System.Numerics.BitOperations.PopCount, in the operand's own
    /// ring slot — an in-place shape, not a spill of a value form.</summary>
    private static Expression EmitPopCount(PopCount pc, Context ctx) {
        var ring = ctx.OpenRing();
        var slot = ring.AddValue(CompileNode(pc.Operand, ctx));
        var call = Call(null, BitOperationsPopCount,
            Convert(slot.Read, typeof(ulong)));
        return ring.Then(Assign(slot.Read, Convert(call, typeof(long))));
    }

    /// <summary>Member access via CLR reflection: resolve from analysis metadata
    /// and emit a property getter, field read, or method call.</summary>
    private static bool IsTypeNameReceiver(Node node, Context ctx) =>
        node is NamedTypeReference or TypeReference
        || (ctx.Analysis?.GetNodeReplacement(node) is { } replaced && replaced != node
            && IsTypeNameReceiver(replaced, ctx));

    private static Expression EmitMember(Member m, Context ctx) {
        var ring = ctx.OpenRing();
        var resolved = ctx.Analysis?.GetResolvedMember(m);

        // Type-name receiver (`DateTime.UtcNow`): the left side is a type, not a value.
        if (IsTypeNameReceiver(m.Value, ctx)) {
            if (resolved?.LifetimeModifier != LifetimeModifier.Static)
                throw new InvalidOperationException(
                    $"Member '{m.MemberName}' on a type name must resolve as a static member.");
            if (resolved is AstFieldDefinition storedField && IsStoredStaticField(storedField))
                return EmitStaticFieldRead(storedField, ctx, m);
            if (resolved is AstPropertyDefinition staticProperty) {
                if (!HasComputedGetter(staticProperty))
                    throw new VmCompileRejectedException(
                        $"static property '{staticProperty.Name}' has no executable getter body on the VM.");
                int propertySlot = ctx.AllocSlot();
                return EmitComputedPropertyRead(staticProperty, null, propertySlot, ctx, Empty());
            }
            int slot = ctx.AllocSlot();
            return EmitResolvedMember(resolved, null, slot, ctx, Empty());
        }

        var instanceSlot = ring.AddValue(CompileMemberReceiver(m.Value, ctx));

        if (resolved?.LifetimeModifier == LifetimeModifier.Static) {
            if (resolved is AstFieldDefinition storedField && IsStoredStaticField(storedField))
                return Block([.. ring.Steps, EmitStaticFieldRead(storedField, ctx, m)]);
            if (resolved is AstPropertyDefinition staticProperty) {
                if (!HasComputedGetter(staticProperty))
                    throw new VmCompileRejectedException(
                        $"static property '{staticProperty.Name}' has no executable getter body on the VM.");
                return Block([.. ring.Steps,
                    EmitComputedPropertyRead(staticProperty, null, ring.Base, ctx, Empty())]);
            }
            return EmitResolvedMember(resolved, null, ring.Base, ctx, Block(ring.Steps));
        }

        if (resolved is AstPropertyDefinition interfaceProperty
            && interfaceProperty.DeclaringTypeDefinition is AstTypeDefinition { Form: TypeDeclarationForm.Interface } interfaceType) {
            var interfaceReceiver = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(instanceSlot.Read, typeof(int)));
            var interfaceGuard = IfThen(
                Equal(interfaceReceiver, Constant(null, typeof(object))),
                Throw(New(InvalidOperationExceptionStringCtor,
                    Constant($"Member '{m.MemberName}' requires a non-null instance."))));
            var interfacePrelude = Block(ring.Steps.Count > 0 ? [.. ring.Steps, interfaceGuard] : [interfaceGuard]);
            return EmitInterfacePropertyRead(
                interfaceProperty, interfaceType, interfaceReceiver, instanceSlot.Read, ring.Base, ctx, interfacePrelude, m);
        }

        if (resolved is AstPropertyDefinition computedProperty && HasComputedGetter(computedProperty)) {
            var receiverObject = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(instanceSlot.Read, typeof(int)));
            var getterGuard = IfThen(
                Equal(receiverObject, Constant(null, typeof(object))),
                Throw(New(InvalidOperationExceptionStringCtor,
                    Constant($"Member '{m.MemberName}' requires a non-null instance."))));
            var prelude = Block([.. ring.Steps, getterGuard]);
            return EmitComputedPropertyRead(computedProperty, instanceSlot.Read, ring.Base, ctx, prelude);
        }

        if (resolved is not null) {
            var declaringTypeDef = resolved.DeclaringTypeDefinition;
            var declaringClr = declaringTypeDef is ClrTypeDefinition declaringDefinition
                ? declaringDefinition.RuntimeType
                : null;
            // A Nullable<T> receiver is a value, not a reference: an absent value still
            // has HasValue / GetValueOrDefault, so it is decoded, never null-guarded.
            var nullableReceiver = declaringClr is not null
                && Nullable.GetUnderlyingType(declaringClr) is not null;
            var inlineClr = declaringClr is not null
                && (RingCodec.IsInline(declaringClr) || nullableReceiver)
                ? declaringClr
                : null;

            Expression instanceObj;
            if (inlineClr is not null) {
                // A temporal word is not a boxed long. DateTime.Year needs the value.
                instanceObj = nullableReceiver
                    ? Convert(
                        LocalType.Of(inlineClr).FromWord(instanceSlot.Read, inlineClr, ctx.HeapLocal),
                        typeof(object))
                    : LocalType.Of(inlineClr) is LocalType.TemporalLocal { IsWord: true }
                        ? Convert(
                            LocalType.Decode(instanceSlot.Read, inlineClr, inlineClr, ctx.HeapLocal),
                            typeof(object))
                        : Convert(instanceSlot.Read, typeof(object));
            }
            else {
                instanceObj = Call(ctx.HeapLocal,
                    HeapUnsafeGet,
                    Convert(instanceSlot.Read, typeof(int)));
            }
            var prelude = nullableReceiver
                ? ring.Then(Empty())
                : ring.Then(
                    IfThen(
                        Equal(instanceObj, Constant(null, typeof(object))),
                        Throw(New(InvalidOperationExceptionStringCtor,
                            Constant($"Member '{m.MemberName}' requires a non-null instance.")))));
            return EmitResolvedMember(resolved, instanceObj, ring.Base, ctx, prelude);
        }

        throw new InvalidOperationException(
            $"Member '{m.MemberName}' is not resolved.");
    }

    /// <summary>A property read through a Syntax-declared interface dispatches on the
    /// bag's recorded runtime type to the implementing type's property: a computed getter
    /// runs its body, an auto-property reads its bag storage. A type that does not provide
    /// the property uses the interface's default implementation; a sealed interface member
    /// always runs its interface body. Diamond ambiguity fails closed.</summary>
    private static Expression EmitInterfacePropertyRead(
        AstPropertyDefinition interfaceProperty, AstTypeDefinition interfaceType,
        Expression instanceObj, Expression receiverWord, int resultSlot, Context ctx, Expression prelude, Node at) {
        if (interfaceProperty.Definition.IsSealed) {
            if (interfaceProperty.Definition.Getter?.Body is null)
                throw new VmCompileRejectedException(
                    $"sealed interface property '{interfaceType.Name}.{interfaceProperty.Name}' has no default getter body.");
            return EmitComputedPropertyRead(interfaceProperty, receiverWord, resultSlot, ctx, prelude);
        }

        var propertyReturn = interfaceProperty.MemberTypeDefinition.GetRuntimeType();
        var nullableProperty = propertyReturn is not null
            && Nullable.GetUnderlyingType(propertyReturn) is not null;
        var branches = new List<(AstTypeDefinition Type, AstPropertyDefinition? Concrete, AstTypeDefinition? DefaultInterface, AstPropertyDefinition? DefaultProperty)>();
        foreach (var source in ctx.Analysis?.TypeSystem.Sources ?? []) {
            if (source is not ITypeDefinitionNodeProvider provider)
                continue;
            foreach (var node in provider.GetTypeDefinitionNodes()) {
                if (provider.GetTypeDefinition(node) is not AstTypeDefinition declared)
                    continue;
                if (declared.Form is TypeDeclarationForm.Interface or TypeDeclarationForm.Enum)
                    continue;
                var candidate = ClosedInterfaceCandidate(declared, interfaceType);
                if (candidate is null)
                    continue;
                var concrete = FindConcreteProperty(candidate, interfaceProperty.Name, interfaceType);
                if (concrete is not null) {
                    branches.Add((candidate, concrete, null, null));
                    continue;
                }
                var defaults = DefaultInterfaceProperties(candidate, interfaceProperty, interfaceType);
                if (defaults.Count > 1)
                    throw new VmCompileRejectedException(
                        $"interface property implementation '{candidate.Name}.{interfaceProperty.Name}' is ambiguous: {defaults.Count} default implementations match.");
                if (defaults.Count == 1)
                    branches.Add((candidate, null, defaults[0].Interface, defaults[0].Property));
                else
                    branches.Add((candidate, null, null, null));
            }
        }
        if (branches.Count == 0 && interfaceType.IsClosedGeneric)
            throw new VmCompileRejectedException(
                $"interface property '{interfaceType.Name}.{interfaceProperty.Name}' has no closed Syntax implementation in this program.", at: at);
        branches.Sort((a, b) => InheritanceDepth(b.Type).CompareTo(InheritanceDepth(a.Type)));

        Expression noImplementation = Throw(
            New(InvalidOperationExceptionStringCtor,
                Constant($"Type '{interfaceType.FullName}' has no Syntax implementation of property '{interfaceProperty.Name}' for this instance.")),
            nullableProperty ? propertyReturn! : typeof(long));

        Expression dispatch = noImplementation;
        for (int i = branches.Count - 1; i >= 0; i--) {
            var (candidateType, concrete, defaultInterface, defaultProperty) = branches[i];
            Expression readWord;
            if (concrete is not null) {
                if (HasComputedGetter(concrete)) {
                    var getter = concrete.Definition.Getter!;
                    var table = TryCompileAstCallable(
                        getter, getter.Body!, [], ctx, instanceSlot: true, rejection: out var rejection,
                        closedOwner: ClosedMemberOwner(candidateType, concrete.DeclaringTypeDefinition as AstTypeDefinition));
                    if (table is null)
                        throw new VmCompileRejectedException(
                            $"interface property getter '{candidateType.Name}.{concrete.Name}' could not be compiled. {Reason(rejection)}");
                    readWord = EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), [receiverWord], ctx);
                    if (nullableProperty)
                        readWord = DecodeNullableHandle(readWord, propertyReturn!, ctx);
                }
                else {
                    var readExpr = BagKeyRead(
                        instanceObj, concrete.Name, concrete.MemberTypeDefinition,
                        concrete.Definition.DefaultValue);
                    readWord = ConvertMemberResult(readExpr, concrete, ctx);
                    if (nullableProperty && Nullable.GetUnderlyingType(readWord.Type) is null)
                        readWord = DecodeNullableHandle(readWord, propertyReturn!, ctx);
                }
            }
            else if (defaultProperty is not null) {
                var getter = defaultProperty.Definition.Getter!;
                var table = TryCompileAstCallable(
                    getter, getter.Body!, [], ctx, instanceSlot: true, rejection: out var rejection,
                    closedOwner: ClosedMemberOwner(
                        ClosedOwnerForType(defaultInterface ?? candidateType, ctx),
                        defaultProperty.DeclaringTypeDefinition as AstTypeDefinition));
                if (table is null)
                    throw new VmCompileRejectedException(
                        $"interface default property getter '{defaultInterface!.Name}.{defaultProperty.Name}' could not be compiled. {Reason(rejection)}");
                readWord = EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), [receiverWord], ctx);
                if (nullableProperty)
                    readWord = DecodeNullableHandle(readWord, propertyReturn!, ctx);
            }
            else {
                readWord = noImplementation;
            }
            dispatch = Condition(
                Call(RecordIsInstanceInfo, instanceObj, Constant(candidateType, typeof(AstTypeDefinition))),
                readWord,
                dispatch);
        }

        var allAutoProperties = branches.Count > 0
            && branches.All(branch => branch.Concrete is not null && !HasComputedGetter(branch.Concrete));
        Expression fallback;
        if (interfaceProperty.Definition.Getter?.Body is not null) {
            var getter = interfaceProperty.Definition.Getter;
            var table = TryCompileAstCallable(
                getter, getter.Body!, [], ctx, instanceSlot: true, rejection: out var rejection,
                closedOwner: ClosedMemberOwner(
                    interfaceType.IsClosedGeneric ? interfaceType : ClosedOwnerForType(interfaceType, ctx),
                    interfaceProperty.DeclaringTypeDefinition as AstTypeDefinition));
            if (table is null)
                throw new VmCompileRejectedException(
                    $"interface default property getter '{interfaceType.Name}.{interfaceProperty.Name}' could not be compiled. {Reason(rejection)}");
            fallback = EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), [receiverWord], ctx);
            if (nullableProperty)
                fallback = DecodeNullableHandle(fallback, propertyReturn!, ctx);
        }
        else if (allAutoProperties) {
            fallback = ConvertMemberResult(
                BagKeyRead(
                    instanceObj, interfaceProperty.Name, interfaceProperty.MemberTypeDefinition,
                    interfaceProperty.Definition.DefaultValue),
                interfaceProperty, ctx);
            if (nullableProperty && Nullable.GetUnderlyingType(fallback.Type) is null)
                fallback = DecodeNullableHandle(fallback, propertyReturn!, ctx);
        }
        else {
            fallback = Throw(
                New(InvalidOperationExceptionStringCtor,
                    Constant($"Interface property '{interfaceType.FullName}.{interfaceProperty.Name}' cannot be read from an untagged bag: its implementation is not an auto-property.")),
                nullableProperty ? propertyReturn! : typeof(long));
        }
        var dispatchExpr = Condition(
            Call(SyntaxHasTypeInfo, instanceObj),
            dispatch,
            fallback);
        if (nullableProperty)
            return Block(prelude, Assign(ctx.RingVar(resultSlot, propertyReturn!), dispatchExpr));
        return Block(prelude, Assign(ctx.RingVar(resultSlot), dispatchExpr));
    }

    private static AstPropertyDefinition? FindConcreteProperty(
        AstTypeDefinition type, string name, AstTypeDefinition contractInterface) {
        var start = InterfaceMappingStart(type, contractInterface);
        for (var current = start; current is not null; current = current.BaseType as AstTypeDefinition) {
            if (current.Form is TypeDeclarationForm.Interface or TypeDeclarationForm.Enum)
                break;
            var matches = current.Properties.OfType<AstPropertyDefinition>()
                .Where(candidate =>
                    ReferenceEquals(candidate.DeclaringTypeDefinition, current)
                    && !candidate.IsStatic
                    && candidate.AccessModifier == AccessModifier.Public
                    && candidate.Kind == MemberKind.Property
                    && string.Equals(candidate.Name, name, StringComparison.Ordinal)
                    && candidate.Parameters.Count() == 0)
                .ToArray();
            if (matches.Length > 1)
                throw new VmCompileRejectedException(
                    $"interface property implementation '{current.Name}.{name}' is ambiguous: {matches.Length} properties match.");
            if (matches.Length == 1)
                return matches[0];
        }
        return null;
    }

    private static List<(AstTypeDefinition Interface, AstPropertyDefinition Property)> DefaultInterfaceProperties(
        AstTypeDefinition concrete, AstPropertyDefinition contract, AstTypeDefinition contractInterface) {
        var result = new List<(AstTypeDefinition Interface, AstPropertyDefinition Property)>();
        foreach (var iface in ContractInterfaceClosure(contractInterface)) {
            foreach (var property in iface.Properties.OfType<AstPropertyDefinition>()) {
                if (!ReferenceEquals(property.DeclaringTypeDefinition, iface)
                    || property.IsStatic
                    || property.AccessModifier != AccessModifier.Public
                    || property.Kind != MemberKind.Property
                    || !string.Equals(property.Name, contract.Name, StringComparison.Ordinal)
                    || property.Parameters.Count() != 0)
                    continue;
                if (property.Definition.Getter?.Body is null)
                    continue;
                if (!result.Any(entry => ReferenceEquals(entry.Interface, iface)))
                    result.Add((iface, property));
            }
        }
        return result;
    }

    private static IEnumerable<AstTypeDefinition> InterfaceClosure(
        AstTypeDefinition concrete, AstTypeDefinition? contractInterface = null) {
        var seen = new HashSet<ITypeDefinition>();
        var list = new List<AstTypeDefinition>();
        void VisitType(ITypeDefinition type) {
            if (type is AstTypeDefinition ast) {
                foreach (var implemented in ast.Interfaces)
                    VisitInterface(implemented);
                if (ast.BaseType is AstTypeDefinition baseType && baseType.Form != TypeDeclarationForm.Interface)
                    VisitType(baseType);
            }
        }
        void VisitInterface(ITypeDefinition type) {
            if (type is not AstTypeDefinition ast || !seen.Add(ast))
                return;
            list.Add(ast);
            foreach (var parent in ast.Interfaces)
                VisitInterface(parent);
        }
        foreach (var implemented in concrete.Interfaces)
            VisitInterface(implemented);
        if (contractInterface is not null)
            VisitInterface(contractInterface);
        if (concrete.BaseType is AstTypeDefinition baseClass && baseClass.Form != TypeDeclarationForm.Interface)
            VisitType(baseClass);
        return list;
    }

    private static int InheritanceDepth(AstTypeDefinition type) {
        var depth = 0;
        for (var current = type.BaseType as AstTypeDefinition; current is not null; current = current.BaseType as AstTypeDefinition)
            depth++;
        return depth;
    }

    /// <summary>A nullable call result word is a heap handle (0 absent); decode it once
    /// into a typed <c>Nullable&lt;T&gt;</c> value.</summary>
    private static Expression DecodeNullableHandle(Expression word, Type nullable, Context ctx) {
        var handle = Variable(typeof(long), "_nullableResult");
        return Block([handle],
            Assign(handle, word),
            LocalType.Of(nullable).FromWord(handle, nullable, ctx.HeapLocal));
    }

    /// <summary>A computed getter body runs on the VM as its own frame, with the receiver
    /// handle at frame slot 0 when the property is instance. Its result is written at
    /// <paramref name="resultSlot"/>; a closed generic getter returning a value type is
    /// unboxed from the erased handle shape.</summary>
    private static Expression EmitComputedPropertyRead(
        AstPropertyDefinition property, Expression? receiverWord, int resultSlot, Context ctx, Expression prelude) {
        var getter = property.Definition.Getter
            ?? throw new VmCompileRejectedException($"property '{property.Name}' has no getter on the VM.");
        var body = getter.Body
            ?? throw new VmCompileRejectedException($"property '{property.Name}' has no executable getter body on the VM.");
        var table = TryCompileAstCallable(
            getter, body, [], ctx, instanceSlot: !property.IsStatic, rejection: out var rejection,
            closedOwner: ClosedOwnerForType(property.DeclaringTypeDefinition as AstTypeDefinition, ctx));
        if (table is null)
            throw new VmCompileRejectedException(
                $"property getter '{property.Name}' could not be compiled. {Reason(rejection)}");
        var inits = new List<Expression>();
        if (!property.IsStatic) {
            if (receiverWord is null)
                throw new VmCompileRejectedException($"instance property '{property.Name}' has no receiver.");
            inits.Add(receiverWord);
        }
        var steps = new List<Expression> {
            prelude,
            Assign(ctx.RingVar(resultSlot),
                EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), inits, ctx))
        };
        var returnClr = property.MemberTypeDefinition.GetRuntimeType();
        if (returnClr is not null && Nullable.GetUnderlyingType(returnClr) is not null) {
            var raw = ctx.RingVar(resultSlot);
            var typed = ctx.RingVar(resultSlot, returnClr);
            steps.Add(Assign(typed,
                LocalType.Of(returnClr).FromWord(raw, returnClr, ctx.HeapLocal)));
            steps.Add(typed);
        }
        else if (IsErasedGeneric(property.Definition.MemberType, property.DeclaringTypeDefinition as AstTypeDefinition)
            && returnClr is { IsValueType: true }) {
            var raw = ctx.RingVar(resultSlot);
            var boxed = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(raw, typeof(int)));
            var converted = Condition(
                Equal(Convert(boxed, typeof(object)), Constant(null, typeof(object))),
                Default(returnClr),
                Convert(boxed, returnClr));
            steps.Add(Assign(raw, RingCodec.ToFrame(converted, returnClr, ctx.HeapLocal)));
        }
        return Block(steps);
    }

    /// <summary>Emit the resolved member access expression and store the result
    /// on the ring. Read policy is the emitter's (<see cref="EmitMemberRead"/>):
    /// the member states what it is, the ABI owns how this VM reads it.</summary>
    private static Expression EmitResolvedMember(
        ITypeMember resolved,
        Expression? instanceObj,
        int resultSlot,
        Context ctx,
        Expression instanceExpr) {

        // The storage policy for the member's kind: a CLR field/property reads the
        // object, a modeled member reads its keyed bag.
        if (EmitMemberRead(resolved, instanceObj) is Expression readExpr) {
            return Block(instanceExpr, StoreOnRing(ctx, resultSlot,
                ConvertMemberResult(readExpr, resolved, ctx)));
        }

        // Parameterless method call (e.g. ToString, GetHashCode) — invoke via MethodInfo.
        // Methods don't have an EmitRead path; they need explicit invocation.
        if (resolved is ITypeMethod method) {
            var clrMethod = resolved as ClrMethod;
            var methodInfo = clrMethod?.MethodInfo;
            if (methodInfo is not null && methodInfo.GetParameters().Length == 0) {
                Expression? instanceForCall = instanceObj;
                if (instanceObj is not null && methodInfo.DeclaringType?.IsValueType == true) {
                    instanceForCall = Convert(instanceObj, methodInfo.DeclaringType);
                }
                Expression resultExpr = instanceForCall is not null
                    ? Call(instanceForCall, methodInfo)
                    : Call(null, methodInfo);
                return Block(instanceExpr, StoreOnRing(ctx, resultSlot,
                    ConvertMemberResult(resultExpr, resolved, ctx)));
            }
        }

        // Fallback: return instance
        return instanceExpr;
    }

    /// <summary>Convert a member access result to the ring. A <c>Nullable&lt;T&gt;</c>
    /// stays nullable: converting it through <c>FromClr</c> reads <c>.Value</c> and
    /// throws when the member is null.</summary>
    private static Expression ConvertMemberResult(Expression readCall, ITypeMember resolved, Context ctx) {
        var clrType = resolved.MemberTypeDefinition.GetRuntimeType();
        if (clrType is not null && Nullable.GetUnderlyingType(clrType) is not null)
            return NullableMemberRead(readCall, clrType);
        // A dictionary property arrives as object. Null is unset (the bag stores
        // null for a missing date). Unboxing that null is a raw NRE; the call
        // used to see a zero handle and name the property.
        if (clrType is not null
            && TemporalWord(clrType)
            && !readCall.Type.IsValueType)
            return TemporalMemberWord(readCall, clrType, resolved.Name, ctx);
        return RingCodec.ToFrame(readCall, clrType ?? readCall.Type, ctx.HeapLocal);
    }

    /// <summary>A temporal property read. A null bag value names the member;
    /// a boxed value becomes its word.</summary>
    private static Expression TemporalMemberWord(Expression read, Type clr, string name, Context ctx) {
        var box = Variable(typeof(object), "_temporal");
        var word = LocalType.Encode(Convert(box, clr), clr, ctx.HeapLocal);
        var ctor = typeof(ConstraintFailureException)
            .GetConstructor([typeof(string)]);
        if (ctor is null)
            throw new VmCompileRejectedException(
                "ConstraintFailureException(string) is missing.");
        return Block([box],
            Assign(box, read.Type == typeof(object) ? read : Convert(read, typeof(object))),
            Condition(
                Equal(box, Constant(null, typeof(object))),
                Throw(New(ctor, Constant($"'{name}' is not set")), typeof(long)),
                word));
    }

    private static Expression StoreOnRing(Context ctx, int resultSlot, Expression value) =>
        Assign(ctx.RingVar(resultSlot, RingCodec.SlotTypeOf(value.Type)), value);

    /// <summary>A nullable member as <c>Nullable&lt;T&gt;</c>. A CLR or dictionary read
    /// arrives as <c>object</c>: null is absent, and a boxed value unboxes. The read
    /// runs once.</summary>
    private static Expression NullableMemberRead(Expression read, Type nullable) {
        if (read.Type == nullable)
            return read;
        if (Nullable.GetUnderlyingType(read.Type) is not null)
            return Convert(read, nullable);
        if (read.Type != typeof(object))
            return Convert(read, nullable);
        var local = Variable(typeof(object), "_member");
        return Block([local],
            Assign(local, read),
            Condition(
                Equal(local, Constant(null, typeof(object))),
                Default(nullable),
                Convert(local, nullable)));
    }

    /// <summary>TypeIs: test the operand against the target type. A scalar operand is
    /// answered from its static type; a heap operand is tested against the target CLR
    /// type at runtime (so a null handle is false). An unresolvable target fails closed.</summary>
    private static Expression EmitTypeIs(TypeIs t, Context ctx) {
        if (TargetSyntaxType(t.TargetTypeReference, t, ctx) is { } syntaxTarget)
            return EmitSyntaxTypeIs(t, syntaxTarget, ctx);

        var ring = ctx.OpenRing();
        var resultSlot = ring.AddValue(CompileNode(t.Operand, ctx));

        // The reader folds `x is T` to a primitive or named reference,
        // and analysis resolves the TypeIs node itself to bool — so resolve the target from
        // the type reference, never from the node. An unresolvable target (an array or map
        // reference, an unknown name, `void`) fails closed instead of testing against bool.
        var targetType = ResolveClrType(t.TargetTypeReference, t.TargetTypeReference, ctx);
        if (targetType is null || targetType == typeof(void)) {
            throw new VmCompileRejectedException(
                $"cannot resolve the type in '{t}'.");
        }

        // A scalar operand's static type is a value type, so the test is a compile-time
        // answer (`1 is int` true, `1 is long` false — C# `is` tests the runtime type and
        // never widens). A heap operand is a handle (0 = null) tested at runtime, which
        // keeps `string s = null; s is string` false and resolves interfaces for free.
        switch (ctx.RepresentationOf(t.Operand).Kind) {
            case ValueRepresentationKind.StackScalar: {
                    var operandStatic = ctx.ClrTypeOf(t.Operand);
                    if (operandStatic is null) {
                        throw new VmCompileRejectedException(
                            $"cannot resolve the static type of '{t.Operand}' in '{t}'.");
                    }
                    var answer = Poly.AbstractSyntax.Nodes.TypeIs.StaticTypeIsMatch(operandStatic, targetType) ? 1L : 0L;
                    return ring.Then(Assign(resultSlot.Read, Constant(answer)));
                }
            case ValueRepresentationKind.HeapRef: {
                    var heapObj = Call(ctx.HeapLocal,
                        HeapUnsafeGet,
                        Convert(resultSlot.Read, typeof(int)));
                    var pattern = ctx.Analysis?.GetMetadata<TypeIsPatternMetadata>(t)?.Declaration;
                    if (pattern is not null && targetType.IsValueType) {
                        // C# binds a value-type declaration pattern to the unboxed value, not the
                        // boxed handle; the unbox runs only when the type test matched.
                        var matched = Condition(
                            Expression.TypeIs(heapObj, targetType),
                            Block(ctx.VariableWrite(pattern, Convert(heapObj, targetType)), Constant(1L)),
                            Constant(0L));
                        return ring.Then(Assign(resultSlot.Read, matched));
                    }
                    var result = Condition(Expression.TypeIs(heapObj, targetType), Constant(1L), Constant(0L));
                    if (pattern is not null) {
                        var bind = ctx.VariableWrite(pattern, resultSlot.Read);
                        return ring.Then(Block(bind, Assign(resultSlot.Read, result)));
                    }
                    return ring.Then(Assign(resultSlot.Read, result));
                }
            default:
                throw new VmCompileRejectedException(
                    $"cannot tell whether '{t.Operand}' is a scalar or a reference in '{t}'.");
        }
    }

    /// <summary><c>is T</c> against a Syntax-declared class or interface over a bag:
    /// the bag's recorded Syntax type answers through its declared base/interface lineage.
    /// A scalar operand is never a Syntax instance; an untagged bag fails closed at run time.</summary>
    private static Expression EmitSyntaxTypeIs(TypeIs t, AstTypeDefinition target, Context ctx) {
        var ring = ctx.OpenRing();
        var operandSlot = ring.Add(CompileNode(t.Operand, ctx));
        var outSlot = ctx.Reserve();
        ctx.RingDepth = outSlot.RingSlot + 1;
        var steps = new List<Expression>();
        var kind = ctx.RepresentationOf(t.Operand).Kind;
        if (kind is not (ValueRepresentationKind.HeapRef or ValueRepresentationKind.StackScalar))
            throw new VmCompileRejectedException(
                $"cannot tell whether '{t.Operand}' is a scalar or a reference in '{t}'.");
        Expression result = Constant(0L);
        if (kind == ValueRepresentationKind.HeapRef) {
            var handle = ctx.RingVar(operandSlot);
            var obj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(handle, typeof(int)));
            var test = Call(SyntaxIsInstanceInfo, obj, Constant(target, typeof(AstTypeDefinition)));
            if (ctx.Analysis?.GetMetadata<TypeIsPatternMetadata>(t)?.Declaration is { } pattern)
                steps.Add(ctx.VariableWrite(pattern, handle));
            result = Condition(test, Constant(1L), Constant(0L));
        }
        steps.Add(Assign(outSlot.Read, result));
        return ring.Then(Block(steps));
    }

    private static Type? ResolveClrType(Node? typeRef, Node typedNode, Context ctx) =>
        ctx.TryClrType(typedNode)
        ?? (typeRef is null ? null : ctx.TryClrType(typeRef));

    // Well-known awaitables run through these Ref-bound helpers. Their bodies
    // statically reference the BCL GetAwaiter/GetResult, so trimming keeps those
    // members and no provider reflection runs for the common shapes. Any other
    // structurally awaitable type falls back to EmitStructuralAwait (provider).
    private static readonly MethodInfo AwaitTaskVoidInfo =
        Ref.Method((Expression<Action<Task>>)(t => AwaitVoid(t)));
    private static readonly MethodInfo AwaitValueTaskVoidInfo =
        Ref.Method((Expression<Action<ValueTask>>)(t => AwaitVoid(t)));
    private static readonly MethodInfo AwaitTaskResultInfo =
        Ref.Method((Expression<Func<Task<object?>, object?>>)(t => AwaitResult(t)));
    private static readonly MethodInfo AwaitValueTaskResultInfo =
        Ref.Method((Expression<Func<ValueTask<object?>, object?>>)(t => AwaitResult(t)));

    private static void AwaitVoid(Task task) => task.GetAwaiter().GetResult();
    private static void AwaitVoid(ValueTask task) => task.GetAwaiter().GetResult();
    private static T AwaitResult<T>(Task<T> task) => task.GetAwaiter().GetResult();
    private static T AwaitResult<T>(ValueTask<T> task) => task.GetAwaiter().GetResult();

    /// <summary>Await: block on the operand and yield its result —
    /// <c>operand.GetAwaiter().GetResult()</c>, the same shape the LINQ checker emits.
    /// <c>Task</c> / <c>Task&lt;T&gt;</c> / <c>ValueTask</c> / <c>ValueTask&lt;T&gt;</c> run through the
    /// Ref-bound helpers; any other structurally awaitable type resolves
    /// <c>GetAwaiter</c> / <c>GetResult</c> through the type provider.</summary>
    private static Expression EmitAwait(Await await, Context ctx) {
        var operandType = ctx.Analysis?.GetResolvedType(await.Operand)?.GetRuntimeType();
        if (operandType is null)
            throw new VmCompileRejectedException(
                $"Await operand '{await.Operand}' has no resolved CLR type.");

        var ring = ctx.OpenRing();
        var slot = ring.AddValue(CompileNode(await.Operand, ctx));
        // A reference awaitable (Task) or a boxed struct awaitable (ValueTask, custom)
        // both arrive as a heap handle; deref then convert to the awaitable type.
        var operandObj = Convert(
            Call(ctx.HeapLocal, HeapUnsafeGet, Convert(slot.Read, typeof(int))),
            operandType);

        MethodInfo? helper = null;
        Type? resultType = null;
        if (operandType == typeof(Task)) {
            helper = AwaitTaskVoidInfo;
        }
        else if (operandType == typeof(ValueTask)) {
            helper = AwaitValueTaskVoidInfo;
        }
        else if (operandType.IsGenericType && operandType.GetGenericTypeDefinition() == typeof(Task<>)) {
            resultType = operandType.GetGenericArguments()[0];
            helper = AwaitTaskResultInfo.GetGenericMethodDefinition().MakeGenericMethod(resultType);
        }
        else if (operandType.IsGenericType && operandType.GetGenericTypeDefinition() == typeof(ValueTask<>)) {
            resultType = operandType.GetGenericArguments()[0];
            helper = AwaitValueTaskResultInfo.GetGenericMethodDefinition().MakeGenericMethod(resultType);
        }

        if (helper is null)
            return EmitStructuralAwait(await, operandObj, ring, slot, ctx);

        var call = Call(helper, operandObj);
        if (resultType is null) {
            return ring.Then(Block(call, Assign(slot.Read, Constant(0L))));
        }
        return ring.Then(Assign(slot.Read, RingCodec.ToFrame(call, resultType, ctx.HeapLocal)));
    }

    /// <summary>Await of an awaitable that is not one of the well-known BCL shapes.
    /// <c>GetResult</c> runs only after <c>IsCompleted</c>, blocking on
    /// <c>UnsafeOnCompleted</c> / <c>OnCompleted</c> when it is not.</summary>
    private static Expression EmitStructuralAwait(
        Await await, Expression operandObj, Context.RingRegion ring, Value slot, Context ctx) {
        var operandTypeDef = ctx.Analysis?.GetResolvedType(await.Operand)
            ?? throw new VmCompileRejectedException(
                $"Await operand '{await.Operand}' has no resolved type.");
        var binding = AwaitPattern.TryBind(operandTypeDef)
            ?? throw new VmCompileRejectedException(
                $"Await operand type '{operandTypeDef.FullName}' is not awaitable. "
                + "It needs a parameterless GetAwaiter(), and the awaiter needs IsCompleted, "
                + "OnCompleted(Action) or UnsafeOnCompleted(Action), and GetResult().");

        var result = AwaitPattern.CompileGetResult(operandObj, binding);
        if (binding.GetResult.ReturnType == typeof(void)) {
            return ring.Then(Block(result, Assign(slot.Read, Constant(0L))));
        }
        return ring.Then(
            Assign(slot.Read, RingCodec.ToFrame(result, binding.GetResult.ReturnType, ctx.HeapLocal)));
    }

    /// <summary><c>x as T</c> for a Syntax-declared T: the same handle when the
    /// bag's recorded Syntax type is assignable to T, otherwise the ABI null handle.</summary>
    private static Expression EmitSyntaxTypeAs(TypeAs t, AstTypeDefinition target, Context ctx) {
        var ring = ctx.OpenRing();
        int slot = ring.Add(CompileNode(t.Operand, ctx));
        var kind = ctx.RepresentationOf(t.Operand).Kind;
        if (kind == ValueRepresentationKind.StackScalar)
            return ring.Then(Assign(ctx.RingVar(slot), Constant(0L)));
        if (kind != ValueRepresentationKind.HeapRef)
            throw new VmCompileRejectedException(
                $"cannot tell whether '{t.Operand}' is a scalar or a reference in '{t}'.");
        return ring.Then(Assign(ctx.RingVar(slot),
            Call(SyntaxTypeAsHandleInfo, ctx.HeapLocal, ctx.RingVar(slot), Constant(target, typeof(AstTypeDefinition)))));
    }

    /// <summary><c>(T)x</c> for a Syntax-declared T: a non-null bag keeps its handle
    /// when its recorded Syntax type is assignable to T, otherwise the cast throws
    /// <see cref="InvalidCastException"/> at run time (as C# does).</summary>
    private static Expression EmitSyntaxTypeCast(TypeCast t, AstTypeDefinition target, Context ctx) {
        var ring = ctx.OpenRing();
        int slot = ring.Add(CompileNode(t.Operand, ctx));
        var kind = ctx.RepresentationOf(t.Operand).Kind;
        if (kind == ValueRepresentationKind.StackScalar)
            return ring.Then(Throw(
                New(InvalidCastExceptionStringCtor,
                    Constant($"Cannot convert a scalar to '{target.FullName}'.")),
                typeof(long)));
        if (kind != ValueRepresentationKind.HeapRef)
            throw new VmCompileRejectedException(
                $"cannot tell whether '{t.Operand}' is a scalar or a reference in '{t}'.");
        return ring.Then(Assign(ctx.RingVar(slot),
            Call(SyntaxCastHandleInfo, ctx.HeapLocal, ctx.RingVar(slot), Constant(target, typeof(AstTypeDefinition)))));
    }

    /// <summary>TypeAs: heap object assignable to T keeps the handle; otherwise ABI null.</summary>
    private static Expression EmitTypeAs(TypeAs t, Context ctx) {
        if (TargetSyntaxType(t.TargetTypeReference, t, ctx) is { } syntaxTarget)
            return EmitSyntaxTypeAs(t, syntaxTarget, ctx);
        var targetType = ResolveClrType(t.TargetTypeReference, t.TargetTypeReference, ctx)
            ?? throw new VmCompileRejectedException("TypeAs target type is unresolved.");
        if (targetType.IsValueType)
            throw new VmCompileRejectedException($"TypeAs target '{targetType}' is a value type.");
        var ring = ctx.OpenRing();
        var slot = ring.AddValue(CompileNode(t.Operand, ctx));
        return ring.Then(
            Assign(slot.Read,
                Call(null, TypeAsAbiInfo, ctx.HeapLocal, slot.Read, Constant(targetType, typeof(Type)))));
    }

    /// <summary>TypeCast after analysis rewrites: identity, reference downcast, or unbox.
    /// Numeric and operator conversions are <c>Invoke</c> replacements.</summary>
    private static Expression EmitTypeCast(TypeCast t, Context ctx) {
        if (TargetSyntaxType(t.TargetTypeReference, t, ctx) is { } syntaxTarget)
            return EmitSyntaxTypeCast(t, syntaxTarget, ctx);
        var targetType = ResolveClrType(t.TargetTypeReference, t, ctx)
            ?? throw new VmCompileRejectedException("TypeCast target type is unresolved.");
        Type? sourceType = ctx.ClrTypeOf(t.Operand);
        if (sourceType is null && t.Operand is Constant c && c.Value is not null)
            sourceType = c.Value.GetType();
        // `(T?)null` is absent. The operand's word is 0, and a bare 0 in a slot read at the
        // underlying type is a present zero, so the cast writes the nullable's own absent value.
        if (t.Operand is Constant { Value: null } && Nullable.GetUnderlyingType(targetType) is not null)
            return Assign(ctx.HoldRing(targetType), Default(targetType));
        if (sourceType is not null && sourceType == targetType) {
            var identity = ValueOf(t.Operand, ctx);
            if (identity.Type != targetType && targetType.IsValueType)
                identity = ConvertOperandTo(t.Operand, identity, targetType, ctx);
            return SpillToRing(identity, ctx);
        }
        // A lifted integer cast: an absent nullable source stays absent; a nullable
        // source to a non-nullable target reads Value (throwing InvalidOperationException
        // when absent); a non-nullable source to a nullable target lifts. Unchecked
        // narrowing wraps, checked narrowing throws.
        var sourceUnderlyingType = sourceType is null ? null : Nullable.GetUnderlyingType(sourceType);
        var targetUnderlyingType = Nullable.GetUnderlyingType(targetType);
        var sourceIntegral = sourceUnderlyingType ?? sourceType ?? targetType;
        var targetIntegral = targetUnderlyingType ?? targetType;
        if (sourceType is { } sourceClr
            && (sourceUnderlyingType is not null || targetUnderlyingType is not null)
            && !sourceIntegral.IsEnum && !targetIntegral.IsEnum
            && IsIntegralCast(LocalType.WordTypeOf(sourceIntegral))
            && IsIntegralCast(LocalType.WordTypeOf(targetIntegral))) {
            var sourceValue = sourceUnderlyingType is not null
                ? NullableSourceValue(t.Operand, sourceClr, ctx)
                : ScalarSourceValue(t.Operand, sourceIntegral, ctx);
            if (sourceUnderlyingType is not null && targetUnderlyingType is not null) {
                var wordTarget = typeof(Nullable<>).MakeGenericType(LocalType.WordTypeOf(targetIntegral));
                Expression lifted = t.IsChecked
                    ? ConvertChecked(sourceValue, wordTarget)
                    : Convert(sourceValue, wordTarget);
                return Assign(ctx.HoldRing(targetType),
                    wordTarget == targetType ? lifted : Convert(lifted, targetType));
            }
            if (sourceUnderlyingType is not null) {
                var sourceNullableType = Nullable.GetUnderlyingType(sourceValue.Type) is not null
                    ? sourceValue.Type
                    : sourceType;
                var sourceLocal = Variable(sourceNullableType, "_liftedCast");
                Expression converted = t.IsChecked
                    ? ConvertChecked(Property(sourceLocal, "Value"), targetIntegral)
                    : Convert(Property(sourceLocal, "Value"), targetIntegral);
                var resultSlot = ctx.Reserve();
                return Block([sourceLocal],
                    Assign(sourceLocal, Convert(sourceValue, sourceNullableType)),
                    Assign(resultSlot.Read,
                        LocalType.Encode(converted, targetType, ctx.HeapLocal)));
            }
            Expression underlying = t.IsChecked
                ? ConvertChecked(sourceValue, targetIntegral)
                : Convert(sourceValue, targetIntegral);
            return Assign(ctx.HoldRing(targetType), Convert(underlying, targetType));
        }
        var ring = ctx.OpenRing();
        var slot = ring.AddValue(CompileNode(t.Operand, ctx));
        if (sourceType is null)
            return Block(ring.Steps);
        var targetIsHandle = LocalType.Of(targetType).Kind == ValueRepresentationKind.HeapRef;
        var sourceIsWord = LocalType.Of(sourceType).Kind == ValueRepresentationKind.StackScalar;
        if (targetType.IsAssignableFrom(sourceType)) {
            // Boxing: a scalar word written where the type is a handle becomes a handle to the value. A nullable
            // target keeps the typed Nullable<T> ring local every nullable value uses.
            if (sourceIsWord && targetIsHandle) {
                var value = LocalType.Decode(slot.Read, sourceType, sourceType, ctx.HeapLocal);
                if (Nullable.GetUnderlyingType(targetType) is not null)
                    return ring.Then(Assign(ctx.HoldRing(targetType), Convert(value, targetType)));
                return ring.Then(Assign(slot.Read,
                    LocalType.Encode(Convert(value, typeof(object)), targetType, ctx.HeapLocal)));
            }
            return Block(ring.Steps);
        }
        // A reference-typed operand (object, a call result) cast to T? may hold null at run time.
        // The heap helper would throw for a value-type target, so a null handle is read here as the
        // nullable's own absent value, in a Nullable<T> ring local, never as the word 0.
        if (Nullable.GetUnderlyingType(targetType) is not null && !sourceType.IsValueType) {
            var nullable = ctx.HoldRing(targetType);
            return ring.Then(Assign(nullable,
                Convert(Call(null, CastToNullableAbiInfo, ctx.HeapLocal, slot.Read,
                    Constant(targetType, typeof(Type))), targetType)));
        }
        // An unchecked integer cast wraps, the way `(short)32768` is -32768.
        // Convert.ToInt16 throws, so this is not that call. A reference cast
        // stays on the heap helper below. A native integer converts at its word type
        // (LocalType.WordTypeOf), beside any numeric type.
        var (sourceWord, targetWord) = (LocalType.WordTypeOf(sourceType), LocalType.WordTypeOf(targetType));
        if ((IsIntegralCast(sourceWord) && IsIntegralCast(targetWord))
            || ((sourceWord != sourceType || targetWord != targetType) && IsNumericCast(sourceWord) && IsNumericCast(targetWord))) {
            var asSource = LocalType.Decode(slot.Read, sourceType, sourceWord, ctx.HeapLocal);
            Expression converted = t.IsChecked
                ? ConvertChecked(asSource, targetWord)
                : Convert(asSource, targetWord);
            return ring.Then(Assign(
                slot.Read,
                LocalType.Encode(converted, targetType, ctx.HeapLocal)));
        }
        var checkedHandle = Call(null, CastAbiInfo, ctx.HeapLocal, slot.Read, Constant(targetType, typeof(Type)));
        // Unboxing: a handle cast to a scalar type is the value it holds, written as that type's word.
        if (!sourceType.IsValueType && !targetIsHandle)
            return ring.Then(Assign(slot.Read, LocalType.Encode(
                Convert(RingCodec.DerefObject(ctx.HeapLocal, checkedHandle), targetType), targetType, ctx.HeapLocal)));
        return ring.Then(Assign(slot.Read, checkedHandle));
    }

    /// <summary>A node's emitted value as its analysis CLR type: a word is decoded by
    /// the representation analysis named, and a typed value converts to it.</summary>
    private static Expression AsAnalysisValue(Node node, Expression value, Context ctx) {
        var clr = AnalysisClrOf(node, ctx);
        if (clr is null || value.Type == clr)
            return value;
        if (Nullable.GetUnderlyingType(clr) is { } underlying) {
            if (Nullable.GetUnderlyingType(value.Type) is not null)
                return Convert(value, clr);
            if (value.Type == typeof(long) && clr != typeof(long))
                return LocalType.Of(clr).FromWord(value, clr, ctx.HeapLocal);
            if (value.Type == underlying)
                return Convert(value, clr);
            if (IsNumericCast(value.Type) && IsNumericCast(underlying))
                return Convert(Convert(value, underlying), clr);
            return Convert(value, clr);
        }
        if (value.Type == typeof(long) && clr != typeof(long))
            return LocalType.Of(clr).FromWord(value, clr, ctx.HeapLocal);
        if (Nullable.GetUnderlyingType(value.Type) is { } lifted)
            return lifted == clr ? Property(value, "Value")
                : !clr.IsValueType ? Convert(value, clr)
                : Convert(Property(value, "Value"), clr);
        return Convert(value, clr);
    }

    /// <summary>A node's emitted value converted to <paramref name="target"/> using the
    /// node's analysis type as the source, never its expression tree type.</summary>
    private static Expression ConvertOperandTo(Node node, Expression value, Type target, Context ctx) {
        if (node is Constant { Value: null })
            return Default(target);
        if (value.Type == target)
            return value;
        var source = AsAnalysisValue(node, value, ctx);
        if (source.Type == target)
            return source;
        if (Nullable.GetUnderlyingType(target) is { } targetUnderlying) {
            if (Nullable.GetUnderlyingType(source.Type) is not null)
                return Convert(source, target);
            var scalar = ConvertScalar(source, targetUnderlying);
            return Convert(scalar, target);
        }
        if (Nullable.GetUnderlyingType(source.Type) is not null) {
            var inner = Property(source, "Value");
            return ConvertScalar(inner, target);
        }
        return ConvertScalar(source, target);
    }

    private static Expression ConvertScalar(Expression value, Type target) {
        if (value.Type == target)
            return value;
        return Convert(value, target);
    }

    /// <summary>A nullable source expression at its typed Nullable value: a typed
    /// nullable expression is used directly; a handle word is decoded.</summary>
    private static Expression NullableSourceValue(Node operand, Type sourceType, Context ctx) {
        var raw = ValueOf(operand, ctx);
        if (raw.Type == sourceType || Nullable.GetUnderlyingType(raw.Type) is not null)
            return raw;
        if (Nullable.GetUnderlyingType(sourceType) is { } underlying && raw.Type == underlying)
            return Convert(raw, sourceType);
        return LocalType.Of(sourceType).FromWord(raw, sourceType, ctx.HeapLocal);
    }

    /// <summary>A non-nullable scalar source at its own integral type.</summary>
    private static Expression ScalarSourceValue(Node operand, Type sourceType, Context ctx) {
        var raw = ValueOf(operand, ctx);
        if (raw.Type == sourceType)
            return raw;
        return LocalType.Of(sourceType).FromWord(raw, sourceType, ctx.HeapLocal);
    }

    /// <summary>An integer width or an enum. The unchecked cast between two of
    /// these is a wrap, not a heap cast.</summary>
    private static bool IsIntegralCast(Type type) =>
        type == typeof(byte) || type == typeof(sbyte) || type == typeof(short)
        || type == typeof(ushort) || type == typeof(int) || type == typeof(uint)
        || type == typeof(long) || type == typeof(ulong) || type == typeof(char)
        || type.IsEnum;

    private static bool IsNumericCast(Type type) =>
        (IsIntegralCast(type) && !type.IsEnum) || type == typeof(float) || type == typeof(double) || type == typeof(decimal);

    /// <summary>Default of the resolved type (0 / false / ABI null / heap default struct).</summary>
    private static Expression EmitDefault(Default d, Context ctx) {
        var target = ResolveClrType(d.TargetType, d, ctx);
        var slot = ctx.Reserve(target == typeof(double) || target == typeof(float) ? target : null);
        if (target == typeof(double) || target == typeof(float))
            return Assign(ctx.RingVar(slot.RingSlot, target), Default(target));
        if (target is null || (target.IsValueType && RingCodec.IsInline(target))
            || target == typeof(bool)
            || !target.IsValueType)
            return Assign(slot.Read, Constant(0L));
        var instance = Activator.CreateInstance(target);
        return Assign(slot.Read,
            Convert(Call(ctx.HeapLocal, HeapAllocate,
                Convert(Constant(instance, typeof(object)), typeof(object))), typeof(long)));
    }

    private static Expression EmitTypeOf(TypeOf t, Context ctx) {
        var runtime = ResolveClrType(t.Type, t.Type, ctx)
            ?? throw new VmCompileRejectedException("TypeOf type is unresolved.");
        // The Type is known here, so its heap entry is seeded once per program (Build) and this
        // arm is a local read. Allocating inline made a typeof in a loop one heap entry per
        // iteration, and nothing recycles a type object.
        var slot = ctx.Reserve();
        return Assign(slot.Read, ctx.TypeHandleLocal(runtime));
    }

    /// <summary>StridedSetBits: bit-level strided set (handle, start, step, limit).</summary>
    private static Expression EmitStridedSetBits(StridedSetBits ssb, Context ctx) {
        var ring = ctx.OpenRing();
        // A promoted receiver is the cached CLR local itself: the loop reads and writes it
        // directly, so neither the read nor the write re-derefs the heap.
        ParameterExpression? cachedArray = null;
        bool cached = ssb.Array is Variable receiver
            && ctx.TryArrayCache(receiver, out cachedArray)
            && cachedArray!.Type == typeof(long[]);
        Value? arrSlot = cached ? null : ring.AddValue(CompileNode(ssb.Array, ctx));
        var startSlot = ring.AddValue(CompileNode(ssb.StartValue, ctx));
        var stepSlot = ring.AddValue(CompileNode(ssb.Step, ctx));
        var limitSlot = ring.AddValue(CompileNode(ssb.Limit, ctx));

        // ABI-level strided set: the promoted local, or the heap array cast to long[].
        var arrObj = cached ? cachedArray! : RingCodec.LongArray(ctx.HeapLocal, arrSlot!.Value.Read);
        var j = Variable(typeof(long), "_bits_j");
        var loopStart = Label("_stride_loop");
        var loopEnd = Label("_stride_done");
        var loopBody = Block(
            Assign(ArrayAccess(arrObj, Convert(RightShift(j, Constant(6)), typeof(int))),
                Or(ArrayAccess(arrObj, Convert(RightShift(j, Constant(6)), typeof(int))),
                    LeftShift(Constant(1L), Convert(And(j, Constant(63L)), typeof(int))))),
            Assign(j, Add(j, stepSlot.Read)), // j += step
            IfThen(GreaterThan(j, limitSlot.Read), Goto(loopEnd)),
            Goto(loopStart)
        );
        var result = Block(
            [j],
            Assign(j, startSlot.Read), // j = start
            Label(loopStart),
            loopBody,
            Label(loopEnd)
        );
        return ring.Then(result);
    }

    /// <summary>Variable reference: reads whatever storage the binding resolves
    /// to — a frame slot, a register, or a capture cell — and leaves the value
    /// on the ring for expression chaining. An IEEE register holds the value itself, so
    /// the read is a copy; a word-backed storage (frame slot, capture cell) converts once
    /// here, at the storage boundary, instead of once per use inside the expression that
    /// follows.</summary>
    private static Expression EmitVariable(Variable v, Context ctx) {
        if (ctx.Resolve(v) is null)
            throw new VmCompileRejectedException(
                $"variable '{v.Name}' is not declared in any scope.");
        int slot = ctx.AllocSlot();
        var slotType = ctx.SlotTypeOf(v);
        return Assign(ctx.RingVar(slot, slotType), ctx.VariableReadAs(v, slotType));
    }
}