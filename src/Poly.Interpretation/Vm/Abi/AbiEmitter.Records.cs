using System.Linq.Expressions;
using System.Reflection;
using System.Text;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Vm;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;

namespace Poly.Interpretation.Vm.Abi;

public static partial class AbiEmitter {
    private static readonly ConstructorInfo StringBuilderCtor = Ref.Constructor(() => new StringBuilder());
    private static readonly ConstructorInfo NullReferenceExceptionCtor = Ref.Constructor(() => new NullReferenceException());
    private static readonly MethodInfo StringBuilderAppendString =
        Ref.Method((Expression<Func<StringBuilder, string, StringBuilder>>)((sb, s) => sb.Append(s)));
    private static readonly MethodInfo StringBuilderAppendObject =
        Ref.Method((Expression<Func<StringBuilder, object?, StringBuilder>>)((sb, o) => sb.Append(o)));
    private static readonly MethodInfo StringBuilderToString =
        Ref.Method((Expression<Func<StringBuilder, string>>)(sb => sb.ToString()));

    private static readonly MethodInfo RecordRejectObjectDispatchInfo =
        Ref.Method((Expression<Action<object?, string>>)(
            (value, member) => RecordRuntime.RejectObjectTypedRecordDispatch(value, member)));
    private static readonly MethodInfo RecordEqualsObjectInfo =
        Ref.Method((Expression<Func<object?, object?, AstTypeDefinition, bool>>)(
            (left, right, type) => RecordRuntime.EqualsObject(left, right, type)));
    private static readonly MethodInfo RecordGetHashCodeInfo =
        Ref.Method((Expression<Func<object?, AstTypeDefinition, int>>)(
            (value, type) => RecordRuntime.GetHashCode(value, type)));
    private static readonly MethodInfo RecordCloneInfo =
        Ref.Method((Expression<Func<object?, AstTypeDefinition, object?>>)(
            (value, type) => RecordRuntime.CloneRecord(value, type)));
    private static readonly MethodInfo RecordSetMemberInfo =
        Ref.Method((Expression<Func<object, string, object?, object?>>)(
            (instance, name, value) => SetRecordMember(instance, name, value)));
    private static readonly MethodInfo RecordReadMemberInfo =
        Ref.Method((Expression<Func<object?, string, object?>>)(
            (instance, name) => RecordRuntime.ReadMember(instance, name)));
    private static readonly MethodInfo RecordAppendValueInfo =
        Ref.Method((Expression<Func<StringBuilder, object?, StringBuilder>>)(
            (sb, value) => AppendRecordValue(sb, value)));
    private static readonly MethodInfo RecordDisplayValueInfo =
        Ref.Method((Expression<Func<object?, object?>>)(value => RecordRuntime.DisplayValue(value)));
    private static readonly MethodInfo RecordIsInstanceInfo =
        Ref.Method((Expression<Func<object?, AstTypeDefinition, bool>>)(
            (value, type) => RecordRuntime.IsInstanceOf(value, type)));

    private static object? SetRecordMember(object instance, string name, object? value) {
        RecordRuntime.SetMember(instance, name, value);
        return null;
    }

    private static StringBuilder AppendRecordValue(StringBuilder sb, object? value) {
        RecordRuntime.AppendValue(sb, value);
        return sb;
    }

    private static Expression RecordNullGuard(Expression obj) =>
        IfThen(
            Equal(obj, Constant(null, typeof(object))),
            Throw(New(InvalidOperationExceptionStringCtor,
                Constant("Member requires a non-null record instance."))));

    /// <summary>Reads a compiled frame word as the CLR object it denotes for a record operation.</summary>
    private static Expression RecordWordToObject(Node node, Expression word, Context ctx) {
        if (node is Constant { Value: null })
            return Constant(null, typeof(object));
        var (kind, clr) = ctx.RepresentationOf(node);
        if (kind == ValueRepresentationKind.StackScalar && clr is not null) {
            var decoded = LocalType.Decode(word, clr, clr, ctx.HeapLocal);
            return Convert(decoded, typeof(object));
        }
        return Call(ctx.HeapLocal, HeapUnsafeGet, Convert(word, typeof(int)));
    }

    /// <summary>Reads a compiled frame word of a member's declared type as the CLR object the bag stores.</summary>
    private static Expression RecordFrameWordValue(Node? node, Expression word, Type? declared, Context ctx) {
        if (node is Constant { Value: null })
            return Constant(null, typeof(object));
        Type? clr = declared;
        if (clr is null && node is not null)
            clr = ctx.ClrTypeOf(node);
        if (clr is null) {
            if (node is not null)
                return RecordWordToObject(node, word, ctx);
            return Call(ctx.HeapLocal, HeapUnsafeGet, Convert(word, typeof(int)));
        }
        if (Nullable.GetUnderlyingType(clr) is not null)
            return Convert(Call(ctx.HeapLocal, HeapUnsafeGet, Convert(word, typeof(int))), typeof(object));
        if (clr.IsValueType && RingCodec.IsInline(clr)) {
            if (clr == typeof(bool))
                return Condition(Equal(word, Constant(0L)),
                    Constant(false, typeof(object)), Constant(true, typeof(object)));
            return Convert(LocalType.Decode(word, clr, clr, ctx.HeapLocal), typeof(object));
        }
        return Call(ctx.HeapLocal, HeapUnsafeGet, Convert(word, typeof(int)));
    }

    /// <summary>An argument value compiled to the CLR object a record operation consumes.</summary>
    private static Expression RecordArgumentObject(Node argument, Expression word, Context ctx) =>
        RecordWordToObject(argument, word, ctx);

    /// <summary>Emit <c>with</c>: clone the receiver's bag (or run its user copy constructor) and set the named init/set members.</summary>
    private static Expression EmitWith(WithExpression expression, Context ctx) {
        var seq = new List<Expression>();
        var receiverRing = ctx.OpenRing();
        var receiverSlot = receiverRing.AddValue(CompileNode(expression.Target, ctx));
        seq.AddRange(receiverRing.Steps);
        var receiverObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(receiverSlot.Read, typeof(int)));
        seq.Add(IfThen(
            Equal(receiverObj, Constant(null, typeof(object))),
            Throw(New(NullReferenceExceptionCtor))));

        var targetType = ctx.Analysis?.GetResolvedType(expression) as AstTypeDefinition
            ?? ctx.Analysis?.GetResolvedType(expression.Target) as AstTypeDefinition
            ?? throw new VmCompileRejectedException("with expression target is not a record type.");
        var metadata = ctx.Analysis?.GetMetadata<WithExpressionMembersMetadata>(expression);

        int resultSlot = ctx.AllocSlot();
        ctx.RingDepth = resultSlot + 1;

        var copyConstructor = FindUserCopyConstructor(targetType);
        if (copyConstructor is not null) {
            var dict = New(AstDictionaryCtor, Constant(StringComparer.Ordinal));
            var handle = Call(ctx.HeapLocal, HeapAllocate, Convert(dict, typeof(object)));
            seq.Add(Assign(ctx.RingVar(resultSlot), Convert(handle, typeof(long))));
            seq.Add(Call(null, SyntaxTagHandleInfo, ctx.HeapLocal, ctx.RingVar(resultSlot),
                Constant(targetType, typeof(AstTypeDefinition))));
            if (HasExecutableBody(copyConstructor.Definition.Body)) {
                var table = TryCompileAstCallable(
                    copyConstructor.Definition, copyConstructor.Definition.Body!,
                    copyConstructor.Definition.Parameters ?? [], ctx, instanceSlot: true,
                    rejection: out var rejection)
                    ?? throw new VmCompileRejectedException(
                        $"record copy constructor could not be compiled. {Reason(rejection)}");
                var ignored = Variable(typeof(long), "_astCopyCtor");
                seq.Add(Assign(ignored, EmitCallFrame(
                    ArrayIndex(Constant(table), Constant(0)),
                    [ctx.RingVar(resultSlot), receiverSlot.Read], ctx)));
            }
        }
        else {
            seq.Add(Assign(ctx.RingVar(resultSlot), Convert(
                Call(ctx.HeapLocal, HeapAllocate,
                    Call(RecordCloneInfo, receiverObj, Constant(targetType, typeof(AstTypeDefinition)))),
                typeof(long))));
        }

        var cloneWord = ctx.RingVar(resultSlot);
        for (int i = 0; i < expression.Assignments.Count; i++) {
            var assignment = expression.Assignments[i];
            var member = metadata?.Members.TryGetValue(assignment.Name, out var resolved) == true
                ? resolved
                : ResolveWithMember(targetType, assignment.Name);
            var valueRing = ctx.OpenRing();
            var valueSlot = valueRing.AddValue(CompileNode(assignment.Value, ctx));
            seq.AddRange(valueRing.Steps);
            var memberClr = member?.MemberTypeDefinition.GetRuntimeType();
            var valueObj = RecordFrameWordValue(assignment.Value, valueSlot.Read, memberClr, ctx);
            var cloneObjAtStep = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(cloneWord, typeof(int)));
            seq.Add(Call(RecordSetMemberInfo, cloneObjAtStep, Constant(assignment.Name), valueObj));
            ctx.RingDepth = resultSlot + 1;
        }
        seq.Add(ctx.RingVar(resultSlot));
        return Block(seq);
    }

    private static AstConstructorDefinition? FindUserCopyConstructor(AstTypeDefinition type) {
        if (type.Syntax.Constructors is not { Count: > 0 } declared)
            return null;
        foreach (var constructor in type.Constructors.OfType<AstConstructorDefinition>()) {
            if (!declared.Any(node => ReferenceEquals(node, constructor.Definition)))
                continue;
            var parameters = constructor.Parameters.ToArray();
            if (parameters.Length == 1
                && TypeDefinitionExtensions.IsSameType(parameters[0].ParameterTypeDefinition, type))
                return constructor;
        }
        return null;
    }

    private static ITypeMember? ResolveWithMember(AstTypeDefinition type, string name) {
        var prop = type.Properties.OfType<AstPropertyDefinition>()
            .FirstOrDefault(p => !p.IsStatic && string.Equals(p.Name, name, StringComparison.Ordinal));
        if (prop is not null)
            return prop;
        return type.Fields.FirstOrDefault(f => !f.IsStatic && string.Equals(f.Name, name, StringComparison.Ordinal));
    }

    /// <summary>A record's synthesized <c>==</c>/<c>!=</c>: null-safe value equality, dispatching to a
    /// user-declared typed <c>Equals</c> when present (as C# does).</summary>
    private static Expression EmitRecordEqualityOperator(
        Node left, Node right, bool negate, AstTypeDefinition recordType, Context ctx) {
        var ring = ctx.OpenRing();
        var leftSlot = ring.AddValue(CompileNode(left, ctx));
        var rightSlot = ring.AddValue(CompileNode(right, ctx));
        var seq = new List<Expression>(ring.Steps);
        var leftObj = RecordArgumentObject(left, leftSlot.Read, ctx);
        var rightObj = RecordArgumentObject(right, rightSlot.Read, ctx);
        Expression equal;
        var userTyped = RecordRuntime.UserEqualsTyped(recordType);
        if (userTyped is not null) {
            var table = TryCompileAstCallable(
                userTyped.DefinitionNode, userTyped.DefinitionNode.Body!,
                userTyped.DefinitionNode.Parameters ?? [], ctx, instanceSlot: true,
                rejection: out var rejection)
                ?? throw new VmCompileRejectedException(
                    $"record Equals body could not be compiled. {Reason(rejection)}");
            var isMatch = Call(RecordIsInstanceInfo, rightObj, Constant(recordType, typeof(AstTypeDefinition)));
            var rightWord = Condition(isMatch,
                Convert(Call(ctx.HeapLocal, HeapAllocate, rightObj), typeof(long)),
                Constant(0L));
            var leftWord = leftSlot.Read;
            var called = EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), [leftWord, rightWord], ctx);
            equal = Condition(
                Equal(leftObj, Constant(null, typeof(object))),
                Equal(rightObj, Constant(null, typeof(object))),
                NotEqual(called, Constant(0L)));
        }
        else {
            equal = Call(RecordEqualsObjectInfo, leftObj, rightObj, Constant(recordType, typeof(AstTypeDefinition)));
        }
        if (negate)
            equal = Not(equal);
        seq.Add(equal);
        return Block(seq);
    }

    private static Expression EmitSynthesizedRecordInvoke(
        Invoke invoke, Member member, AstSynthesizedRecordMethod method, Context ctx) {
        if (method.Kind == AstSynthesizedRecordMemberKind.Deconstruct)
            return EmitRecordDeconstruct(invoke, member, method, ctx);
        var recordType = method.DeclaringTypeDefinition;
        var seq = new List<Expression>();
        var ring = ctx.OpenRing();
        var receiverSlot = ring.AddValue(CompileNode(member.Value, ctx));
        var argSlots = new List<Value>();
        foreach (var argument in invoke.Arguments)
            argSlots.Add(ring.AddValue(CompileNode(argument, ctx)));
        seq.AddRange(ring.Steps);
        var receiverObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(receiverSlot.Read, typeof(int)));
        seq.Add(RecordNullGuard(receiverObj));
        var receiverWord = receiverSlot.Read;

        int resultSlot = ctx.AllocSlot();
        ctx.RingDepth = resultSlot + 1;

        switch (method.Kind) {
            case AstSynthesizedRecordMemberKind.EqualsObject: {
                    var argNode = invoke.Arguments.Length > 0 ? invoke.Arguments[0] : new Constant(null);
                    var argObj = invoke.Arguments.Length > 0
                        ? RecordArgumentObject(argNode, argSlots[0].Read, ctx)
                        : Constant(null, typeof(object));
                    var userTyped = RecordRuntime.UserEqualsTyped(recordType);
                    Expression resultBool;
                    if (userTyped is not null) {
                        var table = TryCompileAstCallable(
                            userTyped.DefinitionNode, userTyped.DefinitionNode.Body!,
                            userTyped.DefinitionNode.Parameters ?? [], ctx, instanceSlot: true,
                            rejection: out var rejection)
                            ?? throw new VmCompileRejectedException(
                                $"record Equals body could not be compiled. {Reason(rejection)}");
                        var isMatch = Call(RecordIsInstanceInfo, argObj, Constant(recordType, typeof(AstTypeDefinition)));
                        var argWord = Condition(isMatch,
                            Convert(Call(ctx.HeapLocal, HeapAllocate, argObj), typeof(long)),
                            Constant(0L));
                        var called = EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), [receiverWord, argWord], ctx);
                        resultBool = NotEqual(called, Constant(0L));
                    }
                    else {
                        resultBool = Call(RecordEqualsObjectInfo, receiverObj, argObj,
                            Constant(recordType, typeof(AstTypeDefinition)));
                    }
                    seq.Add(Assign(ctx.RingVar(resultSlot), EmitResult(resultBool, typeof(bool), ctx)));
                    break;
                }
            case AstSynthesizedRecordMemberKind.EqualsTyped: {
                    var argObj = RecordArgumentObject(invoke.Arguments[0], argSlots[0].Read, ctx);
                    var resultBool = Call(RecordEqualsObjectInfo, receiverObj, argObj,
                        Constant(recordType, typeof(AstTypeDefinition)));
                    seq.Add(Assign(ctx.RingVar(resultSlot), EmitResult(resultBool, typeof(bool), ctx)));
                    break;
                }
            case AstSynthesizedRecordMemberKind.GetHashCode: {
                    var hash = Call(RecordGetHashCodeInfo, receiverObj, Constant(recordType, typeof(AstTypeDefinition)));
                    seq.Add(Assign(ctx.RingVar(resultSlot), EmitResult(hash, typeof(int), ctx)));
                    break;
                }
            case AstSynthesizedRecordMemberKind.ToString: {
                    var text = EmitRecordToString(recordType, receiverObj, receiverWord, ctx);
                    seq.Add(Assign(ctx.RingVar(resultSlot), EmitResult(text, typeof(string), ctx)));
                    break;
                }
            case AstSynthesizedRecordMemberKind.Deconstruct:
                throw new VmCompileRejectedException("unreachable Deconstruct arm.");
            default:
                throw new VmCompileRejectedException(
                    $"synthesized record member '{method.Name}' has no VM implementation.");
        }
        return Block(seq);
    }

    private static Expression EmitRecordDeconstruct(
        Invoke invoke, Member member, AstSynthesizedRecordMethod method, Context ctx) {
        var parameters = method.Parameters.ToArray();
        if (invoke.Arguments.Length != parameters.Length)
            throw new VmCompileRejectedException(
                $"Deconstruct has {parameters.Length} parameter(s) but the call has {invoke.Arguments.Length} argument(s).");
        var seq = new List<Expression>();
        var ring = ctx.OpenRing();
        var receiverSlot = ring.AddValue(CompileNode(member.Value, ctx));
        seq.AddRange(ring.Steps);
        var receiverObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(receiverSlot.Read, typeof(int)));
        seq.Add(RecordNullGuard(receiverObj));
        int resultSlot = ctx.AllocSlot();
        ctx.RingDepth = resultSlot + 1;
        for (int i = 0; i < parameters.Length; i++) {
            if (invoke.Arguments[i] is not Variable variable)
                throw new VmCompileRejectedException(
                    "Deconstruct arguments must be declared variables passed as out arguments.");
            if (!TryGetOutVariable(ctx, variable, out var destination))
                throw new VmCompileRejectedException(
                    $"Deconstruct out argument '{variable.Name}' is not a declared variable.");
            var raw = Call(RecordReadMemberInfo, receiverObj, Constant(parameters[i].Name));
            var clr = parameters[i].ParameterTypeDefinition.GetRuntimeType();
            Expression word;
            if (clr is null)
                word = Convert(Call(ctx.HeapLocal, HeapAllocate, raw), typeof(long));
            else if (clr == typeof(object))
                word = Convert(Call(ctx.HeapLocal, HeapAllocate, raw), typeof(long));
            else
                word = LocalType.Encode(Convert(raw, clr), clr, ctx.HeapLocal);
            seq.Add(destination.Write(ctx, word));
        }
        seq.Add(Assign(ctx.RingVar(resultSlot), Constant(0L)));
        return Block(seq);
    }

    private static bool TryGetOutVariable(Context ctx, Variable variable, out SlotLocation destination) {
        destination = ctx.Resolve(variable)!;
        return destination is not null;
    }

    private static Expression EmitRecordToString(
        AstTypeDefinition recordType, Expression receiverObj, Expression receiverWord, Context ctx,
        HashSet<AstTypeDefinition>? active = null) {
        active ??= [];
        if (!active.Add(recordType))
            throw new VmCompileRejectedException(
                $"record '{recordType.Name}' recursively formats itself in ToString; the VM does not support recursive synthesized formatting.");
        try {
            return EmitRecordToStringCore(recordType, receiverObj, receiverWord, ctx, active);
        }
        finally {
            active.Remove(recordType);
        }
    }

    private static Expression EmitRecordToStringCore(
        AstTypeDefinition recordType, Expression receiverObj, Expression receiverWord, Context ctx,
        HashSet<AstTypeDefinition> active) {
        var sb = Variable(typeof(StringBuilder), "_recSb");
        var steps = new List<Expression> {
            Assign(sb, New(StringBuilderCtor)),
            Call(sb, StringBuilderAppendString, Constant(recordType.Name + " { ")),
        };
        var variables = new List<ParameterExpression> { sb };
        var userPrint = RecordRuntime.UserPrintMembers(recordType);
        if (userPrint is not null) {
            var sbHandle = Variable(typeof(long), "_recSbHandle");
            var retVar = Variable(typeof(long), "_pmRet");
            variables.Add(sbHandle);
            variables.Add(retVar);
            var table = TryCompileAstCallable(
                userPrint.DefinitionNode, userPrint.DefinitionNode.Body!,
                userPrint.DefinitionNode.Parameters ?? [], ctx, instanceSlot: true,
                rejection: out var rejection)
                ?? throw new VmCompileRejectedException(
                    $"record PrintMembers body could not be compiled. {Reason(rejection)}");
            steps.Add(Assign(sbHandle, Convert(Call(ctx.HeapLocal, HeapAllocate, Convert(sb, typeof(object))), typeof(long))));
            steps.Add(Assign(retVar, EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), [receiverWord, sbHandle], ctx)));
            steps.Add(IfThen(NotEqual(retVar, Constant(0L)), Call(sb, StringBuilderAppendString, Constant(" "))));
            steps.Add(Call(sb, StringBuilderAppendString, Constant("}")));
            steps.Add(Call(sb, StringBuilderToString));
            return Block(variables, steps);
        }

        // The runtime type may be a derived record: use its members when it is tagged.
        var members = RecordRuntime.PrintMembers(recordType);
        for (int i = 0; i < members.Count; i++) {
            if (i > 0)
                steps.Add(Call(sb, StringBuilderAppendString, Constant(", ")));
            steps.Add(Call(sb, StringBuilderAppendString, Constant(members[i].Name + " = ")));
            Expression valueObj;
            if (members[i].ComputedProperty is { } computed) {
                var getter = computed.Definition.Getter!;
                var table = TryCompileAstCallable(
                    getter, getter.Body!, [], ctx, instanceSlot: true, rejection: out var rejection)
                    ?? throw new VmCompileRejectedException(
                        $"record property getter '{computed.Name}' could not be compiled. {Reason(rejection)}");
                var raw = EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), [receiverWord], ctx);
                valueObj = FrameResultToObject(raw, computed.MemberTypeDefinition.GetRuntimeType(), ctx);
            }
            else {
                valueObj = Call(RecordReadMemberInfo, receiverObj, Constant(members[i].Name));
            }
            steps.Add(AppendRecordMember(sb, valueObj, members[i].MemberType, ctx, active));
        }
        if (members.Count > 0)
            steps.Add(Call(sb, StringBuilderAppendString, Constant(" ")));
        steps.Add(Call(sb, StringBuilderAppendString, Constant("}")));
        steps.Add(Call(sb, StringBuilderToString));
        return Block(variables, steps);
    }

    private static Expression AppendRecordMember(
        Expression sb, Expression valueObj, AstTypeDefinition? memberType, Context ctx,
        HashSet<AstTypeDefinition> active) {
        if (memberType is { Form: TypeDeclarationForm.Record })
            return Call(sb, StringBuilderAppendString,
                EmitRecordToStringFromObject(valueObj, memberType, ctx, active));
        if (memberType is { Form: TypeDeclarationForm.Class or TypeDeclarationForm.Interface or TypeDeclarationForm.Struct })
            throw new VmCompileRejectedException(
                $"record field of Syntax type '{memberType.Name}' has no ToString the VM can format.");
        return Call(RecordAppendValueInfo, sb, valueObj);
    }

    /// <summary>Converts a record object (boxed bag) to its string by its ToString method, synthesized or user-declared.</summary>
    private static Expression EmitRecordToStringFromObject(
        Expression valueObj, AstTypeDefinition recordType, Context ctx,
        HashSet<AstTypeDefinition>? active = null) {
        active ??= [];
        Expression body;
        var handle = Variable(typeof(long), "_recHandle");
        var handleAssign = Assign(handle, Convert(Call(ctx.HeapLocal, HeapAllocate, valueObj), typeof(long)));
        var userToString = RecordRuntime.UserToString(recordType);
        if (userToString is not null && userToString.DeclaringTypeDefinition is not null) {
            var table = TryCompileAstCallable(
                userToString.DefinitionNode, userToString.DefinitionNode.Body!,
                userToString.DefinitionNode.Parameters ?? [], ctx, instanceSlot: true,
                rejection: out var rejection)
                ?? throw new VmCompileRejectedException(
                    $"record ToString body could not be compiled. {Reason(rejection)}");
            var word = Variable(typeof(long), "_recText");
            body = Block([handle, word],
                handleAssign,
                Assign(word, EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), [handle], ctx)),
                Convert(Call(ctx.HeapLocal, HeapUnsafeGet, Convert(word, typeof(int))), typeof(string)));
        }
        else {
            body = Block([handle],
                handleAssign,
                EmitRecordToString(recordType, valueObj, handle, ctx, active));
        }
        return Condition(
            Equal(valueObj, Constant(null, typeof(object))),
            Constant("", typeof(string)),
            body);
    }

    /// <summary>A frame result (a long word) as the CLR object its declared type denotes.</summary>
    private static Expression FrameResultToObject(Expression word, Type? clr, Context ctx) {
        if (clr is null)
            return Call(ctx.HeapLocal, HeapUnsafeGet, Convert(word, typeof(int)));
        if (Nullable.GetUnderlyingType(clr) is not null)
            return Call(ctx.HeapLocal, HeapUnsafeGet, Convert(word, typeof(int)));
        if (clr.IsValueType && RingCodec.IsInline(clr)) {
            if (clr == typeof(bool))
                return Condition(Equal(word, Constant(0L)),
                    Constant(false, typeof(object)), Constant(true, typeof(object)));
            var decoded = LocalType.Decode(word, clr, clr, ctx.HeapLocal);
            return Convert(decoded, typeof(object));
        }
        return Call(ctx.HeapLocal, HeapUnsafeGet, Convert(word, typeof(int)));
    }
}
