using System.Linq.Expressions;
using System.Runtime.CompilerServices;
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
    private static readonly MethodInfo RecordIsInstanceInfo =
        Ref.Method((Expression<Func<object?, AstTypeDefinition, bool>>)(
            (value, type) => RecordRuntime.IsInstanceOf(value, type)));
    private static readonly MethodInfo RecordIsRuntimeSyntaxInfo =
        Ref.Method((Expression<Func<object?, AstTypeDefinition, bool>>)(
            (value, type) => RecordRuntime.IsRuntimeSyntaxRecord(value, type)));
    private static readonly MethodInfo RecordTaggedSyntaxDisplayNameInfo =
        Ref.Method((Expression<Func<object?, string?>>)(value => RecordRuntime.TaggedSyntaxDisplayName(value)));
    private static readonly MethodInfo RecordCharEnumerableToObjectArrayInfo =
        Ref.Method((Expression<Func<object?, object?[]>>)(value => RecordRuntime.CharEnumerableToObjectArray(value)));
    private static readonly MethodInfo RecordCharCollectionToStringInfo =
        Ref.Method((Expression<Func<object?, string>>)(value => RecordRuntime.CharCollectionToString(value)));
    private static readonly ConditionalWeakTable<StaticState, SyntaxToStringState> SyntaxToStringStates = new();
    private static readonly ConditionalWeakTable<Context, SyntaxToStringHolder> SyntaxToStringContexts = new();
    private static readonly MethodInfo SyntaxDispatcherFormatOrSelfInfo =
        Ref.Method((Expression<Func<SyntaxToStringDispatcher, VmState, object?, object?>>)(
            (dispatcher, state, value) => dispatcher.FormatOrSelf(state, value)));
    private static readonly MethodInfo SyntaxDispatcherFormatOrClrInfo =
        Ref.Method((Expression<Func<SyntaxToStringDispatcher, VmState, object?, string?>>)(
            (dispatcher, state, value) => dispatcher.FormatOrClrToString(state, value)));
    private static readonly MethodInfo SyntaxDispatcherFormatForAppendInfo =
        Ref.Method((Expression<Func<SyntaxToStringDispatcher, VmState, object?, string>>)(
            (dispatcher, state, value) => dispatcher.FormatForAppend(state, value)));
    private static readonly MethodInfo SyntaxDispatcherFormatBaseRecordInfo =
        Ref.Method((Expression<Func<SyntaxToStringDispatcher, VmState, object?, AstTypeDefinition, string?>>)(
            (dispatcher, state, value, baseType) => dispatcher.FormatBaseRecord(state, value, baseType)));
    private static readonly MethodInfo RecordGuardBoundaryInfo =
        Ref.Method((Expression<Func<object?, string, Type?, object?>>)(
            (value, boundary, elementType) => RecordRuntime.GuardRecordToClr(value, boundary, elementType)));
    private static readonly MethodInfo SyntaxTagCollectionInfo =
        Ref.Method((Expression<Func<object?, AstCollectionTypeDefinition, object?>>)(
            (value, type) => TagCollectionSyntax(value, type)));
    private static readonly MethodInfo RecordStringConversionArgumentInfo =
        Ref.Method((Expression<Func<object?, string, object?>>)(
            (value, boundary) => RecordRuntime.StringConversionArgument(value, boundary)));
    private static readonly MethodInfo RecordEnumerableToObjectArrayInfo =
        Ref.Method((Expression<Func<object?, object?[]>>)(value => RecordRuntime.EnumerableToObjectArray(value)));
    private static readonly MethodInfo StructDefaultInfo =
        Ref.Method((Expression<Func<AstTypeDefinition, object?>>)(type => StructRuntime.CreateDefault(type)));
    private static readonly MethodInfo StructIsValueInfo =
        Ref.Method((Expression<Func<object?, bool>>)(value => StructRuntime.IsStructValue(value)));
    private static readonly MethodInfo StructEqualsInfo =
        Ref.Method((Expression<Func<object?, object?, bool>>)((left, right) => StructRuntime.EqualsObject(left, right)));
    private static readonly MethodInfo StructGetHashCodeInfo =
        Ref.Method((Expression<Func<object?, int>>)(value => StructRuntime.GetHashCode(value)));
    private static readonly MethodInfo StructDispatcherEqualsInfo =
        Ref.Method((Expression<Func<SyntaxToStringDispatcher, VmState, object?, object?, bool>>)(
            (dispatcher, state, value, other) => dispatcher.CallStructEquals(state, value, other)));
    private static readonly MethodInfo StructDispatcherGetHashCodeInfo =
        Ref.Method((Expression<Func<SyntaxToStringDispatcher, VmState, object?, int>>)(
            (dispatcher, state, value) => dispatcher.CallStructGetHashCode(state, value)));
    private static readonly MethodInfo StructDispatcherObjectEqualsStaticInfo =
        Ref.Method((Expression<Func<SyntaxToStringDispatcher, VmState, object?, object?, bool>>)(
            (dispatcher, state, left, right) => dispatcher.CallStructObjectEqualsStatic(state, left, right)));

    private static object? TagCollectionSyntax(object? value, AstCollectionTypeDefinition type) {
        SyntaxRuntime.TagCollection(value, type);
        return value;
    }

    private static object? SetRecordMember(object instance, string name, object? value) {
        RecordRuntime.SetMember(instance, name, value);
        return null;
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

    /// <summary>Emit <c>with</c>: clone the runtime type's bag (or run its copy-constructor chain) and set the named init/set members.</summary>
    private static Expression EmitWith(WithExpression expression, Context ctx) {
        var seq = new List<Expression>();
        var receiverRing = ctx.OpenRing();
        var receiverSlot = receiverRing.AddValue(CompileValue(expression.Target, ctx));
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

        var candidates = RecordDispatchCandidates(targetType, ctx);
        var dispatch = EmitWithCopyBranch(targetType, receiverObj, receiverSlot.Read, resultSlot, ctx);
        ctx.RingDepth = resultSlot + 1;
        for (int i = candidates.Count - 1; i >= 0; i--) {
            var candidate = candidates[i];
            var branch = EmitWithCopyBranch(candidate, receiverObj, receiverSlot.Read, resultSlot, ctx);
            ctx.RingDepth = resultSlot + 1;
            dispatch = Condition(
                Call(RecordIsRuntimeSyntaxInfo, receiverObj, Constant(candidate, typeof(AstTypeDefinition))),
                branch,
                dispatch);
        }
        seq.Add(Assign(ctx.RingVar(resultSlot), dispatch));

        var cloneWord = ctx.RingVar(resultSlot);
        for (int i = 0; i < expression.Assignments.Count; i++) {
            var assignment = expression.Assignments[i];
            var member = metadata?.Members.TryGetValue(assignment.Name, out var resolved) == true
                ? resolved
                : ResolveWithMember(targetType, assignment.Name);
            var valueRing = ctx.OpenRing();
            var valueSlot = valueRing.AddValue(CompileValue(assignment.Value, ctx));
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

    private static Expression EmitWithCopyBranch(
        AstTypeDefinition type, Expression receiverObj, Expression receiverWord, int resultSlot, Context ctx) {
        if (!HierarchyHasUserCopyConstructor(type)) {
            return Convert(
                Call(ctx.HeapLocal, HeapAllocate,
                    Call(RecordCloneInfo, receiverObj, Constant(type, typeof(AstTypeDefinition)))),
                typeof(long));
        }
        var steps = new List<Expression>();
        var dict = New(AstDictionaryCtor, Constant(StringComparer.Ordinal));
        var handle = Call(ctx.HeapLocal, HeapAllocate, Convert(dict, typeof(object)));
        steps.Add(Assign(ctx.RingVar(resultSlot), Convert(handle, typeof(long))));
        steps.Add(Call(null, SyntaxTagHandleInfo, ctx.HeapLocal, ctx.RingVar(resultSlot),
            Constant(type, typeof(AstTypeDefinition))));
        var resultObjExpr = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(ctx.RingVar(resultSlot), typeof(int)));
        AppendDefaultStoredMembers(type, resultObjExpr, steps);
        AppendCopyConstructorChain(type, ctx.RingVar(resultSlot), receiverWord, steps, ctx);
        steps.Add(ctx.RingVar(resultSlot));
        return Block(steps);
    }

    private static bool HierarchyHasUserCopyConstructor(AstTypeDefinition type) {
        for (var current = type; current is not null; current = current.BaseType as AstTypeDefinition) {
            if (current.Form is not (TypeDeclarationForm.Record or TypeDeclarationForm.Class))
                break;
            if (FindUserCopyConstructor(current) is not null)
                return true;
        }
        return false;
    }

    private static void AppendCopyConstructorChain(
        AstTypeDefinition type, Expression resultWord, Expression sourceWord, List<Expression> seq, Context ctx) {
        var user = FindUserCopyConstructor(type);
        if (user is not null) {
            if (type.BaseType is AstTypeDefinition { Form: TypeDeclarationForm.Record } baseRecord
                && user.Definition.BaseConstructorInvocation is { Arguments.Count: 1 } baseInvocation) {
                var baseArgument = ResolveCopyConstructorBaseArgument(baseInvocation.Arguments[0], user, sourceWord);
                AppendCopyConstructorChain(baseRecord, resultWord, baseArgument, seq, ctx);
            }
            if (HasExecutableBody(user.Definition.Body)) {
                var table = TryCompileAstCallable(
                    user.Definition, user.Definition.Body!,
                    user.Definition.Parameters ?? [], ctx, instanceSlot: true,
                    rejection: out var rejection,
                    closedOwner: ClosedMemberOwner(
                        ClosedOwnerForType(type, ctx),
                        user.DeclaringTypeDefinition as AstTypeDefinition))
                    ?? throw new VmCompileRejectedException(
                        $"record copy constructor could not be compiled. {Reason(rejection)}");
                seq.Add(EmitCallFrame(
                    ArrayIndex(Constant(table), Constant(0)),
                    [resultWord, sourceWord], ctx));
            }
            return;
        }
        if (type.BaseType is AstTypeDefinition { Form: TypeDeclarationForm.Record } baseRecordSynth)
            AppendCopyConstructorChain(baseRecordSynth, resultWord, sourceWord, seq, ctx);
        var sourceObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(sourceWord, typeof(int)));
        var resultObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(resultWord, typeof(int)));
        foreach (var (name, _) in OwnStoredMembers(type)) {
            var value = Call(RecordReadMemberInfo, sourceObj, Constant(name));
            seq.Add(Call(RecordSetMemberInfo, resultObj, Constant(name), value));
        }
    }

    private static Expression ResolveCopyConstructorBaseArgument(
        Node argument, AstConstructorDefinition user, Expression sourceWord) {
        if (argument is Variable variable
            && (user.Definition.Parameters ?? []).Any(parameter =>
                string.Equals(parameter.Name, variable.Name, StringComparison.Ordinal)))
            return sourceWord;
        throw new VmCompileRejectedException(
            "a copy constructor's base initializer must pass its own copy-constructor parameter on the VM.");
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

    private static IEnumerable<(string Name, ITypeMember Member)> OwnStoredMembers(AstTypeDefinition type) {
        foreach (var field in type.Fields.OfType<AstFieldDefinition>()) {
            if (ReferenceEquals(field.DeclaringTypeDefinition, type) && !field.IsStatic)
                yield return (field.Name, field);
        }
        foreach (var property in type.Properties.OfType<AstPropertyDefinition>()) {
            if (ReferenceEquals(property.DeclaringTypeDefinition, type)
                && !property.IsStatic
                && property.Parameters.Count() == 0
                && (property.Definition.Getter is null || property.Definition.Getter.Body is null))
                yield return (property.Name, property);
        }
    }

    private static IEnumerable<(string Name, ITypeMember Member)> StoredMembers(AstTypeDefinition type) {
        if (type.BaseType is AstTypeDefinition { Form: TypeDeclarationForm.Record or TypeDeclarationForm.Class } baseType)
            foreach (var member in StoredMembers(baseType))
                yield return member;
        foreach (var member in OwnStoredMembers(type))
            yield return member;
    }

    private static Expression? StoredMemberDefault(ITypeMember member) {
        var defaultValue = member switch {
            AstFieldDefinition field => field.Definition.DefaultValue,
            AstPropertyDefinition property => property.Definition.DefaultValue,
            _ => null
        };
        if (defaultValue is Constant constant)
            return constant.Value is null ? null : Convert(Constant(constant.Value), typeof(object));
        if (member.MemberTypeDefinition is AstTypeDefinition structType && StructRuntime.IsStructType(structType))
            return Convert(Call(null, StructDefaultInfo, Constant(structType, typeof(AstTypeDefinition))), typeof(object));
        var clr = member.MemberTypeDefinition.GetRuntimeType();
        if (clr is { IsValueType: true } && Nullable.GetUnderlyingType(clr) is null) {
            var value = Activator.CreateInstance(clr);
            return Convert(Constant(value), typeof(object));
        }
        return null;
    }

    private static void AppendDefaultStoredMembers(
        AstTypeDefinition type, Expression bagObj, List<Expression> seq) {
        foreach (var (name, member) in StoredMembers(type))
            seq.Add(Call(RecordSetMemberInfo, bagObj, Constant(name),
                StoredMemberDefault(member) ?? Constant(null, typeof(object))));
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
        var leftSlot = ring.AddValue(CompileValue(left, ctx));
        var rightSlot = ring.AddValue(CompileValue(right, ctx));
        var seq = new List<Expression>(ring.Steps);
        var leftObj = RecordArgumentObject(left, leftSlot.Read, ctx);
        var rightObj = RecordArgumentObject(right, rightSlot.Read, ctx);
        Expression equal;
        var userTyped = RecordRuntime.UserEqualsTyped(recordType);
        if (userTyped is not null) {
            var table = TryCompileAstCallable(
                userTyped.DefinitionNode, userTyped.DefinitionNode.Body!,
                userTyped.DefinitionNode.Parameters ?? [], ctx, instanceSlot: true,
                rejection: out var rejection,
                closedOwner: ClosedMemberOwner(
                    ClosedOwnerForType(recordType, ctx),
                    userTyped.DeclaringTypeDefinition as AstTypeDefinition))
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
        var receiverSlot = ring.AddValue(CompileMemberReceiver(member.Value, ctx));
        var argSlots = new List<Value>();
        foreach (var argument in invoke.Arguments)
            argSlots.Add(ring.AddValue(CompileValue(argument, ctx)));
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
                            rejection: out var rejection,
                            closedOwner: ClosedMemberOwner(
                                ClosedOwnerForType(recordType, ctx),
                                userTyped.DeclaringTypeDefinition as AstTypeDefinition))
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
                    var text = EmitSyntaxFormatOrClrString(receiverObj, ctx);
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
        var receiverSlot = ring.AddValue(CompileMemberReceiver(member.Value, ctx));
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
        HashSet<AstTypeDefinition>? active = null, string? displayName = null) {
        active ??= [];
        if (!active.Add(recordType))
            throw new VmCompileRejectedException(
                $"record '{recordType.Name}' recursively formats itself in ToString; the VM does not support recursive synthesized formatting.");
        try {
            return EmitRecordToStringCore(recordType, receiverObj, receiverWord, ctx, active, displayName);
        }
        finally {
            active.Remove(recordType);
        }
    }

    private static Expression EmitRecordToStringCore(
        AstTypeDefinition recordType, Expression receiverObj, Expression receiverWord, Context ctx,
        HashSet<AstTypeDefinition> active, string? displayName) {
        var sb = Variable(typeof(StringBuilder), "_recSb");
        var steps = new List<Expression> {
            Assign(sb, New(StringBuilderCtor)),
            Call(sb, StringBuilderAppendString, Constant((displayName ?? recordType.Name) + " { ")),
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
                rejection: out var rejection,
                closedOwner: ClosedMemberOwner(
                    ClosedOwnerForType(recordType, ctx),
                    userPrint.DeclaringTypeDefinition as AstTypeDefinition))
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
                    getter, getter.Body!, [], ctx, instanceSlot: true, rejection: out var rejection,
                    closedOwner: ClosedMemberOwner(
                        ClosedOwnerForType(recordType, ctx),
                        computed.DeclaringTypeDefinition as AstTypeDefinition))
                    ?? throw new VmCompileRejectedException(
                        $"record property getter '{computed.Name}' could not be compiled. {Reason(rejection)}");
                var raw = EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), [receiverWord], ctx);
                valueObj = FrameResultToObject(raw, computed.MemberTypeDefinition.GetRuntimeType(), ctx);
            }
            else {
                valueObj = Call(RecordReadMemberInfo, receiverObj, Constant(members[i].Name));
            }
            steps.Add(AppendRecordMember(sb, valueObj, members[i].MemberType, ctx, active, recordType.Syntax));
        }
        if (members.Count > 0)
            steps.Add(Call(sb, StringBuilderAppendString, Constant(" ")));
        steps.Add(Call(sb, StringBuilderAppendString, Constant("}")));
        steps.Add(Call(sb, StringBuilderToString));
        return Block(variables, steps);
    }

    private static Expression AppendRecordMember(
        Expression sb, Expression valueObj, ITypeDefinition? memberType, Context ctx,
        HashSet<AstTypeDefinition> active, Node at) {
        if (memberType is AstCollectionTypeDefinition collection) {
            var display = DisplayableCollectionName(collection, at);
            return Call(sb, StringBuilderAppendString,
                Condition(Equal(valueObj, Constant(null, typeof(object))),
                    Constant("", typeof(string)), Constant(display, typeof(string))));
        }
        return Call(sb, StringBuilderAppendString, EmitSyntaxFormatForAppend(valueObj, ctx));
    }

    /// <summary>The CLR type name a tagged Syntax collection prints as, refused at compile
    /// time with the node that creates or formats it when an erased type argument makes
    /// the name unknowable.</summary>
    private static string DisplayableCollectionName(AstCollectionTypeDefinition collection, Node at) {
        try {
            return RecordRuntime.ClrTypeDisplayName(collection);
        }
        catch (VmCompileRejectedException ex) {
            throw new VmCompileRejectedException(ex.Reason, ex, at);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static Expression? TryEmitRecordVirtualInvoke(
        ITypeMethod method, Invoke invoke, Member member, Context ctx) {
        if (method is AstSynthesizedRecordMethod synthesizedRecord) {
            if (synthesizedRecord.Kind == AstSynthesizedRecordMemberKind.ToString) {
                if (member.Value is BaseConstructorInvocationNode)
                    return EmitBaseRecordSynthesizedToStringInvoke(
                        member, synthesizedRecord.DeclaringTypeDefinition, ctx);
                return EmitRecordHelperToStringInvoke(member, ctx);
            }
            return EmitSynthesizedRecordInvoke(invoke, member, synthesizedRecord, ctx);
        }
        if (method is AstMethodDefinition astMethod
            && !astMethod.IsStatic
            && astMethod.DefinitionNode.IsOverride
            && string.Equals(astMethod.Name, "ToString", StringComparison.Ordinal)
            && astMethod.Parameters.Count() == 0
            && invoke.Arguments.Length == 0
            && astMethod.DeclaringTypeDefinition is AstTypeDefinition { Form: TypeDeclarationForm.Record or TypeDeclarationForm.Class or TypeDeclarationForm.Struct }
            && member.Value is not BaseConstructorInvocationNode)
            return EmitRecordHelperToStringInvoke(member, ctx);
        if (method is ClrMethod { MethodInfo: { } clrMethod }
            && clrMethod.DeclaringType == typeof(object)
            && !clrMethod.IsStatic
            && string.Equals(clrMethod.Name, "ToString", StringComparison.Ordinal)
            && clrMethod.GetParameters().Length == 0
            && invoke.Arguments.Length == 0)
            return EmitObjectReceiverToStringInvoke(member, ctx);
        return null;
    }

    private static Expression EmitObjectReceiverToStringInvoke(Member member, Context ctx) {
        var seq = new List<Expression>();
        var ring = ctx.OpenRing();
        var isBaseCall = member.Value is BaseConstructorInvocationNode;
        var receiverNode = isBaseCall ? (Node)new ThisReference() : member.Value;
        var receiverSlot = ring.AddValue(CompileValue(receiverNode, ctx));
        seq.AddRange(ring.Steps);
        var receiverObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(receiverSlot.Read, typeof(int)));
        int resultSlot = ctx.AllocSlot();
        ctx.RingDepth = resultSlot + 1;
        var text = isBaseCall
            ? Convert(Call(RecordTaggedSyntaxDisplayNameInfo, receiverObj), typeof(string))
            : EmitRuntimeRecordToStringOrClrString(receiverObj, ctx);
        seq.Add(Assign(ctx.RingVar(resultSlot), EmitResult(text, typeof(string), ctx)));
        return Block(seq);
    }

    private static Expression EmitRecordHelperToStringInvoke(Member member, Context ctx) {
        var seq = new List<Expression>();
        var ring = ctx.OpenRing();
        var receiverSlot = ring.AddValue(CompileMemberReceiver(member.Value, ctx));
        seq.AddRange(ring.Steps);
        var receiverObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(receiverSlot.Read, typeof(int)));
        int resultSlot = ctx.AllocSlot();
        ctx.RingDepth = resultSlot + 1;
        var text = EmitSyntaxFormatOrClrString(receiverObj, ctx);
        seq.Add(Assign(ctx.RingVar(resultSlot), EmitResult(text, typeof(string), ctx)));
        return Block(seq);
    }

    private static Expression EmitBaseRecordSynthesizedToStringInvoke(
        Member member, AstTypeDefinition baseType, Context ctx) {
        var seq = new List<Expression>();
        var ring = ctx.OpenRing();
        var receiverSlot = ring.AddValue(CompileMemberReceiver(member.Value, ctx));
        seq.AddRange(ring.Steps);
        var receiverObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(receiverSlot.Read, typeof(int)));
        int resultSlot = ctx.AllocSlot();
        ctx.RingDepth = resultSlot + 1;
        var dispatcher = SyntaxToStringFor(ctx);
        var text = Call(Constant(dispatcher, typeof(SyntaxToStringDispatcher)),
            SyntaxDispatcherFormatBaseRecordInfo, ctx.State, receiverObj,
            Constant(baseType, typeof(AstTypeDefinition)));
        seq.Add(Assign(ctx.RingVar(resultSlot), EmitResult(text, typeof(string), ctx)));
        return Block(seq);
    }

    private static Expression EmitRuntimeRecordStringOrSelf(Expression valueExpr, Context ctx) =>
        Convert(EmitSyntaxFormatOrSelf(Convert(valueExpr, typeof(object)), ctx), typeof(object));

    private static Expression EmitRuntimeRecordToStringOrClrString(Expression valueExpr, Context ctx) =>
        EmitSyntaxFormatOrClrString(Convert(valueExpr, typeof(object)), ctx);

    private static List<AstTypeDefinition> RecordDispatchCandidates(AstTypeDefinition? staticType, Context ctx) {
        var candidates = new List<AstTypeDefinition>();
        foreach (var source in ctx.Analysis?.TypeSystem.Sources ?? []) {
            if (source is not ITypeDefinitionNodeProvider provider)
                continue;
            foreach (var node in provider.GetTypeDefinitionNodes()) {
                if (provider.GetTypeDefinition(node) is not AstTypeDefinition declared)
                    continue;
                if (declared.Form != TypeDeclarationForm.Record)
                    continue;
                if (staticType is not null
                    && !ReferenceEquals(declared.Syntax, staticType.Syntax)
                    && !SyntaxRuntime.IsAssignable(declared, staticType))
                    continue;
                var candidate = staticType is { IsClosedGeneric: true }
                    && ReferenceEquals(declared.Syntax, staticType.Syntax)
                    ? staticType
                    : declared;
                if (!candidates.Any(existing => ReferenceEquals(existing.Syntax, declared.Syntax)))
                    candidates.Add(candidate);
            }
        }
        candidates.Sort((left, right) => InheritanceDepth(right).CompareTo(InheritanceDepth(left)));
        return candidates;
    }

    private static SyntaxToStringDispatcher SyntaxToStringFor(Context ctx) {
        var state = ctx.StaticState ?? new StaticState();
        return SyntaxToStringContexts.GetValue(ctx, context => {
            var root = SyntaxToStringStates.GetValue(state, _ => new SyntaxToStringState());
            return new SyntaxToStringHolder(root.For(state, context.Analysis!, context.Mode));
        }).Dispatcher;
    }

    private static Expression EmitSyntaxFormatOrSelf(Expression valueExpr, Context ctx) {
        var dispatcher = SyntaxToStringFor(ctx);
        var obj = Variable(typeof(object), "_synObj");
        return Block([obj],
            Assign(obj, Convert(valueExpr, typeof(object))),
            Call(Constant(dispatcher, typeof(SyntaxToStringDispatcher)),
                SyntaxDispatcherFormatOrSelfInfo, ctx.State, obj));
    }

    private static Expression EmitSyntaxFormatOrClrString(Expression valueExpr, Context ctx) {
        var dispatcher = SyntaxToStringFor(ctx);
        var obj = Variable(typeof(object), "_synObj");
        return Block([obj],
            Assign(obj, Convert(valueExpr, typeof(object))),
            Call(Constant(dispatcher, typeof(SyntaxToStringDispatcher)),
                SyntaxDispatcherFormatOrClrInfo, ctx.State, obj));
    }

    private static Expression EmitSyntaxFormatForAppend(Expression valueExpr, Context ctx) {
        var dispatcher = SyntaxToStringFor(ctx);
        var obj = Variable(typeof(object), "_synObj");
        return Block([obj],
            Assign(obj, Convert(valueExpr, typeof(object))),
            Call(Constant(dispatcher, typeof(SyntaxToStringDispatcher)),
                SyntaxDispatcherFormatForAppendInfo, ctx.State, obj));
    }

    private sealed class SyntaxToStringHolder(SyntaxToStringDispatcher dispatcher) {
        internal SyntaxToStringDispatcher Dispatcher { get; } = dispatcher;
    }

    private sealed class SyntaxToStringState {
        private readonly List<(AnalysisResult Analysis, CompilationMode Mode, SyntaxToStringDispatcher Dispatcher)> _dispatchers = [];

        internal SyntaxToStringDispatcher For(StaticState state, AnalysisResult analysis, CompilationMode mode) {
            lock (_dispatchers) {
                foreach (var entry in _dispatchers) {
                    if (ReferenceEquals(entry.Analysis, analysis) && entry.Mode == mode)
                        return entry.Dispatcher;
                }
                var created = new SyntaxToStringDispatcher(state, analysis, mode);
                _dispatchers.Add((analysis, mode, created));
                return created;
            }
        }
    }

    /// <summary>The one runtime helper for plain Syntax class string conversion: reads the bag's
    /// runtime tag, lazily compiles and caches that type's user ToString override, or returns
    /// Roslyn's type name. A non-compilable override refuses at its type's position.</summary>
    private sealed class SyntaxToStringDispatcher {
        private readonly StaticState _state;
        private readonly AnalysisResult _analysis;
        private readonly CompilationMode _mode;
        private readonly Dictionary<AstTypeDefinition, Action<VmState>[]> _compiled = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(AstTypeDefinition RuntimeType, string? DisplayName), RecordFormatterEntry> _recordFormatters = new();
        private readonly Dictionary<(AstTypeDefinition Type, AstMethodDefinition Method), Action<VmState>[]> _overrideTables = new();
        private readonly object _gate = new();

        private sealed record RecordFormatterEntry(Func<VmState, object?, string>? Formatter, Exception? Error);

        internal SyntaxToStringDispatcher(StaticState state, AnalysisResult analysis, CompilationMode mode) {
            _state = state;
            _analysis = analysis;
            _mode = mode;
        }

        internal object? FormatOrSelf(VmState state, object? value) {
            if (value is null)
                return null;
            if (RecordRuntime.CollectionTypeName(value) is { } collectionName)
                return collectionName;
            if (SyntaxRuntime.TypeOf(value) is not { } type)
                return value;
            if (type.Form == TypeDeclarationForm.Record)
                return TryFormatRecord(state, value, type, out var recordText) ? recordText : value;
            if (type.Form is not (TypeDeclarationForm.Class or TypeDeclarationForm.Struct))
                return value;
            return TryFormatClass(state, value, type, out var text) ? text : value;
        }

        internal string? FormatOrClrToString(VmState state, object? value) {
            if (value is null)
                throw new NullReferenceException();
            if (RecordRuntime.CollectionTypeName(value) is { } collectionName)
                return collectionName;
            if (SyntaxRuntime.TypeOf(value) is not { } type)
                return value.ToString();
            if (type.Form == TypeDeclarationForm.Record)
                return TryFormatRecord(state, value, type, out var recordText) ? recordText : value.ToString();
            if (type.Form is TypeDeclarationForm.Class or TypeDeclarationForm.Struct)
                return TryFormatClass(state, value, type, out var text) ? text : value.ToString();
            return value.ToString();
        }

        internal string FormatForAppend(VmState state, object? value) {
            if (value is null)
                return "";
            if (RecordRuntime.CollectionTypeName(value) is { } collectionName)
                return collectionName;
            if (SyntaxRuntime.TypeOf(value) is not { } type)
                return value.ToString() ?? "";
            if (type.Form == TypeDeclarationForm.Record)
                return TryFormatRecord(state, value, type, out var recordText) ? recordText! : value.ToString() ?? "";
            if (type.Form is TypeDeclarationForm.Class or TypeDeclarationForm.Struct)
                return TryFormatClass(state, value, type, out var text) ? text! : value.ToString() ?? "";
            return value.ToString() ?? "";
        }

        internal string? FormatBaseRecord(VmState state, object? value, AstTypeDefinition baseType) {
            if (value is null)
                throw new NullReferenceException();
            if (SyntaxRuntime.TypeOf(value) is not { Form: TypeDeclarationForm.Record } runtime)
                return FormatOrClrToString(state, value);
            var entry = GetRecordFormatter(runtime, baseType.Name);
            return entry.Formatter is null ? value.ToString() : entry.Formatter(state, value);
        }

        private bool TryFormatRecord(VmState state, object value, AstTypeDefinition type, out string? text) {
            var entry = GetRecordFormatter(type, null);
            if (entry.Formatter is null) {
                if (entry.Error is VmCompileRejectedException rejected)
                    throw PositionedRecordError(rejected, type);
                text = null;
                return false;
            }
            text = entry.Formatter(state, value);
            return true;
        }

        private static VmCompileRejectedException PositionedRecordError(VmCompileRejectedException error, AstTypeDefinition type) =>
            error.At is not null
                ? error
                : new VmCompileRejectedException(VmCompileRejectedException.ReasonOf(error), error, type.Syntax);

        private RecordFormatterEntry GetRecordFormatter(AstTypeDefinition runtimeType, string? displayName) {
            lock (_gate) {
                var key = (runtimeType, displayName);
                if (_recordFormatters.TryGetValue(key, out var cached))
                    return cached;
                var user = displayName is null ? FindUserToString(runtimeType) : null;
                if (user is not null) {
                    // A refused user ToString is never cached and never falls back to record text.
                    var table = GetToStringTable(runtimeType, user);
                    var entry = new RecordFormatterEntry((state, value) => {
                        var handle = (long)state.Heap.Allocate(value);
                        var word = VmCall.Invoke(state, table[0], handle);
                        return state.Heap.UnsafeGet((int)word) as string ?? "";
                    }, null);
                    _recordFormatters[key] = entry;
                    return entry;
                }
                RecordFormatterEntry synthesized;
                try {
                    var compileCtx = new Context {
                        Mode = _mode,
                        Analysis = _analysis,
                        StaticState = _state,
                        ClosedOwnerType = runtimeType,
                    };
                    var receiverObj = Parameter(typeof(object), "_recordObj");
                    var receiverWord = Parameter(typeof(long), "_recordWord");
                    var body = EmitRecordToString(runtimeType, receiverObj, receiverWord, compileCtx, [], displayName);
                    var heap = compileCtx.HeapLocal;
                    var bound = Block([heap],
                        Assign(heap, Property(compileCtx.State, nameof(VmState.Heap))),
                        body);
                    var compiled = Lambda<Func<VmState, object?, long, string>>(
                        bound, compileCtx.State, receiverObj, receiverWord).Compile();
                    synthesized = new RecordFormatterEntry((state, value) => {
                        var handle = (long)state.Heap.Allocate(value);
                        return compiled(state, value, handle);
                    }, null);
                }
                catch (Exception ex) {
                    synthesized = new RecordFormatterEntry(null, ex);
                }
                _recordFormatters[key] = synthesized;
                return synthesized;
            }
        }

        internal bool CallStructEquals(VmState state, object? value, object? other) {
            if (value is null)
                return other is null;
            if (SyntaxRuntime.TypeOf(value) is not { } type || !StructRuntime.IsStructType(type))
                return object.Equals(value, other);
            var method = FindStructOverride(type, "Equals", parameterCount: 1, objectParameter: true);
            if (method is null)
                return StructRuntime.EqualsObject(value, other);
            var table = GetOverrideTable(type, method, "Equals");
            var receiver = (long)state.Heap.Allocate(value);
            var argument = other is null ? 0L : (long)state.Heap.Allocate(other);
            return VmCall.Invoke(state, table[0], receiver, argument) != 0L;
        }

        internal int CallStructGetHashCode(VmState state, object? value) {
            if (value is null)
                return 0;
            if (SyntaxRuntime.TypeOf(value) is not { } type || !StructRuntime.IsStructType(type))
                return value.GetHashCode();
            var method = FindStructOverride(type, "GetHashCode", parameterCount: 0, objectParameter: false);
            if (method is null)
                return RecordRuntime.GetHashCode(value, type);
            var table = GetOverrideTable(type, method, "GetHashCode");
            var receiver = (long)state.Heap.Allocate(value);
            return unchecked((int)VmCall.Invoke(state, table[0], receiver));
        }

        internal bool CallStructObjectEqualsStatic(VmState state, object? left, object? right) =>
            left is null ? right is null : CallStructEquals(state, left, right);

        private static AstMethodDefinition? FindStructOverride(
            AstTypeDefinition type, string name, int parameterCount, bool objectParameter) {
            foreach (var method in type.Methods.OfType<AstMethodDefinition>()) {
                if (method.IsStatic
                    || !method.DefinitionNode.IsOverride
                    || !string.Equals(method.Name, name, StringComparison.Ordinal)
                    || method.Parameters.Count() != parameterCount
                    || !ReferenceEquals(method.DeclaringTypeDefinition, type))
                    continue;
                if (!objectParameter)
                    return method;
                var parameter = method.Parameters.First().ParameterTypeDefinition;
                if (parameter.GetRuntimeType() == typeof(object))
                    return method;
            }
            return null;
        }

        private Action<VmState>[] GetOverrideTable(AstTypeDefinition runtimeType, AstMethodDefinition method, string label) {
            lock (_gate) {
                var key = (runtimeType, method);
                if (_overrideTables.TryGetValue(key, out var cached))
                    return cached;
                try {
                    var caller = new Context {
                        Mode = _mode,
                        Analysis = _analysis,
                        StaticState = _state,
                        ClosedOwnerType = runtimeType,
                    };
                    var table = TryCompileAstCallable(
                        method.DefinitionNode,
                        method.DefinitionNode.Body!,
                        method.DefinitionNode.Parameters ?? [],
                        caller,
                        instanceSlot: true,
                        rejection: out var rejection,
                        closedOwner: ClosedMemberOwner(runtimeType, method.DeclaringTypeDefinition as AstTypeDefinition));
                    if (table is null) {
                        throw rejection switch {
                            VmCompileRejectedException rejected => rejected,
                            null => new VmCompileRejectedException(
                                $"user {label} on '{runtimeType.Name}' could not be compiled."),
                            _ => new VmCompileRejectedException(
                                $"user {label} on '{runtimeType.Name}' could not be compiled. "
                                + VmCompileRejectedException.ReasonOf(rejection),
                                rejection),
                        };
                    }
                    _overrideTables[key] = table;
                    return table;
                }
                catch (VmCompileRejectedException rejected) {
                    throw PositionedRecordError(rejected, runtimeType);
                }
                catch (Exception ex) {
                    throw new VmCompileRejectedException(
                        $"user {label} on '{runtimeType.Name}' could not be compiled. "
                        + VmCompileRejectedException.ReasonOf(ex),
                        ex,
                        runtimeType.Syntax);
                }
            }
        }

        private bool TryFormatClass(VmState state, object value, AstTypeDefinition type, out string? text) {
            var method = FindUserToString(type);
            if (method is null) {
                text = RecordRuntime.TryClrTypeDisplayName(type);
                return text is not null;
            }
            var table = GetToStringTable(type, method);
            var handle = state.Heap.Allocate(value);
            var word = VmCall.Invoke(state, table[0], (long)handle);
            text = state.Heap.UnsafeGet((int)word) as string ?? "";
            return true;
        }

        private Action<VmState>[] GetToStringTable(AstTypeDefinition runtimeType, AstMethodDefinition method) {
            lock (_gate) {
                if (_compiled.TryGetValue(runtimeType, out var cached))
                    return cached;
                try {
                    var caller = new Context {
                        Mode = _mode,
                        Analysis = _analysis,
                        StaticState = _state,
                        ClosedOwnerType = runtimeType,
                    };
                    var table = TryCompileAstCallable(
                        method.DefinitionNode,
                        method.DefinitionNode.Body!,
                        method.DefinitionNode.Parameters ?? [],
                        caller,
                        instanceSlot: true,
                        rejection: out var rejection,
                        closedOwner: ClosedMemberOwner(runtimeType, method.DeclaringTypeDefinition as AstTypeDefinition));
                    if (table is null) {
                        throw rejection switch {
                            VmCompileRejectedException rejected => rejected,
                            null => new VmCompileRejectedException(
                                $"user ToString on '{runtimeType.Name}' could not be compiled."),
                            _ => new VmCompileRejectedException(
                                $"user ToString on '{runtimeType.Name}' could not be compiled. "
                                + VmCompileRejectedException.ReasonOf(rejection),
                                rejection),
                        };
                    }
                    _compiled[runtimeType] = table;
                    return table;
                }
                catch (VmCompileRejectedException rejected) {
                    throw PositionedRecordError(rejected, runtimeType);
                }
                catch (Exception ex) {
                    throw new VmCompileRejectedException(
                        $"user ToString on '{runtimeType.Name}' could not be compiled. "
                        + VmCompileRejectedException.ReasonOf(ex),
                        ex,
                        runtimeType.Syntax);
                }
            }
        }

        private static AstMethodDefinition? FindUserToString(AstTypeDefinition type) {
            if (type.Form == TypeDeclarationForm.Record) {
                if (DeclaredUserToString(type) is { } own)
                    return own;
                for (var current = type.BaseType as AstTypeDefinition;
                     current is not null && current.Form == TypeDeclarationForm.Record;
                     current = current.BaseType as AstTypeDefinition) {
                    var inherited = DeclaredUserToString(current);
                    if (inherited is not null)
                        return inherited.DefinitionNode.IsSealed ? inherited : null;
                }
                return null;
            }
            for (var current = type; current is not null; current = current.BaseType as AstTypeDefinition) {
                if (current.Form is not (TypeDeclarationForm.Class or TypeDeclarationForm.Struct))
                    break;
                if (DeclaredUserToString(current) is { } method)
                    return method;
            }
            return null;
        }

        private static AstMethodDefinition? DeclaredUserToString(AstTypeDefinition type) =>
            type.Methods.OfType<AstMethodDefinition>().FirstOrDefault(m =>
                !m.IsStatic
                && m.DefinitionNode.IsOverride
                && string.Equals(m.Name, "ToString", StringComparison.Ordinal)
                && m.Parameters.Count() == 0
                && ReferenceEquals(m.DeclaringTypeDefinition, type)
                && HasExecutableBody(m.DefinitionNode.Body));
    }

    /// <summary>Builds a new object[] from a CLR array/enumerable expression, converting tagged
    /// record elements to their runtime ToString and Syntax collection elements to their type name.</summary>
    private static Expression EmitConcatArrayTransform(Expression sourceObject, Context ctx) {
        var src = Variable(typeof(object[]), "_concatSrc");
        var dst = Variable(typeof(object[]), "_concatDst");
        var index = Variable(typeof(int), "_concatIndex");
        var breakLabel = Label("_concatBreak");
        var loop = Loop(
            Block(typeof(void),
                IfThen(GreaterThanOrEqual(index, ArrayLength(src)), Break(breakLabel)),
                Assign(ArrayAccess(dst, index),
                    EmitRuntimeRecordStringOrSelf(ArrayAccess(src, index), ctx)),
                Assign(index, Add(index, Constant(1)))),
            breakLabel);
        return Block([src, dst, index],
            Assign(src, Convert(sourceObject, typeof(object[]))),
            Assign(dst, Condition(
                Equal(src, Constant(null, typeof(object[]))),
                NewArrayInit(typeof(object)),
                NewArrayBounds(typeof(object), ArrayLength(src)))),
            Assign(index, Constant(0)),
            IfThen(NotEqual(src, Constant(null, typeof(object[]))), loop),
            dst);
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
