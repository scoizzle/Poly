using System.Linq.Expressions;
using System.Reflection;
using System.Threading;

using Poly.Interpretation.Analysis;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using ParameterModifier = Poly.AbstractSyntax.Nodes.ParameterModifier;

namespace Poly.Interpretation.Vm.Abi;

public static partial class AbiEmitter {

    /// <summary>
    /// A call's ring outcome, the one convention every invocation path uses: a value is
    /// converted by its CLR type — an inline word, an IEEE bit pattern, or a heap handle —
    /// and a <c>void</c> call leaves <c>0L</c>, so the slot the caller reserved is always
    /// written. <paramref name="returnType"/> is null when analysis could not resolve it;
    /// the runtime codec then classifies the boxed value.
    /// </summary>
    private static Expression EmitResult(Expression call, Type? returnType, Context ctx) =>
        returnType == typeof(void)
            ? Block(call, Constant(0L))
            : RingCodec.ToFrame(call, returnType ?? call.Type, ctx.HeapLocal);

    private static readonly MethodInfo GuidNewGuidInfo =
        typeof(Guid).GetMethod(nameof(Guid.NewGuid))!;

    /// <summary>
    /// Invoke: for Lambda targets, compile the body inline (no separate delegate).
    /// </summary>
    private static Expression EmitInvoke(Invoke invoke, Context ctx) {
        // An AST callee's body is compiled into the caller's frame (TryCompileAstCallable), so this
        // recursion follows the whole invoke chain (#1115). The depth is counted there; the probe this
        // call used to make could not stop a chain the compile thread's stack was already too small for.
        // Handle Invoke(Member(instance, "Method"), args) — resolve the method
        // and call it directly via CLR reflection, bypassing full lambda handling.
        if (invoke.Delegate is Member member) {
            // Set when an AST method body fails to compile and the call falls through to
            // name dispatch, so the runtime failure can name the compile reject.
            string? astBodyReject = null;
            Exception? astBodyRejection = null;
            // The invoke carries the overload match. The member node keeps the
            // first same-named member, which is the wrong MethodInfo when the
            // callee is overloaded.
            var resolved = ctx.ResolvedInvokeMember(invoke)
                ?? ctx.ResolvedMember(member);
            var method = resolved as ITypeMethod;
            if (method is not null) {
                if (TryEmitRecordVirtualInvoke(method, invoke, member, ctx) is { } recordInvoke)
                    return recordInvoke;
                var methodInfo = (method as ClrMethod)?.MethodInfo;
                if (methodInfo is not null) {
                    // Generated C# mints ids with Guid.CreateVersion7(); the simulator keeps its existing
                    // minting behavior (Guid.NewGuid) so simulation outcomes do not change.
                    if (methodInfo.DeclaringType == typeof(Guid)
                        && string.Equals(methodInfo.Name, nameof(Guid.CreateVersion7), StringComparison.Ordinal))
                        methodInfo = GuidNewGuidInfo;
                    if (TryEmitSyntaxEnumIsDefined(invoke, methodInfo, ctx) is { } syntaxEnumCheck)
                        return syntaxEnumCheck;
                    var receiver = ctx.OpenRing();
                    // Compile instance (for instance methods) or null (for static)
                    bool isStatic = method.LifetimeModifier == LifetimeModifier.Static;
                    int instanceSlot = -1;
                    if (!isStatic) {
                        if (IsTypeNameReceiver(member.Value, ctx))
                            throw new InvalidOperationException(
                                $"Instance method '{member.MemberName}' cannot be invoked on a type name.");
                        instanceSlot = receiver.Add(CompileMemberReceiver(member.Value, ctx));
                    }

                    var methodParams = methodInfo.GetParameters();

                    // Compile arguments — track actual result slots. A Lambda passed
                    // to a delegate/Expression<D> parameter is not a VM closure value:
                    // it becomes a nested CLR lambda and is emitted straight into the
                    // call argument (see DirectVmAbiEmitter.LambdaBridge.cs). A bridged
                    // argument contributes a prelude step but no ring slot.
                    var args = ctx.OpenRing();
                    int[] argSlots = new int[invoke.Arguments.Length];
                    var bridgeArgs = new Expression?[invoke.Arguments.Length];
                    for (int i = 0; i < invoke.Arguments.Length; i++) {
                        var parameterType = CallParameterType(invoke, i, ctx.Analysis);
                        if (TryBuildLambdaBridgeArgument(
                                invoke.Arguments[i], parameterType, ctx,
                                out var bridgePrelude, out var bridgeArgument)) {
                            args.AddUncounted(bridgePrelude);
                            bridgeArgs[i] = bridgeArgument;
                            continue;
                        }
                        argSlots[i] = args.Add(CompileValue(invoke.Arguments[i], ctx));
                    }
                    int slot = args.Base + args.Count;
                    ctx.RingDepth = slot + 1;

                    var methodArgs = new Expression[methodParams.Length];
                    if (TryPackEnumerableArgs(methodParams, invoke, argSlots, ctx, out var packed)) {
                        methodArgs[0] = methodInfo.DeclaringType == typeof(string)
                            && methodInfo.Name == "Concat"
                            && methodParams[0].ParameterType == typeof(object[])
                            ? EmitStringConcatParamsArray(invoke, argSlots, ctx)
                            : packed;
                    }
                    else {
                        for (int i = 0; i < methodParams.Length; i++) {
                            if (i >= invoke.Arguments.Length) {
                                // Omitted optional: the default, not a ring slot (a scalar there is not a handle).
                                methodArgs[i] = MissingClrArgument(methodParams[i]);
                                continue;
                            }
                            if (bridgeArgs[i] is { } bridgeArgument) {
                                methodArgs[i] = bridgeArgument;
                                continue;
                            }
                            methodArgs[i] = ClrCallArgument(argSlots[i], invoke.Arguments[i], methodParams[i].ParameterType, methodInfo, isStatic, i, ctx);
                        }
                    }

                    Expression callExpr;
                    Expression? receiverObjectExpr = null;
                    if (isStatic) {
                        callExpr = Call(null, methodInfo, methodArgs);
                    }
                    else {
                        var declaringType = methodInfo.DeclaringType!;
                        var receiverClr = ctx.ClrTypeOf(member.Value) ?? declaringType;
                        receiverObjectExpr = MemberReceiver(member.Value, ctx.RingVar(instanceSlot), receiverClr, declaringType, ctx);
                        callExpr = Call(receiverObjectExpr, methodInfo, methodArgs);
                    }
                    callExpr = WrapStructValueClrCall(
                        methodInfo, isStatic, member.Value is BaseConstructorInvocationNode,
                        receiverObjectExpr, methodArgs, callExpr, ctx);

                    // Build the full expression sequence: instance → args → call → result
                    var fullBody = new List<Expression>();
                    fullBody.AddRange(receiver.Steps);
                    fullBody.AddRange(args.Steps);

                    // A null heap receiver (unset DateOnly/DateTime) must not NRE inside AddDays.
                    if (!isStatic) {
                        var guard = ClrMethodReceiverGuard(member.Value, ctx.RingVar(instanceSlot), methodInfo, ctx);
                        if (guard is not null)
                            fullBody.Add(guard);
                    }

                    fullBody.Add(Assign(ctx.RingVar(slot),
                        EmitResult(callExpr, methodInfo.ReturnType, ctx)));
                    return Block(fullBody);
                }

                if (method is AstMethodDefinition astMethod && HasExecutableBody(astMethod.DefinitionNode.Body)) {
                    if (IsInterfaceDefinition(astMethod.DeclaringTypeDefinition))
                        return EmitInterfaceDispatch(invoke, member, astMethod, (AstTypeDefinition)astMethod.DeclaringTypeDefinition, ctx);
                    var asyncReturn = AsyncReturnType(astMethod);
                    // C# rejects `await` in a method that is not `async` with a Task return type.
                    // Reject it here so the failure is a deterministic compile reject, not a
                    // fall-through to a CLR lookup of the same name.
                    if (asyncReturn is null && ContainsAwait(astMethod.DefinitionNode.Body!))
                        throw new VmCompileRejectedException(
                            $"method '{astMethod.Name}' contains 'await' but is not an async method returning Task or Task<T>.");
                    var iteratorElement = IteratorElementType(astMethod, ctx);
                    var table = TryCompileAstCallable(
                        astMethod.DefinitionNode,
                        astMethod.DefinitionNode.Body!,
                        astMethod.DefinitionNode.Parameters ?? [],
                        ctx,
                        instanceSlot: !astMethod.IsStatic,
                        rejection: out var rejection,
                        asyncReturn: asyncReturn,
                        iteratorElement: iteratorElement,
                        closedOwner: ClosedCallOwner(astMethod.DeclaringTypeDefinition as AstTypeDefinition, ctx, invoke),
                        closedMethod: astMethod.DefinitionNode.GenericParameters is { Count: > 0 } ? astMethod : null);
                    if (table is not null)
                        return EmitAstInvoke(invoke, member, astMethod, table, ctx, iteratorElement);
                    // The body exists and resolved to this AST method, so a name-dispatched
                    // fallback can only be right on an instance that is not ours to shape.
                    // `new T()` is the VM's own dictionary, which has no such method: emit
                    // nothing and reject here, while the reason is still in hand, rather
                    // than fail at runtime naming the storage type.
                    if (IsVmConstructedInstance(member.Value, ctx))
                        throw WrappedBodyRejection(
                            $"AST method '{astMethod.Name}' has no compilable body and "
                            + "its receiver is an instance the VM constructs, so there is no host method to "
                            + $"dispatch to. {Reason(rejection)}", rejection, invoke);
                    // `this` in a module body is that same dictionary: an AST method that resolved on
                    // it and did not compile is reported as its own compile failure, never as a
                    // missing host method (an action wrapper calls its `__BodyOf` method through here).
                    // Behaviour change (L-03b): a caller of an action whose body cannot compile now fails
                    // to compile too, where it used to run until the call site was reached; strictly more
                    // fail-closed. T-09 makes such bodies compile.
                    if (member.Value is ThisReference && rejection is not null)
                        throw WrappedBodyRejection(VmCompileRejectedException.ReasonOf(rejection), rejection, invoke);
                    astBodyReject = rejection is null ? null : Reason(rejection);
                    astBodyRejection = rejection;
                }
                else if (method is AstMethodDefinition interfaceMethod
                    && interfaceMethod.DeclaringTypeDefinition is AstTypeDefinition { Form: TypeDeclarationForm.Interface } interfaceType) {
                    return EmitInterfaceDispatch(invoke, member, interfaceMethod, interfaceType, ctx);
                }
            }

            // ITypeMethod without MethodInfo, or Member that analysis did not
            // resolve as a method: live instance by name+arity, then
            // InvokeNamed(string, object?[]). Fail-closed inside InvokeInstanceMethod.
            // `astBodyReject` is set when we get here because an AST method body failed,
            // so the failure can name that reason instead of only the receiver's type.
            if (IsTypeNameReceiver(member.Value, ctx))
                throw new InvalidOperationException(
                    $"Member '{member.MemberName}' on a type name is not a resolved static method.");
            // A lambda quoted at this call's Expression<> parameter has no closure to pass by name; the body's own
            // reject is why the call came here, so it is the reason to name.
            if (astBodyReject is not null) {
                foreach (var argument in invoke.Arguments) {
                    if (argument is Lambda quoted && ctx.QuoteOnlyLambdas.Contains(quoted))
                        throw new VmCompileRejectedException(
                            $"AST method '{member.MemberName}' has no compilable body, so the call is dispatched by name, "
                            + $"which cannot pass a lambda quoted for its Expression<> parameter: {astBodyReject}.");
                }
            }

            var astReceiver = ctx.OpenRing();
            var astInstanceSlot = astReceiver.AddValue(CompileMemberReceiver(member.Value, ctx));

            var astArgs = ctx.OpenRing();
            var astArgSlots = new Value[invoke.Arguments.Length];
            for (int i = 0; i < invoke.Arguments.Length; i++)
                astArgSlots[i] = astArgs.AddValue(CompileValue(invoke.Arguments[i], ctx));

            var astInstanceObj = MemberReceiver(
                member.Value, astInstanceSlot.Read, ctx.ClrTypeOf(member.Value), typeof(object), ctx);
            var argObjs = new Expression[invoke.Arguments.Length];
            for (int i = 0; i < invoke.Arguments.Length; i++) {
                // An argument the emitter cannot place is a compile error, not a handle.
                bool scalar = RingCodec.IsStackScalar(invoke.Arguments[i], ctx.Analysis);
                argObjs[i] = scalar
                    ? ScalarArgument(astArgSlots[i].Read, ctx.ClrTypeOf(invoke.Arguments[i]), ctx)
                    : Call(ctx.HeapLocal, HeapUnsafeGet,
                        Convert(astArgSlots[i].Read, typeof(int)));
            }

            var invokeCall = WrapFallbackCollectionResult(Call(
                null,
                InvokeInstanceMethodInfo,
                astInstanceObj,
                Constant(member.MemberName),
                NewArrayInit(typeof(object), argObjs),
                Constant(astBodyRejection, typeof(Exception)),
                Constant(invoke, typeof(Node))), method);

            var astSlot = ctx.Reserve();
            ctx.RingDepth = astSlot.RingSlot + 1;
            var astBody = new List<Expression>(astArgs.Count + 4);
            astBody.AddRange(astReceiver.Steps);
            astBody.AddRange(astArgs.Steps);
            var unsetReceiver = UnsetReceiverGuard(member.Value, astInstanceSlot.Read, ctx);
            if (unsetReceiver is not null)
                astBody.Add(unsetReceiver);

            // The declared return type is the only one a name-dispatched call has; an
            // unresolved member leaves the value to the runtime codec.
            var returnClr = method?.MemberTypeDefinition.GetRuntimeType();
            bool isVoid = method is not null
                && (returnClr == typeof(void)
                    || string.Equals(method.MemberTypeDefinition.Name, "void", StringComparison.Ordinal));
            astBody.Add(Assign(astSlot.Read,
                EmitResult(invokeCall, isVoid ? typeof(void) : returnClr, ctx)));
            return Block(astBody);
        }

        if (invoke.Delegate is Lambda lambda) {
            RejectAsyncLambda(lambda);
            if (invoke.Arguments.Length > 0 && invoke.Arguments.Length != lambda.Parameters.Count)
                throw new VmCompileRejectedException(
                    $"lambda has {lambda.Parameters.Count} parameter(s) but invoke has {invoke.Arguments.Length} argument(s).");
            var ownParams = new HashSet<Parameter>(lambda.Parameters, ReferenceEqualityComparer.Instance);
            DeclareFreeParameters(lambda.Body, ctx, ownParams);
            foreach (var arg in invoke.Arguments) {
                if (arg is Parameter p && !ownParams.Contains(p) && ownParams.All(op => op.Name != p.Name))
                    if (!ctx.TryGetParameterSlot(p, out _))
                        ctx.DeclareParameter(p);
            }

            // Compile the body in the caller's context so captured Variables
            // read/write the same upvalue cells as the enclosing frame.
            // Skip when the lambda has parameters but Invoke has no argument
            // expressions (SetArgs pattern): those parameters live in
            // value-stack slots and need ParamSlotOffset/FramePos setup from
            // the frame path so locals don't overwrite them on EmitScopeStores.
            if (!(lambda.Parameters.Count > 0 && invoke.Arguments.Length == 0)) {
                return EmitInlineInvoke(lambda, invoke, ctx);
            }

            // A lambda whose parameters are seeded by SetArgs: compile its body inline
            // in a frame parked at the current SP. Explicit arguments take the
            // EmitInlineInvoke path above, so this branch never pushes a header or
            // argument slots of its own.
            ctx.PushScope();
            int savedNextParamSlot = ctx.SaveAndResetParamSlots();
            foreach (var param in lambda.Parameters)
                ctx.DeclareParameter(param);
            int saveDepth = ctx.RingDepth;

            var preBody = new List<Expression>();   // before inline body
            var postBody = new List<Expression>();  // after inline body
            var spProp = Property(Property(ctx.State, "Stack"), "StackPointer");

            using var callSpLease = ctx.LeaseHelper(typeof(int), "_callSp");
            using var callerFramePosLease = ctx.LeaseHelper(typeof(int), "_callerFp");
            var callSp = callSpLease.Local;
            var callerFramePos = callerFramePosLease.Local;
            preBody.Add(Assign(callSp, spProp));
            // SetArgs seeded the arguments at slots[callSp + index]; the frame pointer
            // is that first slot, so parameters resolve at FP + index. The caller's
            // frame pointer is restored below, as VmCall.Invoke restores it after a call.
            preBody.Add(Assign(callerFramePos, ctx.FramePosLocal));
            preBody.Add(Assign(ctx.FramePosLocal, callSp));

            int savedParamOffset = ctx.ParamSlotOffset;
            ctx.ParamSlotOffset = 0;
            // SetArgs seeds the parameters into slots[callSp..]; reserve those slots so a
            // body local (written by EmitScopeStores) cannot overwrite a parameter.
            ctx.ReserveFrameSlots(lambda.Parameters.Count);

            // Compile lambda body inline — leaves result on ring
            var bodyExpr = WithoutCatch(ctx, () => CompileValue(lambda.Body, ctx));
            int bodyResultSlot = ctx.RingDepth - 1;
            preBody.Add(bodyExpr);
            // No copy-out is needed: the body's block allocates from saveDepth upward
            // and every emitter rewinds only to its own region base (the lowest is
            // RingDepth = ring.Base inside an index access), so the caller's slots below
            // saveDepth are never targets. The result belongs in the caller's first free
            // slot, and moves only when it did not already land there.
            ctx.RingDepth = saveDepth + 1;
            // The caller's slot below `saveDepth` is a word, so a typed body result is
            // converted once here rather than left as a typed local nobody reports.
            if (bodyResultSlot != saveDepth
                || RingCodec.IsTypedSlot(RingCodec.SlotTypeOf(bodyExpr.ClrType)))
                postBody.Add(Assign(ctx.RingVar(saveDepth),
                    ctx.RingWord(bodyResultSlot, bodyExpr.ClrType)));
            postBody.Add(Assign(ctx.FramePosLocal, callerFramePos));
            // The block must end on its value: its own type is what the caller reports as
            // the result's representation, and the frame restore above is an int.
            postBody.Add(ctx.RingVar(saveDepth));

            ctx.ParamSlotOffset = savedParamOffset;  // restore
            ctx.RestoreParamSlots(savedNextParamSlot);  // restore outer param slot counter
            ctx.PopScope();
            return Block(preBody.Concat(postBody));
        }

        if (invoke.Delegate is Poly.AbstractSyntax.Nodes.Variable or Poly.AbstractSyntax.Nodes.Parameter)
            return EmitInvokeIndirect(invoke, ctx);

        if (invoke.Delegate is TypeReference { TypeName: "nameof" })
            throw new VmCompileRejectedException(
                "'nameof' was not folded to a constant.");

        throw new VmCompileRejectedException(
            $"Invoke target must be a member, lambda, or stored closure, got {invoke.Delegate.GetType().Name}.");
    }

    /// <summary>
    /// Packs N compiled arguments into a <c>string[]</c> (or element array) when
    /// the callee takes a single array / <see cref="IEnumerable{T}"/> parameter.
    /// Used for flattened <c>String.Concat</c>.
    /// </summary>
    private static bool TryPackEnumerableArgs(
        ParameterInfo[] methodParams,
        Invoke invoke,
        int[] argSlots,
        Context ctx,
        out Expression packed) {
        packed = null!;
        if (methodParams.Length != 1 || invoke.Arguments.Length <= 1)
            return false;
        var paramType = methodParams[0].ParameterType;
        Type? elementType = paramType.IsArray
            ? paramType.GetElementType()
            : paramType.IsGenericType && paramType.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                ? paramType.GetGenericArguments()[0]
                : null;
        if (elementType is null)
            return false;
        var elems = new Expression[invoke.Arguments.Length];
        for (var i = 0; i < invoke.Arguments.Length; i++)
            elems[i] = RingCodec.ToClr(ctx.RingVar(argSlots[i]), elementType, invoke.Arguments[i], ctx.Analysis, ctx.HeapLocal);
        packed = NewArrayInit(elementType, elems);
        return true;
    }

    private static bool IsCharCollection(Node argument, Context ctx) {
        var type = ctx.Analysis?.GetResolvedType(ctx.Analysis.GetNodeReplacement(argument) ?? argument);
        return type switch {
            AstCollectionTypeDefinition collection
                => collection.ElementType.TryGetRuntimeType(out var element) && element == typeof(char),
            ClrTypeDefinition { RuntimeType: { IsArray: true } array }
                => array.GetElementType() == typeof(char),
            ClrTypeDefinition { RuntimeType: { IsGenericType: true } generic }
                when generic.GetGenericTypeDefinition() == typeof(List<>)
                => generic.GetGenericArguments()[0] == typeof(char),
            _ => false,
        };
    }

    private static bool IsDefinitelyNonSyntaxValue(Node argument, Context ctx) {
        var type = ctx.Analysis?.GetResolvedType(ctx.Analysis.GetNodeReplacement(argument) ?? argument);
        return type is ClrTypeDefinition clr
            && (clr.RuntimeType.IsValueType || clr.RuntimeType == typeof(string));
    }

    /// <summary>Builds the object[] for a params-expanded <c>string.Concat</c> call,
    /// converting each argument with its static type: char collections become their
    /// characters, tagged Syntax values their runtime string, and others stay CLR values.</summary>
    private static Expression EmitStringConcatParamsArray(Invoke invoke, int[] argSlots, Context ctx) {
        var elems = new Expression[invoke.Arguments.Length];
        for (int i = 0; i < invoke.Arguments.Length; i++) {
            var argument = invoke.Arguments[i];
            if (IsCharCollection(argument, ctx)) {
                var raw = RecordWordToObject(argument, ctx.RingVar(argSlots[i]), ctx);
                elems[i] = Convert(Call(RecordCharCollectionToStringInfo, Convert(raw, typeof(object))), typeof(object));
            }
            else {
                var raw = RingCodec.ToClr(ctx.RingVar(argSlots[i]), typeof(object), argument, ctx.Analysis, ctx.HeapLocal);
                elems[i] = Convert(EmitRuntimeRecordStringOrSelf(raw, ctx), typeof(object));
            }
        }
        return NewArrayInit(typeof(object), elems);
    }

    private static readonly MethodInfo StringConcatObjectArrayInfo =
        Ref.Method((Expression<Func<object?[], string>>)(parts => string.Concat(parts)));

    /// <summary>
    /// Interpolated string: <c>$"lit{hole}lit"</c>. Lowered to a single
    /// <c>string.Concat(object[])</c> call over the interleaved literals and holes.
    /// Literals become compile-time string constants; each hole is read from its ring
    /// slot and boxed as an object using its value representation — a scalar hole is
    /// converted by its CLR type, never mistaken for a heap handle the way
    /// <c>RingCodec.ToClr(..., typeof(object))</c> would (object is not a scalar kind).
    /// </summary>
    private static Expression EmitInterpolatedString(InterpolatedString node, Context ctx) {
        var parts = new List<Expression>(node.Literals.Count + node.Holes.Count);
        var seq = new List<Expression>();
        for (var i = 0; i < node.Literals.Count; i++) {
            parts.Add(Constant(node.Literals[i], typeof(object)));
            if (i >= node.Holes.Count)
                continue;
            var hole = node.Holes[i];
            var holeRing = ctx.OpenRing();
            var holeSlot = holeRing.AddValue(CompileValue(hole, ctx));
            parts.Add(HoleToClrObject(hole, holeSlot.Read, ctx));
            seq.AddRange(holeRing.Steps);
        }

        int slot = ctx.AllocSlot();
        ctx.RingDepth = slot + 1;
        var concat = Call(null, StringConcatObjectArrayInfo, NewArrayInit(typeof(object), parts));
        var handle = Call(ctx.HeapLocal, HeapAllocate, Convert(concat, typeof(object)));
        seq.Add(Assign(ctx.RingVar(slot), Convert(handle, typeof(long))));
        return Block(seq);
    }

    /// <summary>
    /// Boxes a hole's ring value as a CLR object for <c>string.Concat</c>. The
    /// representation metadata decides: scalars and bools are converted by their CLR
    /// type (double from IEEE bits, bool from 0/1, ints via their own widening), and
    /// references / non-long value types are read from the heap. A null hole reads
    /// the reserved handle 0 as null, which Concat renders as the empty string.
    /// </summary>
    private static Expression HoleToClrObject(Node hole, Expression ringVal, Context ctx) {
        var (kind, clrType) = ctx.RepresentationOf(hole);
        if (clrType is null) {
            if (kind is ValueRepresentationKind.StackScalar)
                clrType = typeof(long);
            else if (kind is ValueRepresentationKind.HeapRef) {
                var heapHole = Convert(
                    Call(ctx.HeapLocal, HeapUnsafeGet, Convert(ringVal, typeof(int))), typeof(object));
                return EmitRuntimeRecordStringOrSelf(heapHole, ctx);
            }
            else
                throw new VmCompileRejectedException(
                    $"interpolation hole '{hole}' has no value representation.");
        }
        var clrHole = Convert(RingCodec.ToClr(ringVal, clrType, hole, ctx.Analysis, ctx.HeapLocal), typeof(object));
        return clrType.IsValueType ? clrHole : EmitRuntimeRecordStringOrSelf(clrHole, ctx);
    }

    private static Expression EmitInvokeIndirect(Invoke invoke, Context ctx) {
        if (ctx.Analysis is { } analysis
            && StoredLambdaBinding.TryGet(analysis, invoke.Delegate, out var stored)
            && stored is not null) {
            RejectAsyncLambda(stored.Lambda);
            if (invoke.Arguments.Length != stored.Lambda.Parameters.Count)
                throw new VmCompileRejectedException(
                    $"lambda has {stored.Lambda.Parameters.Count} parameter(s) but invoke has {invoke.Arguments.Length} argument(s).");
        }
        var ring = ctx.OpenRing();
        var targetSlot = ring.AddValue(CompileValue(invoke.Delegate, ctx));
        var argSlots = new Value[invoke.Arguments.Length];
        for (int i = 0; i < invoke.Arguments.Length; i++)
            argSlots[i] = ring.AddValue(CompileValue(invoke.Arguments[i], ctx));
        var argInits = new Expression[invoke.Arguments.Length];
        for (int i = 0; i < invoke.Arguments.Length; i++)
            argInits[i] = argSlots[i].Read;
        var outSlot = ctx.Reserve();
        ctx.RingDepth = outSlot.RingSlot + 1;
        var call = Assign(outSlot.Read,
            Call(null, InvokeHeapClosureInfo,
                ctx.State,
                targetSlot.Read,
                ctx.FunctionTableExpr!,
                NewArrayInit(typeof(long), argInits)));
        return ring.Then(call);
    }

    private static long InvokeHeapClosure(VmState state, long handle, Action<VmState>[] table, long[] args) {
        if (handle <= 0)
            throw new InvalidOperationException("VM: invoke of null.");
        var obj = state.Heap.UnsafeGet((int)handle);
        if (obj is not object[] closure || closure.Length < 1 || closure[0] is not long idxL)
            throw new InvalidOperationException("VM: invoke target is not a closure.");
        for (int u = 1; u < closure.Length; u++) {
            if (closure[u] is not long[] { Length: >= 1 })
                throw new InvalidOperationException("VM: closure upvalue is not a cell.");
        }
        int idx = (int)idxL;
        if ((uint)idx >= (uint)table.Length || table[idx] is null)
            throw new InvalidOperationException("VM: invalid closure index.");

        return VmCall.Invoke(state, table[idx], args, (int)handle);
    }

    /// <summary>Inline a small lambda with no captures and a single-expression body.
    /// Skips frame push, closure allocation, and ring save/restore — compiles
    /// arguments directly to the ring and maps parameter reads to argument slots.</summary>
    private static Expression EmitInlineInvoke(Lambda lambda, Invoke invoke, Context ctx) {
        RejectAsyncLambda(lambda);
        // Compile every argument before mapping any parameter: an argument
        // expression belongs to the caller's scope, so it must not see this
        // lambda's parameter names.
        var ring = ctx.OpenRing();
        int[] argSlots = new int[invoke.Arguments.Length];
        for (int i = 0; i < invoke.Arguments.Length; i++)
            argSlots[i] = AddConvertedArgument(
                ring, invoke.Arguments[i], ParameterClrType(lambda.Parameters[i], ctx), ctx);
        ctx.PushInlineParameters();
        for (int i = 0; i < invoke.Arguments.Length; i++)
            ctx.MapInlineParameter(lambda.Parameters[i], argSlots[i]);
        var bodyExpr = WithoutCatch(ctx, () => CompileValue(lambda.Body, ctx));
        ctx.PopInlineParameters();
        return ring.Then(bodyExpr);
    }

    /// <summary>Compile one lambda call argument into the next ring slot, converting it to the parameter's
    /// declared CLR type through the one boundary helper when the representations differ.</summary>
    private static int AddConvertedArgument(
        Context.RingRegion ring, Node argument, Type? parameterClr, Context ctx) {
        int slot = ring.Add(CompileValue(argument, ctx));
        if (LambdaArgumentNeedsConversion(argument, parameterClr, ctx))
            ring.AddUncounted(Assign(ctx.RingVar(slot),
                ConvertLambdaArgument(argument, ctx.RingVar(slot), parameterClr!, ctx)));
        return slot;
    }

    private static bool LambdaArgumentNeedsConversion(Node argument, Type? parameterClr, Context ctx) {
        if (parameterClr is null
            || argument is Constant { Value: null }
            || argument is Lambda
            || ctx.StaticClrTypeOf(argument) is not { } sourceClr
            || sourceClr == parameterClr)
            return false;
        if (ctx.Analysis?.TypeSystem is not { } system)
            return false;
        var sourceDef = system.ClrDefinitionOf(sourceClr);
        var targetDef = system.ClrDefinitionOf(parameterClr);
        return sourceDef is not null && targetDef is not null
            && ConversionRules.Classify(
                system, sourceDef, targetDef, explicitAllowed: false,
                ConversionRules.ConstantValueOf(ctx.Analysis, argument)).Exists;
    }

    private static Expression ConvertLambdaArgument(
        Node argument, Expression ringWord, Type parameterClr, Context ctx) {
        var sourceClr = ctx.StaticClrTypeOf(argument)
            ?? throw new VmCompileRejectedException(
                $"cannot resolve the type of lambda argument '{argument}'.", at: argument);
        return ConvertRingWord(
            ringWord, sourceClr, parameterClr, argument, ctx, explicitAllowed: false, frameWord: true);
    }

    /// <summary>
    /// Recursively collect all Lambda nodes from an AST subtree.
    /// </summary>
    private static bool UsesReceiver(Node node) {
        if (node is ThisReference or BaseConstructorInvocationNode)
            return true;
        foreach (var child in node.Children)
            if (UsesReceiver(child))
                return true;
        return false;
    }

    /// <summary>A stored lambda tree is admitted only when every lambda in it has no
    /// receiver or free-binding capture; an uncalled method never reaches the per-method
    /// validation, so the table collector must apply the same filter before indexing.</summary>
    private static bool AdmissibleStoredLambdaTree(Node body, Lambda lambda, AnalysisResult analysis) {
        if (UsesReceiver(lambda.Body) || FindBodyCaptures(lambda, analysis).Count > 0)
            return false;
        foreach (var nested in DescendantLambdas(lambda.Body)) {
            if (!IsStoredTypedParameterlessLambda(body, nested)
                || !AdmissibleStoredLambdaTree(body, nested, analysis))
                return false;
        }
        return true;
    }

    private static List<Lambda> CollectBodyLambdas(Node body) {
        var result = new List<Lambda>();
        void Visit(Node node) {
            if (node is Lambda lambda) {
                result.Add(lambda);
                Visit(lambda.Body);
                return;
            }
            foreach (var child in node.Children)
                Visit(child);
        }
        Visit(body);
        return result;
    }

    private static IEnumerable<Lambda> DescendantLambdas(Node node) {
        foreach (var child in node.Children) {
            if (child is Lambda lambda)
                yield return lambda;
            foreach (var nested in DescendantLambdas(child))
                yield return nested;
        }
    }

    /// <summary>A parameterless lambda stored through a typed delegate declaration inside an
    /// AST method body has a self-contained frame entry in the program's lambda table.</summary>
    internal static bool IsStoredTypedParameterlessLambda(Node body, Lambda lambda) {
        if (lambda.Parameters.Count != 0)
            return false;
        var found = false;
        void Visit(Node node) {
            if (found)
                return;
            if (node is Assignment assignment) {
                var value = assignment.Value;
                while (value is NullForgiving { Operand: { } operand })
                    value = operand;
                if (value is Lambda direct && ReferenceEquals(direct, lambda)
                    && assignment.Destination is Variable { DeclaredType: not null }) {
                    found = true;
                    return;
                }
                if (value is TypeCast { Operand: Lambda candidate } && ReferenceEquals(candidate, lambda)) {
                    found = true;
                    return;
                }
            }
            foreach (var child in node.Children)
                Visit(child);
        }
        Visit(body);
        return found;
    }

    /// <summary>A lambda an <see cref="Invoke"/> names as its delegate is emitted in the
    /// caller's frame, never materialized as a closure, so it needs no function-table entry.
    /// </summary>
    private static void CollectInlineInvokedLambdas(Node node, HashSet<Lambda> result) {
        if (node is Invoke { Delegate: Lambda inlined })
            result.Add(inlined);
        foreach (var child in node.Children) {
            CollectInlineInvokedLambdas(child, result);
        }
    }

    /// <summary>
    /// The CLR type of the parameter that receives argument <paramref name="index"/> of <paramref name="call"/>: of the
    /// resolved CLR method, the resolved module method with a body, or the module constructor. Null when the call resolves
    /// to none of them, the CLR method has no <see cref="MethodInfo"/>, or the index is past the parameter list. The one
    /// answer to where a lambda argument is quoted: <see cref="EmitInvoke"/>, <see cref="EmitAstArguments"/> and
    /// <see cref="CollectQuoteOnlyLambdas"/> all read it.
    /// </summary>
    private static Type? CallParameterType(Node call, int index, AnalysisResult? analysis) {
        if (analysis is null || index < 0)
            return null;
        var resolved = call switch {
            Invoke { Delegate: Member member } invoke => analysis.GetResolvedMember(invoke) ?? analysis.GetResolvedMember(member),
            New created => analysis.GetResolvedMember(created),
            _ => null
        };
        return resolved switch {
            ClrMethod { MethodInfo: { } method } when call is Invoke =>
                method.GetParameters() is var parameters && index < parameters.Length ? parameters[index].ParameterType : null,
            AstMethodDefinition astMethod when call is Invoke && HasExecutableBody(astMethod.DefinitionNode.Body) =>
                AstParameterType(astMethod.DefinitionNode.Parameters, index, analysis),
            AstConstructorDefinition constructor when call is New =>
                AstParameterType(constructor.Definition.Parameters, index, analysis),
            _ => null
        };
    }

    private static Type? AstParameterType(IReadOnlyList<Parameter>? parameters, int index, AnalysisResult analysis) =>
        parameters is not null && index < parameters.Count ? ParameterClrType(parameters[index], analysis) : null;

    /// <summary>
    /// The lambdas the bridge quotes and the main emitter never compiles (T-19b): every occurrence is a direct argument of
    /// a call whose parameter there is <c>Expression&lt;D&gt;</c> (<see cref="CallParameterType"/>). A lambda used anywhere
    /// else (a delegate argument, a stored value, an invoked lambda) keeps its function-table entry, and so does a lambda
    /// nested in a quoted one, which the bridge refuses. The walk follows the analysis's node replacements as
    /// <see cref="Compile"/> does; an occurrence it cannot place keeps the entry.
    /// </summary>
    private static HashSet<Lambda> CollectQuoteOnlyLambdas(Node root, AnalysisResult analysis) {
        var quoted = new HashSet<Lambda>(ReferenceEqualityComparer.Instance);
        var kept = new HashSet<Lambda>(ReferenceEqualityComparer.Instance);
        var replacements = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        Visit(root, quotedHere: false, insideQuote: false);
        quoted.ExceptWith(kept);
        return quoted;

        void Visit(Node node, bool quotedHere, bool insideQuote) {
            if (node is Lambda lambda) {
                (quotedHere && !insideQuote ? quoted : kept).Add(lambda);
                insideQuote |= quotedHere;
            }
            Node[]? arguments = node switch {
                Invoke invoke => invoke.Arguments,
                New created => created.Arguments,
                _ => null
            };
            if (arguments is not null) {
                for (int i = 0; i < arguments.Length; i++) {
                    bool quote = arguments[i] is Lambda && IsExpressionBridgeParameter(CallParameterType(node, i, analysis));
                    Visit(arguments[i], quote, insideQuote);
                }
            }
            foreach (var child in node.Children) {
                if (arguments is null || !IsArgument(arguments, child))
                    Visit(child, quotedHere: false, insideQuote);
            }
            if (analysis.GetNodeReplacement(node) is { } replacement && replacement != node && replacements.Add(replacement))
                Visit(replacement, quotedHere: false, insideQuote);
        }

        static bool IsArgument(Node[] arguments, Node child) {
            foreach (var argument in arguments) {
                if (ReferenceEquals(argument, child))
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Compile a lambda body as a standalone <c>Action&lt;VmState&gt;</c> delegate.
    /// Parameters are read from value-stack slots.
    /// Captured bindings are read from/written to upvalue cells in
    /// <c>heap[state.ClosureHandle][captureIndex + 1]</c> (<c>long[1]</c>).
    /// </summary>
    private static Action<VmState> CompileFunctionBody(
        Node body,
        IReadOnlyList<Parameter> parameters,
        List<Capture> captures,
        Action<VmState>[] functionTable,
        CompilationMode mode,
        AnalysisResult analysis,
        HashSet<object> capturedBindings,
        bool instanceSlot = false,
        Type? asyncReturn = null,
        Type? iteratorElement = null,
        HashSet<Lambda>? quoteOnlyLambdas = null,
        StaticState? staticState = null,
        AstTypeDefinition? closedOwner = null,
        ConstructorDefinitionNode? constructorDefinition = null,
        AstTypeDefinition? constructorOwner = null,
        Node? declaredReturnSyntax = null,
        Dictionary<Lambda, int>? lambdaIndices = null,
        AstMethodDefinition? closedMethod = null) {

        var fnCtx = new Context();
        fnCtx.CatchDepth = 0;
        fnCtx.StaticState = staticState ?? new StaticState();
        fnCtx.LambdaIndexMap = lambdaIndices
            ?? new Dictionary<Lambda, int>(ReferenceEqualityComparer.Instance);
        fnCtx.ClosedOwnerType = closedOwner;
        fnCtx.ClosedMethodType = closedMethod;
        fnCtx.DeclaredReturnType = fnCtx.StaticState.CurrentDeclaredReturn;
        fnCtx.DeclaredReturnSyntax = declaredReturnSyntax;
        if (iteratorElement is not null) {
            fnCtx.IsIteratorBody = true;
            fnCtx.IteratorElement = iteratorElement;
        }
        fnCtx.FunctionTableExpr = Constant(fnCtx.StaticState.FunctionTable ?? functionTable);
        fnCtx.Mode = mode;
        fnCtx.Analysis = analysis;
        fnCtx.AsyncReturn = asyncReturn;
        fnCtx.IsCompiledFunctionBody = true;
        fnCtx.CapturedBindings = capturedBindings;
        fnCtx.RegisterOutTargets(body, parameters);
        if (quoteOnlyLambdas is not null)
            fnCtx.QuoteOnlyLambdas = quoteOnlyLambdas;
        // Instance calls pass the receiver handle at frame slot 0. User
        // parameters start at slot 1 and are matched by the parameter node.
        if (instanceSlot)
            fnCtx.ParamSlotOffset = -1;
        var bodyExprs = new List<Expression>();

        bodyExprs.Add(Label(fnCtx.EntryLabel));
        bodyExprs.Add(Assign(fnCtx.SlotsLocal, fnCtx.SlotsInitExpression));
        bodyExprs.Add(Assign(fnCtx.HeapLocal, fnCtx.HeapInitExpression));
        bodyExprs.Add(Assign(fnCtx.FramePosLocal,
            Property(fnCtx.State, nameof(VmState.FramePos))));
        if (instanceSlot) {
            bodyExprs.Add(Assign(fnCtx.InstanceHandle,
                ArrayAccess(fnCtx.SlotsLocal, fnCtx.FramePosLocal)));
        }

        if (mode != CompilationMode.NoDebug) {
            fnCtx.DebugHookProp = Property(fnCtx.State, nameof(VmState.CombinedHook));
        }

        // Register captures so EmitVariable/EmitAssignment can route to heap reads
        for (int i = 0; i < captures.Count; i++)
            fnCtx.DeclareCapture(captures[i].Binding, i);

        // Declare parameters as value-stack variables (mapped to _slots[_fp + idx]).
        // Locals start after those slots. An instance frame also keeps slot 0
        // for the receiver. Without the reserve, block-local zeros land on the
        // arguments (CreatePermits plate became 0 before Permit.Create).
        fnCtx.PushScope();
        foreach (var param in parameters)
            fnCtx.DeclareParameter(param);
        // The frame protocol reserves ArgumentSlots words: slot 0 is always the
        // argument/result word, even for a static parameterless callable. Locals must
        // start after that word, or a hook/finally frame copy writes a local over the
        // callee's result (and any live argument word) before the caller reads it.
        fnCtx.ReserveFrameSlots(VmCall.ArgumentSlots(parameters.Count + (instanceSlot ? 1 : 0)));
        bodyExprs.AddRange(fnCtx.EmitParameterCellInits(parameters));

        if (constructorDefinition is not null
            && constructorOwner is not null
            && CompileBaseConstructorPrelude(constructorDefinition, constructorOwner, fnCtx) is { } basePrelude)
            bodyExprs.Add(basePrelude);

        if (iteratorElement is not null) {
            // The iterator's private frame: the arguments, then the resume state and the answer
            // the body leaves for VmIterator<T>.MoveNext.
            fnCtx.IteratorRegionSlot = fnCtx.AllocFrameSlot();
            fnCtx.IteratorMovedSlot = fnCtx.AllocFrameSlot();
            fnCtx.IteratorCurrentSlot = fnCtx.AllocFrameSlot();
            fnCtx.IteratorDisposeSlot = fnCtx.AllocFrameSlot();
            bodyExprs.Add(Assign(fnCtx.FrameSlotRead(fnCtx.IteratorMovedSlot), Constant(0L)));
            var rootRegion = fnCtx.BeginRegion();
            var iteratorBody = fnCtx.EndRegion(rootRegion, CompileValue(body, fnCtx).Code);
            // The outer dispatch: region id -> region entry. It sits before the body, which owns
            // the entry labels, and a fresh start (id 0) falls through into the body.
            var resumable = Block(typeof(void), fnCtx.EmitRegionDispatch(), iteratorBody);
            // A lowered try/finally, using or foreach has no CLR finally: an exception leaving the body
            // runs every still-entered cleanup here, then continues unwinding.
            bodyExprs.Add(fnCtx.EmitExceptionCleanups() is { } unwind
                ? TryCatch(resumable, Catch(typeof(Exception), Block(typeof(void), unwind, Rethrow())))
                : resumable);
        }
        else {
            // Compile body
            var bodyCompiled = CompileValue(body, fnCtx);
            bodyExprs.Add(bodyCompiled);

            // Flush result: the callee always leaves its result word at _slots[_fp] — 0L for
            // a body that yields none — so a caller never reads a slot the callee left
            // untouched. An IsAsync method returns a completed Task / Task<T> instead.
            Expression? resultValue = fnCtx.RingDepth > 0
                ? fnCtx.RingWord(fnCtx.RingDepth - 1, bodyCompiled.ClrType)
                : null;
            if (asyncReturn is not null)
                resultValue = WrapAsyncResult(resultValue, asyncReturn, fnCtx, YieldingNode(body));
            bodyExprs.Add(Assign(ArrayAccess(fnCtx.SlotsLocal, fnCtx.FramePosLocal),
                resultValue ?? Constant(0L)));
            bodyExprs.Add(Assign(fnCtx.SlotsStackPointer,
                Add(fnCtx.FramePosLocal, Constant(1))));
        }

        bodyExprs.Add(Label(fnCtx.ExitLabel));

        var delegateExpr = Lambda<Action<VmState>>(Block(fnCtx.Locals, bodyExprs), fnCtx.State);
        var compiledBody = delegateExpr.Compile();
        if (mode != CompilationMode.NoDebug)
            RecordFrameLayout(compiledBody, fnCtx, parameters);
        if (iteratorElement is not null)
            VmIteratorShape.Register(compiledBody, new VmIteratorShape(
                fnCtx.FrameSlotHighWater, fnCtx.IteratorMovedSlot, fnCtx.IteratorCurrentSlot,
                fnCtx.IteratorDisposeSlot, fnCtx.HasIteratorCleanup));
        return compiledBody;
    }

    /// <summary>
    /// The declared CLR return type of an <c>IsAsync</c> AST method when it is one the VM wraps:
    /// <see cref="Task"/> or <c>Task&lt;T&gt;</c>. Any other return type is left unwrapped, and a
    /// method that is not <c>IsAsync</c> is never wrapped.
    /// </summary>
    private static Type? AsyncReturnType(AstMethodDefinition method) {
        if (!method.DefinitionNode.IsAsync)
            return null;
        var declared = method.MemberTypeDefinition.GetRuntimeType();
        return declared is not null
            && (declared == typeof(Task) || declared == typeof(ValueTask) || AsyncResultType(declared) is not null)
                ? declared
                : null;
    }

    /// <summary>The result type of <c>Task&lt;T&gt;</c> or <c>ValueTask&lt;T&gt;</c>, or null for any other type.</summary>
    private static Type? AsyncResultType(Type asyncReturn) =>
        asyncReturn is { IsGenericType: true }
        && asyncReturn.GetGenericTypeDefinition() is var generic
        && (generic == typeof(Task<>) || generic == typeof(ValueTask<>))
            ? asyncReturn.GetGenericArguments()[0]
            : null;

    /// <summary>True when <paramref name="node"/> or any descendant is an <see cref="Await"/>.</summary>
    private static bool ContainsAwait(Node node) {
        if (node is Await)
            return true;
        return node.AnyChild(ContainsAwait);
    }

    private static readonly MethodInfo TaskFromResultInfo =
        typeof(Task).GetMethod(nameof(Task.FromResult))!;
    private static readonly PropertyInfo TaskCompletedTaskInfo =
        typeof(Task).GetProperty(nameof(Task.CompletedTask))!;

    /// <summary>
    /// The node whose value is a function body's result, when it is a single expression:
    /// an explicit <c>return v</c>, the last statement of a block, or the body itself when it
    /// is an expression body. A branching body has no single yielding node.
    /// </summary>
    private static Node? YieldingNode(Node body) => body switch {
        Return { Value: { } value } => value,
        Block { Nodes.Count: > 0 } block => YieldingNode(block.Nodes[^1]),
        IfStatement => null,
        _ => body,
    };

    private static bool IsTaskLike(Type? type) =>
        type == typeof(Task)
        || (type is { IsGenericType: true } && type.GetGenericTypeDefinition() == typeof(Task<>));

    /// <summary>
    /// Wrap the body's yielded value into the completed task an <c>IsAsync</c> method returns:
    /// <c>Task.FromResult&lt;T&gt;(v)</c> for <c>Task&lt;T&gt;</c>, or <c>Task.CompletedTask</c>
    /// for <c>Task</c>. The task is heap-allocated like any other reference the ABI returns.
    /// <paramref name="source"/> is the yielding node, for the ring's double/float un-bitting and
    /// for rejecting a body that yields a task where the element <c>T</c> is expected.
    /// </summary>
    private static Expression WrapAsyncResult(Expression? bodyValue, Type asyncReturn, Context ctx, Node? source) {
        if (asyncReturn == typeof(Task))
            return RingCodec.ToFrame(Property(null, TaskCompletedTaskInfo), asyncReturn, ctx.HeapLocal);
        if (asyncReturn == typeof(ValueTask))
            return RingCodec.ToFrame(Default(typeof(ValueTask)), asyncReturn, ctx.HeapLocal);
        var resultType = AsyncResultType(asyncReturn)
            ?? throw new VmCompileRejectedException($"async return type '{asyncReturn}' is not a Task<T> or ValueTask<T>.");
        if (bodyValue is null)
            throw new VmCompileRejectedException(
                $"async method returning '{asyncReturn}' has no body result.");
        var yieldedClr = source is null ? null : ctx.Analysis?.GetResolvedType(source)?.GetRuntimeType();
        if (!IsTaskLike(resultType) && IsTaskLike(yieldedClr))
            throw new VmCompileRejectedException(
                $"async method returning '{asyncReturn}' yields '{yieldedClr}' — return the value, not the task.");
        var yielded = LocalType.Decode(bodyValue, resultType, resultType, ctx.HeapLocal);
        Expression task = asyncReturn.GetGenericTypeDefinition() == typeof(ValueTask<>)
            ? New(asyncReturn.GetConstructor([resultType])
                ?? throw new VmCompileRejectedException(
                    $"async return type '{asyncReturn}' has no result constructor."), yielded)
            : Call(TaskFromResultInfo.MakeGenericMethod(resultType), yielded);
        return RingCodec.ToFrame(task, asyncReturn, ctx.HeapLocal);
    }

    // Compiled AST constructors and methods, per definition node and compilation
    // mode. A slot is published here only after its body compiled.

    /// <summary>
    /// The deepest invoke chain the emitter will compile, in actions (#1115, #1121). An invoked action's body
    /// is compiled into the caller's frame, so compile nesting follows the chain; this counts the callables
    /// whose compiles are in progress on this thread. An action has two compile levels (its wrapper and its
    /// <c>__BodyOf</c> body), so <see cref="MaxInlineInvokeFrames"/> allows this many actions. A wide fan-out
    /// shares one depth, so only a genuinely deep chain is refused. How much stack a link spends depends on how
    /// deeply its invoke is nested, so <see cref="Poly.AbstractSyntax.Analysis.ExecutionStack.EnsureCompileFrame"/> bounds the
    /// actual stack use and can refuse a nested chain at fewer links.
    /// </summary>
    internal const int MaxInvokeChainActions = 256;

    /// <summary>
    /// The inline-frame budget: two compiled callables per action, plus headroom for the
    /// generated <c>Poly.Runtime</c> support tail (a result factory and its record constructor),
    /// which is compiled like any other module method since slice 16d.
    /// </summary>
    private const int MaxInlineInvokeFrames = MaxInvokeChainActions * 2 + 2;

    /// <summary>
    /// A legal invoke chain too deep for the emitter to inline (#1115). Unlike
    /// <see cref="UnresumableBodyRejection"/> this is not a body-shape reject: no caller can fall back
    /// to a name dispatch and run the right body, so every enclosing compile rethrows it.
    /// </summary>
    internal sealed class InvokeChainTooDeepException(string reason) : VmCompileRejectedException(reason);


    // How many callables this thread is compiling right now (#1121). This is the current invoke-chain
    // depth: a fan-out compiles one callee at a time, so its siblings do not add to it.
    [ThreadStatic] private static int _astInlineDepth;

    // Structural compile-depth guard (#1115): how many callable body compiles are active at once.
    // Deferred compilation keeps this constant however long the invoke chain is. The holder is
    // shared through the execution context because the simulator compiles on its parse-stack thread
    // while the test reads the peak from its own thread.
    private sealed class CallableCompileDepthCounter {
        public int Active;
        public int Peak;
    }

    private static readonly AsyncLocal<CallableCompileDepthCounter?> CallableCompileDepth = new();

    private static CallableCompileDepthCounter CurrentCallableCompileDepth {
        get {
            var counter = CallableCompileDepth.Value;
            if (counter is null) {
                counter = new CallableCompileDepthCounter();
                CallableCompileDepth.Value = counter;
            }
            return counter;
        }
    }

    internal static int PeakCallableCompileDepth =>
        CallableCompileDepth.Value is { } counter ? Volatile.Read(ref counter.Peak) : 0;

    internal static void ResetCallableCompileDepth() =>
        CallableCompileDepth.Value = new CallableCompileDepthCounter();

    /// <summary>One callee whose body compile is deferred to the outermost compile's work queue
    /// (#1115). It carries everything the body compile reads from the caller context so the drain
    /// runs at constant stack depth.</summary>
    internal sealed record DeferredCallable(
        Node Key,
        Node Body,
        IReadOnlyList<Parameter> Parameters,
        bool InstanceSlot,
        Type? AsyncReturn,
        Type? IteratorElement,
        AstTypeDefinition? ClosedOwner,
        AstTypeDefinition? ClosedKey,
        AstMethodDefinition? ClosedMethod,
        ConstructorDefinitionNode? ConstructorDefinition,
        AstTypeDefinition? ConstructorOwner,
        CompilationMode Mode,
        StaticState State,
        AnalysisResult? Analysis,
        Dictionary<Lambda, int> LambdaIndexMap,
        Action<VmState>[] Slot,
        int Depth);

    /// <summary>Identity of a rejected callable within one outermost compile: definition node by
    /// reference, compile mode, and closed generic owner identity.</summary>
    internal sealed class CallableKeyComparer
        : IEqualityComparer<(Node Key, CompilationMode Mode, string? Owner)> {
        internal static CallableKeyComparer Instance { get; } = new();

        public bool Equals(
            (Node Key, CompilationMode Mode, string? Owner) x,
            (Node Key, CompilationMode Mode, string? Owner) y) =>
            ReferenceEquals(x.Key, y.Key)
            && x.Mode == y.Mode
            && string.Equals(x.Owner, y.Owner, StringComparison.Ordinal);

        public int GetHashCode((Node Key, CompilationMode Mode, string? Owner) obj) =>
            HashCode.Combine(
                RuntimeHelpers.GetHashCode(obj.Key),
                (int)obj.Mode,
                obj.Owner is null ? 0 : StringComparer.Ordinal.GetHashCode(obj.Owner));
    }

    private static readonly MethodInfo InvokeAstFunctionInfo =
        typeof(AbiEmitter).GetMethod(nameof(InvokeAstFunction),
            BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>
    /// Call a compiled AST constructor or method. <paramref name="args"/>[0] is
    /// the receiver handle when the member is an instance member. Return writes
    /// <c>slots[FramePos]</c> and jumps to this function's exit, not the program exit.
    /// </summary>
    private static long InvokeAstFunction(VmState state, Action<VmState> function, long[] args) {
        if (function is null)
            throw new InvalidOperationException("VM: AST member is not compiled.");
        return VmCall.Invoke(state, function, args);
    }

    /// <summary>The widest call frame passed word by word. A wider frame keeps the
    /// <c>long[]</c> form — the same protocol, only the plumbing differs.</summary>
    private const int MaxDirectFrameWords = 8;

    /// <summary>The <see cref="InvokeAstFrame"/> overload for each direct arity, indexed by
    /// word count minus one. Resolution is by parameter count, so a missing overload fails
    /// at type load rather than emitting a frame the runtime cannot fill.</summary>
    private static readonly MethodInfo[] InvokeAstFrameArities = ResolveInvokeAstFrameArities();

    private static MethodInfo[] ResolveInvokeAstFrameArities() {
        var overloads = typeof(AbiEmitter)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(method => method.Name == nameof(InvokeAstFrame))
            .ToArray();
        return Enumerable.Range(1, MaxDirectFrameWords)
            .Select(words => overloads.Single(
                method => method.GetParameters().Length == 2 + words))
            .ToArray();
    }

    /// <summary>
    /// <see cref="InvokeAstFunction"/> with the frame's words named one by one, so the
    /// call site allocates nothing. Same frame protocol: word <c>i</c> becomes
    /// <c>slots[FramePos + i]</c> either way.
    /// </summary>
    private static long InvokeAstFrame(VmState state, Action<VmState> function, long a0) {
        if (function is null)
            throw new InvalidOperationException("VM: AST member is not compiled.");
        return VmCall.Invoke(state, function, a0);
    }

    /// <inheritdoc cref="InvokeAstFrame(VmState, Action{VmState}, long)"/>
    private static long InvokeAstFrame(VmState state, Action<VmState> function, long a0, long a1) {
        if (function is null)
            throw new InvalidOperationException("VM: AST member is not compiled.");
        return VmCall.Invoke(state, function, a0, a1);
    }

    /// <inheritdoc cref="InvokeAstFrame(VmState, Action{VmState}, long)"/>
    private static long InvokeAstFrame(
        VmState state, Action<VmState> function, long a0, long a1, long a2) {
        if (function is null)
            throw new InvalidOperationException("VM: AST member is not compiled.");
        return VmCall.Invoke(state, function, a0, a1, a2);
    }

    /// <inheritdoc cref="InvokeAstFrame(VmState, Action{VmState}, long)"/>
    private static long InvokeAstFrame(
        VmState state, Action<VmState> function, long a0, long a1, long a2, long a3) {
        if (function is null)
            throw new InvalidOperationException("VM: AST member is not compiled.");
        return VmCall.Invoke(state, function, a0, a1, a2, a3);
    }

    /// <inheritdoc cref="InvokeAstFrame(VmState, Action{VmState}, long)"/>
    private static long InvokeAstFrame(
        VmState state, Action<VmState> function, long a0, long a1, long a2, long a3, long a4) {
        if (function is null)
            throw new InvalidOperationException("VM: AST member is not compiled.");
        return VmCall.Invoke(state, function, a0, a1, a2, a3, a4);
    }

    /// <inheritdoc cref="InvokeAstFrame(VmState, Action{VmState}, long)"/>
    private static long InvokeAstFrame(
        VmState state, Action<VmState> function,
        long a0, long a1, long a2, long a3, long a4, long a5) {
        if (function is null)
            throw new InvalidOperationException("VM: AST member is not compiled.");
        return VmCall.Invoke(state, function, a0, a1, a2, a3, a4, a5);
    }

    /// <inheritdoc cref="InvokeAstFrame(VmState, Action{VmState}, long)"/>
    private static long InvokeAstFrame(
        VmState state, Action<VmState> function,
        long a0, long a1, long a2, long a3, long a4, long a5, long a6) {
        if (function is null)
            throw new InvalidOperationException("VM: AST member is not compiled.");
        return VmCall.Invoke(state, function, a0, a1, a2, a3, a4, a5, a6);
    }

    /// <inheritdoc cref="InvokeAstFrame(VmState, Action{VmState}, long)"/>
    private static long InvokeAstFrame(
        VmState state, Action<VmState> function,
        long a0, long a1, long a2, long a3, long a4, long a5, long a6, long a7) {
        if (function is null)
            throw new InvalidOperationException("VM: AST member is not compiled.");
        return VmCall.Invoke(state, function, a0, a1, a2, a3, a4, a5, a6, a7);
    }

    /// <summary>
    /// The call site for a compiled AST member: <paramref name="function"/> with its
    /// argument words, receiver first. A narrow frame names its words directly; a wider
    /// one travels as a <c>long[]</c>. Both land in the same frame layout.
    /// </summary>
    private static Expression EmitCallFrame(
        Expression function, IReadOnlyList<Expression> words, Context ctx) {
        if (words.Count is > 0 and <= MaxDirectFrameWords) {
            var arguments = new List<Expression>(words.Count + 2) { ctx.State, function };
            arguments.AddRange(words);
            return Call(null, InvokeAstFrameArities[words.Count - 1], arguments);
        }
        return Call(null, InvokeAstFunctionInfo, ctx.State, function, NewArrayInit(typeof(long), words));
    }

    private static bool HasExecutableBody(Node? body) =>
        body is not null && body is not Block { Nodes.Count: 0 };

    private static bool IsInterfaceDefinition(ITypeDefinition definition) =>
        definition is AstTypeDefinition { Form: TypeDeclarationForm.Interface };

    private sealed record AstArguments(IReadOnlyList<Expression> Words);

    /// <summary>
    /// Compiles the arguments of an AST constructor or method call (appended to
    /// <paramref name="seq"/>) and returns one callee frame value per parameter.
    /// A missing argument takes the parameter default. A stack scalar of another type
    /// than the parameter's is converted as C# passes it (<see cref="ArgumentFrameWord"/>). The storage convention is the
    /// definition's (<paramref name="declaredParameters"/>); the value comes from
    /// the caller's analysis of the argument node.
    /// </summary>
    private static AstArguments EmitAstArguments(
        Node call, IReadOnlyList<Node> arguments, IReadOnlyList<Parameter> parameters,
        IReadOnlyList<IParameter> declaredParameters,
        string callee, List<Expression> seq, Context ctx,
        AstTypeDefinition? erasedOwner = null, bool paramsExpanded = false,
        AstMethodDefinition? closedMethod = null) {
        if (!paramsExpanded && arguments.Count > parameters.Count)
            throw new VmCompileRejectedException(
                $"{callee} has {parameters.Count} parameter(s) but the call has {arguments.Count} argument(s).");
        if (declaredParameters.Count != parameters.Count)
            throw new VmCompileRejectedException(
                $"{callee} parameter metadata does not match its declaration.");
        if (paramsExpanded && (parameters.Count == 0
            || parameters[^1].Modifier != ParameterModifier.Params))
            throw new VmCompileRejectedException(
                $"{callee} was resolved as an expanded params call but its last parameter is not params.");

        var values = new List<Expression>(parameters.Count);
        var ring = ctx.OpenRing();
        var fixedCount = paramsExpanded ? parameters.Count - 1 : parameters.Count;
        var providedFixed = paramsExpanded ? Math.Min(arguments.Count, fixedCount) : arguments.Count;
        for (int i = 0; i < providedFixed; i++) {
            var parameter = parameters[i];
            var argument = arguments[i];
            if (IsOutParameter(parameter)) {
                if (argument is not Variable { IsOut: true } outVariable)
                    throw new VmCompileRejectedException(
                        $"out parameter '{parameter.Name}' of {callee} requires an out argument.", at: argument);
                if (outVariable.Name == "_") {
                    var discardCell = ctx.DeclareTemporary(typeof(int), "discardCell");
                    seq.Add(Assign(discardCell, Call(ctx.HeapLocal, HeapAllocate,
                        Convert(NewArrayBounds(typeof(long), Constant(2)), typeof(object)))));
                    values.Add(Convert(discardCell, typeof(long)));
                }
                else {
                    values.Add(ctx.OutCellHandle(outVariable));
                }
                continue;
            }
            if (argument is Variable { IsOut: true })
                throw new VmCompileRejectedException(
                    $"parameter '{parameter.Name}' of {callee} is not an out parameter.", at: argument);
            var parameterType = CallParameterType(call, i, ctx.Analysis);
            if (IsExpressionBridgeParameter(parameterType)
                && TryBuildLambdaBridgeArgument(
                    argument, parameterType, ctx,
                    out var bridgePrelude, out var bridgeArgument)) {
                ring.AddUncounted(bridgePrelude);
                int bridged = ring.AddValue(
                    RingCodec.ToFrame(bridgeArgument, parameterType ?? bridgeArgument.Type, ctx.HeapLocal));
                values.Add(ctx.RingVar(bridged));
                continue;
            }
            int got = ring.Add(CompileValue(argument, ctx));
            values.Add(OwnerGenericParameterOf(parameters[i].TypeReference, erasedOwner, null, closedMethod).IsErased
                ? AdaptArgumentToErased(
                    argument, ctx.RingVar(got),
                    declaredParameters[i].ParameterTypeDefinition.GetRuntimeType(), ctx)
                : ArgumentFrameWord(argument, ctx.RingVar(got), declaredParameters[i], callee, ctx));
        }
        for (int i = providedFixed; i < fixedCount; i++) {
            if (IsOutParameter(parameters[i]))
                throw new VmCompileRejectedException(
                    $"out parameter '{parameters[i].Name}' of {callee} requires an out argument.");
            if (!declaredParameters[i].IsOptional)
                throw new VmCompileRejectedException(
                    $"{callee} has {parameters.Count} parameter(s) but the call has {arguments.Count} argument(s).");
            if (OwnerGenericParameterOf(parameters[i].TypeReference, erasedOwner, null, closedMethod).IsErased) {
                var defaultValue = parameters[i].DefaultValue is Constant constant ? constant.Value : null;
                values.Add(defaultValue is null
                    ? Constant(0L)
                    : Convert(
                        Call(ctx.HeapLocal, HeapAllocate, Constant(defaultValue, typeof(object))),
                        typeof(long)));
            }
            else {
                values.Add(DefaultArgument(parameters[i], declaredParameters[i], ctx));
            }
        }
        if (paramsExpanded) {
            var paramsIndex = parameters.Count - 1;
            if (IsOutParameter(parameters[paramsIndex]))
                throw new VmCompileRejectedException(
                    $"params parameter '{parameters[paramsIndex].Name}' of {callee} cannot be out.");
            var trailing = new List<Node>();
            for (int i = fixedCount; i < arguments.Count; i++) {
                var argument = arguments[i];
                if (argument is Variable { IsOut: true })
                    throw new VmCompileRejectedException(
                        $"an out argument cannot be passed to params parameter '{parameters[paramsIndex].Name}' of {callee}.",
                        at: argument);
                trailing.Add(argument);
            }
            values.Add(PackParamsArray(parameters[paramsIndex], declaredParameters[paramsIndex], trailing, callee, ring, ctx));
        }
        seq.AddRange(ring.Steps);
        return new AstArguments(values);
    }

    private static Expression PackParamsArray(
        Parameter parameter, IParameter declared, IReadOnlyList<Node> trailing,
        string callee, Context.RingRegion ring, Context ctx) {
        var elementDefinition = ctx.Analysis?.TypeSystem.ElementType(declared.ParameterTypeDefinition);
        var elementClr = elementDefinition?.GetRuntimeType();
        if (elementDefinition is null || elementClr is null)
            throw new VmCompileRejectedException(
                $"cannot resolve the element type of params parameter '{parameter.Name}' of {callee}.");
        if (Nullable.GetUnderlyingType(elementClr) is not null)
            throw new VmCompileRejectedException(
                $"params parameter '{parameter.Name}' of {callee} has a nullable value element, which the VM does not pack.");
        var slotElement = RingCodec.ArraySlotElementType(elementClr);
        var elements = new List<Expression>(trailing.Count);
        foreach (var argument in trailing) {
            int slot = ring.Add(CompileValue(argument, ctx));
            if (slotElement == typeof(object)) {
                elements.Add(Convert(RecordWordToObject(argument, ctx.RingVar(slot), ctx), typeof(object)));
            }
            else {
                var word = ConvertArgumentWord(argument, ctx.RingVar(slot), elementClr, callee, ctx);
                elements.Add(word.Type == typeof(long) ? word : Convert(word, typeof(long)));
            }
        }
        var array = slotElement == typeof(object)
            ? NewArrayInit(typeof(object), elements)
            : NewArrayInit(typeof(long), elements);
        var handle = Call(ctx.HeapLocal, HeapAllocate, Convert(array, typeof(object)));
        return Convert(handle, typeof(long));
    }

    /// <summary>A closed generic method's <c>T</c> parameter is erased to the open body's
    /// <c>object</c> shape: a scalar argument is boxed to a heap handle, a reference is
    /// already one.</summary>
    private static Expression AdaptArgumentToErased(
        Node argument, Expression word, Type? closedClr, Context ctx) {
        var (kind, clr) = ctx.RepresentationOf(argument);
        // `default!` in a lowered result (`DomainResult<T>.Success(default!)` for a void
        // stage branch) has no resolved CLR type; the emitted default word is already the
        // erased heap shape (the absent reference handle).
        if (kind == ValueRepresentationKind.Unknown
            && argument is Poly.AbstractSyntax.Nodes.Default or NullForgiving { Operand: Poly.AbstractSyntax.Nodes.Default })
            return word;
        if (kind == ValueRepresentationKind.HeapRef)
            return word;
        if (closedClr is not null) {
            var sourceClr = ctx.StaticClrTypeOf(argument);
            if (sourceClr is null)
                throw new VmCompileRejectedException(
                    $"cannot resolve the type of erased generic argument '{argument}'.");
            var converted = sourceClr == closedClr
                ? word
                : ConvertLambdaArgument(argument, word, closedClr, ctx);
            if (LocalType.Of(closedClr).Kind == ValueRepresentationKind.HeapRef)
                return converted;
            var value = LocalType.ReadStorageAs(converted, typeof(long), closedClr, ctx.HeapLocal);
            return Convert(
                Call(ctx.HeapLocal, HeapAllocate, Convert(value, typeof(object))),
                typeof(long));
        }
        if (kind != ValueRepresentationKind.StackScalar || clr is null)
            throw new VmCompileRejectedException(
                $"cannot tell whether argument '{argument}' is a scalar or a reference.");
        var unboxed = LocalType.Decode(word, clr, clr, ctx.HeapLocal);
        return Convert(
            Call(ctx.HeapLocal, HeapAllocate, Convert(unboxed, typeof(object))),
            typeof(long));
    }

    /// <summary>
    /// The callee frame word of one argument. A handle argument travels as its handle. A word argument is read by its
    /// own type and written by the parameter's declared type, so it arrives as C# passes it: a <c>DateOnly</c> into
    /// <c>DateOnly?</c> or <c>object</c> is the date, a <c>long</c> into <c>decimal?</c> or <c>double</c> is that number.
    /// Only a word of the parameter's own type is the raw slot.
    /// </summary>
    private static Expression ArgumentFrameWord(
        Node argument, Expression ringVar, IParameter declared, string callee, Context ctx) {
        var parameterClr = declared.ParameterTypeDefinition.GetRuntimeType();
        return ConvertArgumentWord(argument, ringVar, parameterClr, callee, ctx);
    }

    private static Expression ConvertArgumentWord(
        Node argument, Expression ringVar, Type? parameterClr, string callee, Context ctx) {
        if (!RingCodec.IsStackScalar(argument, ctx.Analysis)) {
            var argumentClr = ctx.ClrTypeOf(argument);
            if (parameterClr is null || argumentClr is null || argumentClr == parameterClr)
                return ringVar;
            return ConvertArgumentThroughValueCast(argument, ringVar, argumentClr, parameterClr, ctx);
        }
        if (parameterClr is null)
            return Convert(Call(ctx.HeapLocal, HeapAllocate, Convert(ringVar, typeof(object))), typeof(long));
        var scalarClr = ctx.ClrTypeOf(argument)
            ?? throw new VmCompileRejectedException(
                $"cannot resolve the type of the argument for {callee}.");
        return scalarClr == parameterClr
            ? ringVar
            : ConvertArgumentThroughValueCast(argument, ringVar, scalarClr, parameterClr, ctx);
    }

    /// <summary>One argument word converted by the shared conversion rule table and value cast: the word is read
    /// as the argument's type and written as the parameter's declared frame word.</summary>
    private static Expression ConvertArgumentThroughValueCast(
        Node argument, Expression ringVar, Type argumentClr, Type parameterClr, Context ctx) {
        var source = Value.WithForm(LocalType.Of(argumentClr), Expression.Empty(), ringVar, null);
        var converted = source.CastTo(
            LocalType.Of(parameterClr), @checked: false, ctx, argument, explicitAllowed: false);
        return converted.Type == typeof(long)
            ? converted
            : LocalType.Encode(converted, parameterClr, ctx.HeapLocal);
    }

    /// <summary>A callee parameter's storage convention, from its declaration.
    /// An inline value type is a raw slot. A <c>Nullable&lt;T&gt;</c> is a handle:
    /// the callee unboxes it into a local.</summary>
    private static bool ParameterReadsRawSlot(IParameter parameter) {
        var runtimeType = parameter.ParameterTypeDefinition.GetRuntimeType();
        return runtimeType is not null
            && Nullable.GetUnderlyingType(runtimeType) is null
            && RingCodec.IsInline(runtimeType);
    }

    /// <summary>An omitted argument's default, stored by the callee parameter's
    /// convention: a raw slot for an inline value type, a heap handle otherwise.</summary>
    private static Expression DefaultArgument(Parameter parameter, IParameter declared, Context ctx) {
        if (ParameterReadsRawSlot(declared))
            return ParameterDefaultLong(parameter, ctx);
        var value = parameter.DefaultValue is Constant constant ? constant.Value : null;
        return Convert(
            Call(ctx.HeapLocal, HeapAllocate, Constant(value, typeof(object))),
            typeof(long));
    }

    /// <summary>
    /// The element type <c>T</c> of an iterator method: a body that contains a
    /// <see cref="YieldStatement"/> and is declared <c>IEnumerable&lt;T&gt;</c>. Null for any other
    /// method. An iterator the VM cannot run (a non-generic <c>IEnumerable</c>, or a return type that
    /// does not resolve) is rejected here rather than falling through to a name-dispatched call.
    /// </summary>
    private static Type? IteratorElementType(AstMethodDefinition method, Context ctx) {
        if (!ContainsYield(method.DefinitionNode.Body!))
            return null;
        // The declared syntax, not MemberTypeDefinition.GetRuntimeType(): the type provider
        // spells IEnumerable<T> as a concrete List<T>.
        if (method.DefinitionNode.ReturnType is NamedTypeReference { TypeArguments: { Count: 1 } args } named
            && named.FullName is "IEnumerable" or "System.Collections.Generic.IEnumerable") {
            var element = (args[0] is TypeDefinitionReference stated ? stated.TypeDefinition : ctx.Analysis?.GetResolvedType(args[0]))?.GetRuntimeType();
            if (element is not null)
                return element;
        }
        throw new VmCompileRejectedException(
            $"iterator method '{method.Name}' must be declared IEnumerable<T> with a resolvable element type to execute.");
    }

    private static bool ContainsYield(Node node) {
        if (node is YieldStatement)
            return true;
        return node.AnyChild(ContainsYield);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static AnalysisResult ValidateCallableBody(Node body, Node key, AnalysisResult? unitAnalysis) {
        var lambdas = CollectBodyLambdas(body);
        if (lambdas.Count > 0) {
            if (!lambdas.All(lambda => IsStoredTypedParameterlessLambda(body, lambda)))
                throw new VmCompileRejectedException(
                    "a lambda inside an AST constructor or method is not yet compiled as its own frame.");
            foreach (var lambda in lambdas) {
                if (UsesReceiver(lambda.Body)
                    || (unitAnalysis is { } captureAnalysis && FindBodyCaptures(lambda, captureAnalysis).Count > 0))
                    throw new VmCompileRejectedException(
                        "a stored lambda inside an AST method cannot capture state.");
            }
        }
        var analysis = unitAnalysis ?? throw new VmCompileRejectedException(
            "emit requires the analysis of the compilation unit.");
        var bodyAnalysis = AnalysisForAstBody(analysis, key);
        if (bodyAnalysis.HasErrors) {
            var text = string.Join("; ", bodyAnalysis.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Take(8)
                .Select(d => d.Message));
            throw new VmCompileRejectedException(
                "AST member body analysis reported errors: " + text);
        }
        return analysis;
    }

    /// <summary>An expression-bodied callable returns through a synthetic return so its
    /// nullable body word is normalized by the one return path.</summary>
    private static Node WrapExpressionBody(Node body, Type? declaredReturn) =>
        declaredReturn is not null
        && declaredReturn != typeof(void)
        && body is not Poly.AbstractSyntax.Nodes.Block
            ? new Poly.AbstractSyntax.Nodes.Block([new Poly.AbstractSyntax.Nodes.Return(body)])
            : body;

    private static Node? CallableDeclaredReturnSyntax(Node key, AnalysisResult analysis) => key switch {
        MethodDefinitionNode method => method.ReturnType,
        PropertyGetterDefinitionNode getter => FindGetterProperty(analysis, getter)?.MemberType,
        _ => null,
    };

    /// <summary>The runtime return type of the AST callable whose body is compiled, from
    /// its own definition node. A return that is a generic parameter is left to the
    /// erased handle shape (null here); a concrete <c>Nullable&lt;T&gt;</c> resolves so
    /// every body returns the one handle representation.</summary>
    private static Type? ResolveCallableDeclaredReturn(
        Node? syntax, Node key, AstTypeDefinition? owner, AnalysisResult analysis,
        AstMethodDefinition? method = null) {
        if (syntax is null || OwnerGenericParameterOf(syntax, owner, null, method).IsErased)
            return null;
        if (analysis.TypeSystem is not ITypeNameLookup lookup)
            return null;
        try {
            var resolved = (method is not null ? method.TryResolveType(syntax) : null)?.GetRuntimeType()
                ?? AstTypeReferenceResolver.TryResolve(syntax, lookup, analysis.TypeSystem, owner)?.GetRuntimeType();
            if (key is MethodDefinitionNode { IsAsync: true }
                && resolved is { } asyncReturn
                && AsyncResultType(asyncReturn) is { } result)
                return result;
            return resolved;
        }
        catch (InvalidOperationException) {
            return null;
        }
    }

    private static PropertyDefinitionNode? FindGetterProperty(
        AnalysisResult analysis, PropertyGetterDefinitionNode getter) {
        foreach (var source in analysis.TypeSystem.Sources) {
            if (source is not ITypeDefinitionNodeProvider provider)
                continue;
            foreach (var type in provider.GetTypeDefinitionNodes()) {
                if (type.Properties is not { } properties)
                    continue;
                foreach (var property in properties) {
                    if (ReferenceEquals(property.Getter, getter))
                        return property;
                }
            }
        }
        return null;
    }

    private static AstTypeDefinition? ClosedCallOwner(AstTypeDefinition? declaring, Context ctx, Node at) {
        if (declaring is null)
            return null;
        if (!declaring.HasOpenTypeArguments && !(declaring.GenericParameters.Any() && !declaring.IsClosedGeneric))
            return declaring;
        if (ctx.ClosedOwnerType is { } owner) {
            var baseView = ClosedMemberOwner(owner, declaring);
            if (baseView is not null
                && ReferenceEquals(baseView.Syntax, declaring.Syntax)
                && !IsOpenGenericReference(baseView))
                return baseView;
            if (owner is { IsClosedGeneric: true }
                && declaring.CloseWithOwner(owner) is AstTypeDefinition closed
                && !closed.HasOpenTypeArguments
                && !(closed.GenericParameters.Any() && !closed.IsClosedGeneric))
                return closed;
        }
        return declaring;
    }

    private static Expression EmitAstInvoke(
        Invoke invoke, Member member, AstMethodDefinition method, Action<VmState>[] table, Context ctx,
        Type? iteratorElement = null) {
        var definition = method.DefinitionNode;
        bool isStatic = method.IsStatic;
        var seq = new List<Expression>();
        Expression? receiver = null;
        if (!isStatic) {
            if (IsTypeNameReceiver(member.Value, ctx))
                throw new InvalidOperationException(
                    $"Instance method '{member.MemberName}' cannot be invoked on a type name.");
            var receiverRing = ctx.OpenRing();
            var instanceSlot = receiverRing.AddValue(CompileMemberReceiver(member.Value, ctx));
            seq.AddRange(receiverRing.Steps);
            receiver = instanceSlot.Read;
        }

        var parameters = definition.Parameters ?? [];
        var expanded = ctx.Analysis?.GetMetadata<ParamsExpansionMetadata>(invoke)?.Expanded ?? false;
        var argumentPlan = EmitAstArguments(invoke, invoke.Arguments, parameters, method.Parameters.ToArray(),
            $"method '{method.Name}'", seq, ctx, method.DeclaringTypeDefinition as AstTypeDefinition, expanded,
            method.DefinitionNode.GenericParameters is { Count: > 0 } ? method : null);
        var args = argumentPlan.Words;
        var inits = new List<Expression>(parameters.Count + 1);
        if (receiver is not null)
            inits.Add(receiver);
        inits.AddRange(args);

        int result = ctx.AllocSlot();
        ctx.RingDepth = result + 1;
        if (iteratorElement is not null) {
            // The call does not run the body: it returns the iterator that will, one MoveNext at a time.
            seq.Add(Assign(ctx.RingVar(result), EmitIteratorCreation(table, inits, iteratorElement, ctx)));
            return Block(seq);
        }
        // The callee already left the ring word at slots[FramePos] (VmCall.Invoke's
        // contract, void included), so the caller only moves it into its own slot.
        seq.Add(Assign(ctx.RingVar(result), EmitCallFrame(
            ArrayIndex(Constant(table), Constant(0)), inits, ctx)));
        if (OwnerGenericParameterOf(definition.ReturnType, method.DeclaringTypeDefinition as AstTypeDefinition,
                null, method.DefinitionNode.GenericParameters is { Count: > 0 } ? method : null).IsErased
            && method.MemberTypeDefinition.GetRuntimeType() is { IsValueType: true } returnClr) {
            var raw = ctx.RingVar(result);
            var boxed = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(raw, typeof(int)));
            if (Nullable.GetUnderlyingType(returnClr) is not null) {
                var typed = ctx.RingVar(result, returnClr);
                seq.Add(Assign(typed, Condition(
                    Equal(Convert(boxed, typeof(object)), Constant(null, typeof(object))),
                    Default(returnClr),
                    Convert(boxed, returnClr))));
                seq.Add(typed);
                return Block(seq);
            }
            seq.Add(Assign(raw, RingCodec.ToFrame(
                Convert(boxed, returnClr), returnClr, ctx.HeapLocal)));
        }
        else if (method.MemberTypeDefinition.GetRuntimeType() is { } declaredReturn
            && Nullable.GetUnderlyingType(declaredReturn) is not null) {
            var raw = ctx.RingVar(result);
            var typed = ctx.RingVar(result, declaredReturn);
            seq.Add(Assign(typed,
                LocalType.Of(declaredReturn).FromWord(raw, declaredReturn, ctx.HeapLocal)));
            seq.Add(typed);
            return Block(seq);
        }
        seq.Add(ctx.RingVar(result));
        return Block(seq);
    }

    private static Expression EmitIteratorCreation(
        Action<VmState>[] table, IReadOnlyList<Expression> words, Type element, Context ctx) {
        var heapParameter = Parameter(typeof(VmManagedObjectHeap), "heap");
        var wordParameter = Parameter(typeof(long), "word");
        var decode = Lambda(
            typeof(Func<,,>).MakeGenericType(typeof(VmManagedObjectHeap), typeof(long), element),
            RingCodec.FromFrame(wordParameter, element, element, heapParameter),
            heapParameter, wordParameter).Compile();
        var iteratorType = typeof(VmIterator<>).MakeGenericType(element);
        var constructor = iteratorType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)[0];
        var iterator = New(constructor,
            ctx.State, Constant(table), NewArrayInit(typeof(long), words), Constant(decode));
        return RingCodec.ToFrame(iterator, typeof(IEnumerable<>).MakeGenericType(element), ctx.HeapLocal);
    }

    /// <param name="rejection">Why the body did not compile, when it did not. Callers that
    /// keep a name-dispatched fallback carry this into the runtime failure, so a compile
    /// reject is never reported as a missing method on the receiver's storage type.</param>
    /// <summary>
    /// True when the receiver is an instance the VM allocates itself: <c>new T()</c> for a
    /// <c>T</c> analysis resolves to an AST type definition, whose runtime object is the
    /// VM's own dictionary. <c>this</c> in a module body is that same dictionary and is handled
    /// at the call site; only a host-supplied instance reaching the call through a parameter may
    /// genuinely implement the method.
    /// </summary>
    private static bool IsVmConstructedInstance(Node receiver, Context ctx) =>
        receiver is New
        && ctx.Analysis?.GetResolvedType(receiver) is AstTypeDefinition;

    // The compile of an invoke chain recurses through CompileFunctionBody and TryCompileAstCallable once per link,
    // so the tracer's registration lives out of line: it adds nothing to those frames (#1115).

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RecordFrameLayout(Action<VmState> function, Context fnCtx, IReadOnlyList<Parameter> parameters) =>
        VmTracer.RecordFrameLayout(function, fnCtx.FrameLayout(parameters));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RegisterTracedCallable(
        Action<VmState> function, Node key, IReadOnlyList<Parameter> parameters, bool instanceSlot, AnalysisResult analysis) =>
        VmTracer.RegisterCallable(function, key, parameters, instanceSlot, CallableProducesValue(key, analysis));

    /// <summary>True when a call to the AST member leaves a value for the tracer's <c>return</c> tag:
    /// a non-void method or a getter; never a constructor.</summary>
    private static bool CallableProducesValue(Node key, AnalysisResult analysis) => key switch {
        MethodDefinitionNode method => method.ReturnType is not TypeReference { TypeName: "void" }
            && analysis.GetResolvedType(method.ReturnType)?.GetRuntimeType() != typeof(void),
        PropertyGetterDefinitionNode => true,
        _ => false,
    };

    /// <summary>True when the lambda's delegate returns a value (its body's type when the analysis
    /// resolved no delegate type).</summary>
    private static bool LambdaProducesValue(Lambda lambda, Context ctx) =>
        ctx.TryClrType(lambda) is { } delegateType && typeof(Delegate).IsAssignableFrom(delegateType)
            ? delegateType.GetMethod("Invoke")?.ReturnType is { } returnType && returnType != typeof(void)
            : ctx.TryClrType(lambda.Body) is { } bodyType && bodyType != typeof(void);

    private static string? ClosedCallableIdentity(AstTypeDefinition? owner, AstMethodDefinition? method) {
        var ownerIdentity = owner is { IsClosedGeneric: true } ? owner.TypeIdentity : null;
        var methodIdentity = method is not null && method.DefinitionNode.GenericParameters is { Count: > 0 }
            ? method.TypeIdentity
            : null;
        if (ownerIdentity is null && methodIdentity is null)
            return null;
        return $"{ownerIdentity ?? ""}|{methodIdentity ?? ""}";
    }

    private static Action<VmState>[]? TryCompileAstCallable(
        Node key,
        Node body,
        IReadOnlyList<Parameter> parameters,
        Context caller,
        bool instanceSlot,
        out Exception? rejection,
        Type? asyncReturn = null,
        Type? iteratorElement = null,
        AstTypeDefinition? closedOwner = null,
        ConstructorDefinitionNode? constructorDefinition = null,
        AstTypeDefinition? constructorOwner = null,
        AstMethodDefinition? closedMethod = null) {
        rejection = null;
        var mode = caller.Mode;
        var state = caller.StaticState ?? throw new VmCompileRejectedException(
            "AST member compile requires the program's static state.");
        var analysis = caller.Analysis;
        var closedKey = closedOwner is { IsClosedGeneric: true } ? closedOwner : null;
        var closedIdentity = ClosedCallableIdentity(closedOwner, closedMethod);
        var identity = (key, mode, closedIdentity);
        if (state.Rejected.TryGetValue(identity, out var storedRejection)) {
            rejection = storedRejection;
            return null;
        }
        if (closedIdentity is not null) {
            foreach (var entry in state.ClosedCallables) {
                if (ReferenceEquals(entry.Key, key) && entry.Mode == mode && string.Equals(entry.Owner, closedIdentity, StringComparison.Ordinal))
                    return entry.Slot;
            }
        }
        else if (state.Callables.TryGetValue(key, out var byMode) && byMode.TryGetValue(mode, out var done))
            return done;
        var pending = state.Pending;
        foreach (var entry in pending) {
            if (ReferenceEquals(entry.Key, key) && entry.Mode == mode && string.Equals(entry.Owner, closedIdentity, StringComparison.Ordinal))
                return entry.Slot;
        }
        // The compile started from link 1, so this callee is link _astInlineDepth + 1. Depth, not the
        // pending count, is the chain length: every action the outermost compile reaches is pending, so
        // counting those refused a shallow fan-out as "too deep" (#1121). A chain past the counted limit
        // is refused here, before more frames are pushed (#1115).
        var depth = _astInlineDepth + 1;
        if (depth > MaxInlineInvokeFrames)
            throw new InvokeChainTooDeepException(
                "the invoke chain is too deep — the simulator inlines invoked bodies and stops at "
                + $"{MaxInvokeChainActions} actions{CallableName(key)}. Shorten the chain.");

        if (pending.Count > 0) {
            // An outer compile is in progress: register the slot and defer the body to the
            // outermost call's work queue. Call sites capture the slot array, so filling it
            // later is the same indirection recursion already used through pending (#1115).
            var deferredSlot = new Action<VmState>[1];
            pending.Add((key, mode, closedIdentity, deferredSlot));
            state.DeferredWork.Add(new DeferredCallable(
                key, body, parameters, instanceSlot, asyncReturn, iteratorElement,
                closedOwner, closedKey, closedMethod, constructorDefinition, constructorOwner,
                mode, state, analysis, caller.LambdaIndexMap, deferredSlot, depth));
            return deferredSlot;
        }

        // Outermost compile: compile this callable, then drain every callee it discovered in one
        // iterative worklist at constant CLR stack depth. A local rejection of a deferred callee
        // is recorded and the outermost body is recompiled so the caller takes its CLR fallback,
        // exactly as recursive compilation returned null (#1115).
        var outerSlot = new Action<VmState>[1];
        var previousDepth = _astInlineDepth;
        try {
            while (true) {
                pending.Clear();
                state.DeferredWork.Clear();
                pending.Add((key, mode, closedIdentity, outerSlot));
                var ownWork = new DeferredCallable(
                    key, body, parameters, instanceSlot, asyncReturn, iteratorElement,
                    closedOwner, closedKey, closedMethod, constructorDefinition, constructorOwner,
                    mode, state, analysis, caller.LambdaIndexMap, outerSlot, depth);
                try {
                    CompileCallableBody(ownWork);
                }
                catch (Exception ex) when (IsLocalCallableRejection(ex)) {
                    if (EscalateLocalCallableRejection(ex, ownWork))
                        throw;
                    rejection = ex;
                    pending.Clear();
                    state.DeferredWork.Clear();
                    state.Rejected.Clear();
                    return null;
                }

                var restart = false;
                for (var i = 0; i < state.DeferredWork.Count; i++) {
                    var item = state.DeferredWork[i];
                    try {
                        CompileCallableBody(item);
                    }
                    catch (Exception ex) when (IsLocalCallableRejection(ex)) {
                        if (EscalateLocalCallableRejection(ex, item))
                            throw;
                        state.Rejected[(item.Key, item.Mode, ClosedCallableIdentity(item.ClosedOwner, item.ClosedMethod))] = ex;
                        pending.Clear();
                        state.DeferredWork.Clear();
                        restart = true;
                        break;
                    }
                }
                if (restart)
                    continue;

                if (closedIdentity is not null)
                    state.ClosedCallables.Add((key, mode, closedIdentity, outerSlot));
                else
                    foreach (var (k, m, owner, s) in pending) {
                        if (owner is null)
                            state.Callables.GetOrCreateValue(k)[m] = s;
                    }
                pending.Clear();
                state.DeferredWork.Clear();
                state.Rejected.Clear();
                return outerSlot;
            }
        }
        catch (Exception) {
            // A refusal or out-of-stack stop unwinds to the outermost call, which drops the
            // work in progress; nothing is cached from a failed compile (#1115).
            pending.Clear();
            state.DeferredWork.Clear();
            state.Rejected.Clear();
            throw;
        }
        finally {
            _astInlineDepth = previousDepth;
        }
    }

    private static bool IsLocalCallableRejection(Exception ex) =>
        ex is (InvalidOperationException or NotSupportedException)
        and not (UnresumableBodyRejection or InvokeChainTooDeepException);

    /// <summary>True when a local body rejection must rethrow instead of becoming a CLR-lookup
    /// fallback: an async or iterator body has no equivalent host fallback, and a forwarder to a CLR
    /// static must not fall through to a CLR method of the same name. Otherwise records the
    /// rejection on the item for the outermost compile's retry.</summary>
    private static bool EscalateLocalCallableRejection(Exception ex, DeferredCallable item) {
        if (item.AsyncReturn is not null || item.IteratorElement is not null)
            return true;
        if (item.Key is MethodDefinitionNode forwarder && ForwardsToClrStatic(item.Body))
            throw new VmCompileRejectedException(
                $"AST method '{forwarder.Name}' forwards to a CLR static method and could not be compiled. {VmCompileRejectedException.ReasonOf(ex)}",
                ex);
        return false;
    }

    private static void CompileCallableBody(DeferredCallable item) {
        var state = item.State;
        var previousDepth = _astInlineDepth;
        _astInlineDepth = item.Depth;
        var counter = CurrentCallableCompileDepth;
        var active = Interlocked.Increment(ref counter.Active);
        while (active > Volatile.Read(ref counter.Peak)) {
            var observed = Volatile.Read(ref counter.Peak);
            if (Interlocked.CompareExchange(ref counter.Peak, active, observed) == observed)
                break;
        }
        var pushed = false;
        try {
            var unitAnalysis = ValidateCallableBody(item.Body, item.Key, item.Analysis);
            // Keep the full unit analysis on the frame. A nested callable must see
            // its own callee's diagnostics; handing it the narrowed copy would
            // make a dirty callee look clean.
            var returnSyntax = CallableDeclaredReturnSyntax(item.Key, unitAnalysis);
            var declaredReturn = ResolveCallableDeclaredReturn(returnSyntax, item.Key, item.ClosedOwner, unitAnalysis, item.ClosedMethod);
            state.PushDeclaredReturn(declaredReturn);
            pushed = true;
            item.Slot[0] = CompileFunctionBody(
                WrapExpressionBody(item.Body, declaredReturn),
                item.Parameters,
                [],
                [],
                item.Mode,
                unitAnalysis,
                new HashSet<object>(ReferenceEqualityComparer.Instance),
                item.InstanceSlot,
                item.AsyncReturn,
                item.IteratorElement,
                staticState: state,
                closedOwner: item.ClosedKey,
                constructorDefinition: item.ConstructorDefinition,
                constructorOwner: item.ConstructorOwner,
                declaredReturnSyntax: returnSyntax,
                lambdaIndices: item.LambdaIndexMap,
                closedMethod: item.ClosedMethod);
            if (item.Mode != CompilationMode.NoDebug)
                RegisterTracedCallable(item.Slot[0], item.Key, item.Parameters, item.InstanceSlot, unitAnalysis);
        }
        finally {
            if (pushed)
                state.PopDeclaredReturn();
            _astInlineDepth = previousDepth;
            Interlocked.Decrement(ref counter.Active);
        }
    }

    /// <summary>The refusal's site: the name of the callable the emitter stopped at, when it has one.</summary>
    private static string CallableName(Node key) => key switch {
        MethodDefinitionNode method => $" while compiling '{method.Name}'",
        ConstructorDefinitionNode => " while compiling a constructor",
        _ => "",
    };

    /// <summary>
    /// True when <paramref name="body"/> is one call (or return of a call) on a type's
    /// static member, as in <c>{ return Ops.Job(this, a); }</c>. A type node names the
    /// receiver, so any reference shape counts: a resolved definition, a name, or a primitive.
    /// </summary>
    private static bool ForwardsToClrStatic(Node body) {
        var statement = body is Block { Nodes.Count: 1 } block ? block.Nodes[0] : body;
        if (statement is Return { Value: { } value })
            statement = value;
        return statement is Invoke { Delegate: Member { Value: TypeReference or NamedTypeReference } };
    }

    /// <summary>The caller's compilation-unit analysis, narrowed to diagnostics
    /// that belong to this member. A typed Create forwarder shares its type with
    /// printed helpers the VM analyzer still flags (C8-vm); an error on another
    /// member must not reject this body. Emit consumes the unit's facts and never
    /// analyzes.</summary>
    private static AnalysisResult AnalysisForAstBody(AnalysisResult analysis, Node member) {
        if (!analysis.HasErrors)
            return analysis;
        var relevant = analysis.Diagnostics
            .Where(diagnostic => diagnostic.Node is { } node
                && (ReferenceEquals(node, member) || ContainsNode(member, node)))
            .ToArray();
        return analysis with {
            Diagnostics = relevant,
            HasErrors = relevant.Any(d => d.Severity == DiagnosticSeverity.Error)
        };
    }

    private static bool ContainsNode(Node root, Node target) {
        foreach (var child in root.Children) {
            if (ReferenceEquals(child, target) || ContainsNode(child, target))
                return true;
        }
        return false;
    }

    private static bool AstBodyMembersResolved(Node node, AnalysisResult analysis) {
        // Reusing the caller's analysis is only safe when it actually analyzed this
        // body: a Variable use must carry the bind bag (VariableReferences /
        // ParameterReferences), or the emitter cannot project its declaration type.
        if (node is Variable variable
            && analysis.GetMetadata<VariableAnalysisMetadata>(variable) is null)
            return false;
        if (node is Member member && analysis.GetResolvedMember(member) is null)
            return false;
        return !node.AnyChild(child => !AstBodyMembersResolved(child, analysis));
    }

    private static Expression ParameterDefaultLong(Parameter parameter, Context ctx) {
        if (parameter.DefaultValue is not Constant constant)
            return Constant(0L);
        if (RingCodec.TryInlineConstant(constant.Value, out long scalar))
            return Constant(scalar);
        return Convert(
            Call(ctx.HeapLocal, HeapAllocate, Convert(Constant(constant.Value), typeof(object))),
            typeof(long));
    }

    // ── Static property/method refs ─────────────────────────────────

    private static readonly PropertyInfo StateStackProperty =
        Ref<VmState>.Property(e => e.Stack);
    private static readonly PropertyInfo ValueStackRawSlotsProperty =
        Ref<VmValueStack>.Property(s => s.RawSlots);
    private static readonly PropertyInfo ValueStackStackPointerProperty =
        Ref<VmValueStack>.Property(s => s.StackPointer);
    private static readonly PropertyInfo StateClosureHandleProperty =
        Ref<VmState>.Property(e => e.ClosureHandle);

    // ── Float/double helpers ────────────────────────

    private static readonly MethodInfo InvokeInstanceMethodInfo =
        Ref.Method((Expression<Func<object, string, object?[], Exception?, Node?, object?>>)((instance, name, args, bodyReject, fallbackAt) =>
            InvokeInstanceMethod(instance, name, args, bodyReject, fallbackAt)));
    private static readonly MethodInfo InvokeHeapClosureInfo =
        typeof(AbiEmitter).GetMethod(nameof(InvokeHeapClosure),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

    /// <summary>
    /// A call through a Syntax-declared interface on a bag: dispatch on the bag's
    /// recorded Syntax type to the implementing type's lowered body. A type that does not
    /// provide the method uses the interface's default implementation; a sealed interface
    /// member always runs its interface body. A host object (no recorded Syntax type) keeps
    /// the name-dispatch fallback; a tagged bag with no implementing body fails closed
    /// rather than falling through to reflection. Diamond ambiguity fails closed.
    /// </summary>
    private static Expression EmitInterfaceDispatch(
        Invoke invoke, Member member, AstMethodDefinition interfaceMethod,
        AstTypeDefinition interfaceType, Context ctx) {
        if (IsTypeNameReceiver(member.Value, ctx))
            throw new InvalidOperationException(
                $"Instance method '{member.MemberName}' cannot be invoked on a type name.");
        if (interfaceMethod.IsStatic)
            throw new VmCompileRejectedException(
                $"static interface method '{interfaceMethod.Name}' is not supported on the VM.");
        var seq = new List<Expression>();
        var receiverRing = ctx.OpenRing();
        var receiverSlot = receiverRing.AddValue(CompileMemberReceiver(member.Value, ctx));
        seq.AddRange(receiverRing.Steps);

        var interfaceParameters = interfaceMethod.DefinitionNode.Parameters ?? [];
        var interfaceExpanded = ctx.Analysis?.GetMetadata<ParamsExpansionMetadata>(invoke)?.Expanded ?? false;
        var interfacePlan = EmitAstArguments(invoke, invoke.Arguments, interfaceParameters,
            interfaceMethod.Parameters.ToArray(), $"method '{interfaceMethod.Name}'", seq, ctx,
            paramsExpanded: interfaceExpanded);
        var args = interfacePlan.Words;
        var receiverWord = receiverSlot.Read;

        var resultSlot = ctx.AllocSlot();
        ctx.RingDepth = resultSlot + 1;
        var interfaceReturn = interfaceMethod.MemberTypeDefinition.GetRuntimeType();
        var nullableInterfaceReturn = interfaceReturn is not null
            && Nullable.GetUnderlyingType(interfaceReturn) is not null;

        if (interfaceMethod.DefinitionNode.IsSealed) {
            var body = interfaceMethod.DefinitionNode.Body;
            if (!HasExecutableBody(body))
                throw new VmCompileRejectedException(
                    $"sealed interface method '{interfaceType.Name}.{interfaceMethod.Name}' has no default body.");
            var table = TryCompileAstCallable(
                interfaceMethod.DefinitionNode, body!, interfaceParameters, ctx,
                instanceSlot: true, rejection: out var rejection,
                closedOwner: ClosedMemberOwner(
                    interfaceType.IsClosedGeneric ? interfaceType : ClosedOwnerForType(interfaceType, ctx),
                    interfaceMethod.DeclaringTypeDefinition as AstTypeDefinition))
                ?? throw new VmCompileRejectedException(
                    $"interface default method '{interfaceType.Name}.{interfaceMethod.Name}' could not be compiled. {Reason(rejection)}");
            var inits = new List<Expression>(args.Count + 1) { receiverWord };
            inits.AddRange(args);
            seq.Add(Assign(ctx.RingVar(resultSlot),
                EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), inits, ctx)));
            if (nullableInterfaceReturn) {
                var raw = ctx.RingVar(resultSlot);
                var typed = ctx.RingVar(resultSlot, interfaceReturn!);
                seq.Add(Assign(typed,
                    LocalType.Of(interfaceReturn!).FromWord(raw, interfaceReturn!, ctx.HeapLocal)));
                seq.Add(typed);
                return Block(seq);
            }
            seq.Add(ctx.RingVar(resultSlot));
            return Block(seq);
        }

        // Every declared concrete Syntax type that implements the interface and declares
        // a matching public instance method, or falls back to a unique default interface body.
        var branchTypes = new List<(AstTypeDefinition Type, AstMethodDefinition? Method, AstMethodDefinition? DefaultMethod)>();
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
                var concrete = FindConcreteMethodImplementation(candidate, interfaceMethod, interfaceType);
                if (concrete is not null) {
                    branchTypes.Add((candidate, concrete, null));
                    continue;
                }
                var defaults = DefaultInterfaceMethods(candidate, interfaceMethod, interfaceType);
                if (defaults.Count > 1)
                    throw new VmCompileRejectedException(
                        $"interface implementation '{declared.Name}.{interfaceMethod.Name}' is ambiguous: {defaults.Count} default implementations match.");
                branchTypes.Add((candidate, null, defaults.Count == 1 ? defaults[0] : null));
            }
        }
        if (branchTypes.Count == 0 && interfaceType.IsClosedGeneric)
            throw new VmCompileRejectedException(
                $"interface method '{interfaceType.Name}.{interfaceMethod.Name}' has no closed Syntax implementation in this program.", at: member);
        branchTypes.Sort((a, b) => InheritanceDepth(b.Type).CompareTo(InheritanceDepth(a.Type)));

        var instanceObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(receiverWord, typeof(int)));
        Expression noImplementation = Throw(
            New(InvalidOperationExceptionStringCtor,
                Constant($"Type '{interfaceType.FullName}' has no Syntax implementation of '{interfaceMethod.Name}' for this instance.")),
            typeof(long));
        Expression dispatch = noImplementation;
        for (int i = branchTypes.Count - 1; i >= 0; i--) {
            var (candidateType, concrete, defaultMethod) = branchTypes[i];
            Expression call;
            if (concrete is not null)
                call = CompileInterfaceCall(candidateType, concrete, receiverWord, args, ctx,
                    ClosedMemberOwner(candidateType, concrete.DeclaringTypeDefinition as AstTypeDefinition));
            else if (defaultMethod is not null)
                call = CompileInterfaceCall(candidateType, defaultMethod, receiverWord, args, ctx,
                    ClosedMemberOwner(
                        interfaceType.IsClosedGeneric ? interfaceType : ClosedOwnerForType(candidateType, ctx),
                        defaultMethod.DeclaringTypeDefinition as AstTypeDefinition));
            else
                call = noImplementation;
            dispatch = Condition(
                Call(RecordIsInstanceInfo, instanceObj, Constant(candidateType, typeof(AstTypeDefinition))),
                call,
                dispatch);
        }

        // A tagged bag dispatches or fails closed; any other object keeps name dispatch.
        var argObjs = new Expression[invoke.Arguments.Length];
        for (int i = 0; i < invoke.Arguments.Length; i++) {
            var argument = invoke.Arguments[i];
            var word = args[i];
            bool scalar = RingCodec.IsStackScalar(argument, ctx.Analysis);
            argObjs[i] = scalar
                ? ScalarArgument(word, ctx.ClrTypeOf(argument), ctx)
                : Call(ctx.HeapLocal, HeapUnsafeGet, Convert(word, typeof(int)));
        }
        var fallback = EmitResult(
            Call(
                null,
                InvokeInstanceMethodInfo,
                instanceObj,
                Constant(interfaceMethod.Name),
                NewArrayInit(typeof(object), argObjs),
                Constant(null, typeof(Exception)),
                Constant(null, typeof(Node))),
            interfaceReturn,
            ctx);
        var dispatchExpr = Condition(
            Call(SyntaxHasTypeInfo, instanceObj),
            dispatch,
            fallback);
        if (nullableInterfaceReturn) {
            var raw = ctx.RingVar(resultSlot);
            seq.Add(Assign(raw, dispatchExpr));
            var typed = ctx.RingVar(resultSlot, interfaceReturn!);
            seq.Add(Assign(typed,
                LocalType.Of(interfaceReturn!).FromWord(raw, interfaceReturn!, ctx.HeapLocal)));
            seq.Add(typed);
            return Block(seq);
        }
        seq.Add(Assign(ctx.RingVar(resultSlot), dispatchExpr));
        seq.Add(ctx.RingVar(resultSlot));
        return Block(seq);
    }

    private static AstTypeDefinition? ClosedInterfaceCandidate(AstTypeDefinition declared, AstTypeDefinition interfaceType) {
        if (interfaceType.IsClosedGeneric && declared.GenericParameters.Any()) {
            var closed = declared.CloseToImplement(interfaceType);
            if (closed is not null && SyntaxRuntime.IsAssignable(closed, interfaceType))
                return closed;
        }
        return SyntaxRuntime.IsAssignable(declared, interfaceType) ? declared : null;
    }

    private static Expression CompileInterfaceCall(
        AstTypeDefinition candidateType, AstMethodDefinition implementation,
        Expression receiverWord, IReadOnlyList<Expression> args, Context ctx,
        AstTypeDefinition? closedOwner = null) {
        var table = TryCompileAstCallable(
            implementation.DefinitionNode,
            implementation.DefinitionNode.Body!,
            implementation.DefinitionNode.Parameters ?? [],
            ctx,
            instanceSlot: true,
            rejection: out var rejection,
            closedOwner: closedOwner);
        if (table is null)
            throw new VmCompileRejectedException(
                $"interface implementation '{candidateType.Name}.{implementation.Name}' could not be compiled. {Reason(rejection)}");
        var inits = new List<Expression>(args.Count + 1) { receiverWord };
        inits.AddRange(args);
        return EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), inits, ctx);
    }

    /// <summary>Most-derived class that lists the interface in its own base list; interface mapping walks up from there.</summary>
    private static AstTypeDefinition InterfaceMappingStart(AstTypeDefinition declared, AstTypeDefinition interfaceType) {
        for (var current = declared; current is not null; current = current.BaseType as AstTypeDefinition) {
            if (current.Form is TypeDeclarationForm.Interface or TypeDeclarationForm.Enum)
                break;
            if ((current.BaseType is AstTypeDefinition { Form: TypeDeclarationForm.Interface } baseInterface
                    && (ReferenceEquals(baseInterface, interfaceType)
                        || TypeDefinitionExtensions.IsSameType(baseInterface, interfaceType)))
                || current.Interfaces.Any(iface => ReferenceEquals(iface, interfaceType)
                    || TypeDefinitionExtensions.IsSameType(iface, interfaceType)))
                return current;
        }
        return declared;
    }

    private static AstMethodDefinition? FindConcreteMethodImplementation(
        AstTypeDefinition type, AstMethodDefinition contract, AstTypeDefinition contractInterface) {
        var start = InterfaceMappingStart(type, contractInterface);
        for (var current = start; current is not null; current = current.BaseType as AstTypeDefinition) {
            if (current.Form is TypeDeclarationForm.Interface or TypeDeclarationForm.Enum)
                break;
            var matching = current.Methods
                .OfType<AstMethodDefinition>()
                .Where(candidate =>
                    ReferenceEquals(candidate.DeclaringTypeDefinition, current)
                    && !candidate.IsStatic
                    && candidate.AccessModifier == AccessModifier.Public
                    && string.Equals(candidate.Name, contract.Name, StringComparison.Ordinal)
                    && MatchesInterfaceSignature(candidate.Parameters, contract.Parameters))
                .ToArray();
            if (matching.Length > 1)
                throw new VmCompileRejectedException(
                    $"interface implementation '{current.Name}.{contract.Name}' is ambiguous: {matching.Length} methods match the interface signature.");
            if (matching.Length == 1 && HasExecutableBody(matching[0].DefinitionNode.Body))
                return matching[0];
        }
        return null;
    }

    private static IEnumerable<AstTypeDefinition> ContractInterfaceClosure(AstTypeDefinition contractInterface) {
        var seen = new HashSet<ITypeDefinition>();
        var list = new List<AstTypeDefinition>();
        void Visit(AstTypeDefinition iface) {
            if (!seen.Add(iface))
                return;
            list.Add(iface);
            if (iface.BaseType is AstTypeDefinition { Form: TypeDeclarationForm.Interface } baseInterface)
                Visit(baseInterface);
            foreach (var parent in iface.Interfaces)
                if (parent is AstTypeDefinition parentInterface)
                    Visit(parentInterface);
        }
        Visit(contractInterface);
        return list;
    }

    private static List<AstMethodDefinition> DefaultInterfaceMethods(
        AstTypeDefinition concrete, AstMethodDefinition contract, AstTypeDefinition contractInterface) {
        var result = new List<AstMethodDefinition>();
        foreach (var iface in ContractInterfaceClosure(contractInterface)) {
            foreach (var method in iface.Methods.OfType<AstMethodDefinition>()) {
                if (!ReferenceEquals(method.DeclaringTypeDefinition, iface)
                    || method.IsStatic
                    || method.AccessModifier != AccessModifier.Public
                    || !string.Equals(method.Name, contract.Name, StringComparison.Ordinal)
                    || !MatchesInterfaceSignature(method.Parameters, contract.Parameters)
                    || !HasExecutableBody(method.DefinitionNode.Body))
                    continue;
                if (!result.Any(existing => ReferenceEquals(existing.DeclaringTypeDefinition, iface)))
                    result.Add(method);
            }
        }
        return result;
    }

    private static bool MatchesInterfaceSignature(
        IEnumerable<IParameter> implementation, IEnumerable<IParameter> contract) {
        var left = implementation.ToArray();
        var right = contract.ToArray();
        if (left.Length != right.Length)
            return false;
        for (int i = 0; i < left.Length; i++) {
            if (!TypeDefinitionExtensions.IsSameType(
                    left[i].ParameterTypeDefinition, right[i].ParameterTypeDefinition))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Generic instance-method dispatch for Invoke(Member) whose resolved
    /// <see cref="ITypeMethod"/> has no MethodInfo (AST type defs). Looks up
    /// <paramref name="methodName"/> on the live object's type by name and
    /// arity (public + non-public instance). If missing, looks for
    /// <c>InvokeNamed(string, object?[])</c> and calls it with the method
    /// name plus args. Fail-closed if the instance is null or neither method
    /// is present.
    /// </summary>
    /// <param name="bodyReject">Why the AST method body did not compile, when this call is a
    /// fallback for one. Carried into the failure so a compile reject is not reported as a
    /// missing method on the receiver's storage type.</param>
    private static object? InvokeInstanceMethod(
        object instance, string methodName, object?[] args, Exception? bodyReject = null, Node? fallbackAt = null) {
        if (instance is null)
            throw new InvalidOperationException(
                $"Invoke '{methodName}' requires a non-null instance."
                + Because(bodyReject));
        if (bodyReject is VmCompileRejectedException rejected)
            throw new VmCompileRejectedException(rejected.Reason, rejected, rejected.At ?? fallbackAt);

        var instanceType = instance.GetType();
        const BindingFlags flags =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        MethodInfo? match = null;
        foreach (var candidate in instanceType.GetMethods(flags)) {
            if (candidate.Name != methodName)
                continue;
            if (candidate.GetParameters().Length != args.Length)
                continue;
            match = candidate;
            break;
        }

        if (match is not null)
            return InvokeAndUnwrap(match, instance, args);

        // AST methods with no CLR MethodInfo (e.g. domain actions): optional
        // InvokeNamed(string, object?[]) dispatcher. Generic — no domain types.
        MethodInfo? invokeNamed = null;
        foreach (var candidate in instanceType.GetMethods(flags)) {
            if (candidate.Name != "InvokeNamed")
                continue;
            var ps = candidate.GetParameters();
            if (ps.Length != 2)
                continue;
            if (ps[0].ParameterType != typeof(string))
                continue;
            if (ps[1].ParameterType != typeof(object[]))
                continue;
            invokeNamed = candidate;
            break;
        }
        if (invokeNamed is not null)
            return InvokeAndUnwrap(invokeNamed, instance, [methodName, args]);

        throw new InvalidOperationException(
            $"Type '{instanceType.Name}' does not define method '{methodName}' with {args.Length} parameter(s)."
            + Because(bodyReject));
    }

    /// <summary>The compile reject behind a name-dispatched fallback, as a sentence to
    /// append to the runtime failure — or nothing at all when there was no reject.</summary>
    private static string Because(Exception? bodyReject) =>
        bodyReject is null ? "" : $" (the AST method body did not compile: {VmCompileRejectedException.ReasonOf(bodyReject)})";

    /// <summary>A reject's reason without the prefix its own thrower added, so a message that
    /// wraps another states the prefix once.</summary>
    private static string Reason(Exception? rejection) =>
        rejection is null ? "" : VmCompileRejectedException.ReasonOf(rejection).TrimEnd('.');

    /// <summary>A method-body refusal carries the inner refusal's node (or the invoke node
    /// when it named none) and keeps the inner exception for the caller's diagnosis.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static VmCompileRejectedException WrappedBodyRejection(string reason, Exception? rejection, Node invoke) =>
        new(reason,
            rejection,
            rejection is VmCompileRejectedException { At: { } at } ? at : invoke);


    private static System.Collections.IEnumerator GetEnumeratorOrThrow(object? collection) {
        if (collection is null)
            throw new InvalidOperationException("foreach collection is null.");
        if (collection is System.Collections.IEnumerable enumerable)
            return enumerable.GetEnumerator();
        throw new InvalidOperationException(
            $"foreach collection type '{collection.GetType().Name}' is not IEnumerable.");
    }

    /// <summary>Routes object-typed Equals/GetHashCode and static object.Equals on a declared struct
    /// receiver through field-wise value semantics instead of the bag's CLR reference behaviour.</summary>
    private static Expression WrapStructValueClrCall(
        MethodInfo methodInfo, bool isStatic, bool isBaseCall, Expression? receiver,
        Expression[] methodArgs, Expression callExpr, Context ctx) {
        if (methodInfo.DeclaringType != typeof(object))
            return callExpr;
        if (!isStatic && receiver is not null && methodInfo.Name == "Equals"
            && methodInfo.GetParameters() is [{ ParameterType: var parameterType }]) {
            var recv = Variable(typeof(object), "_structRecv");
            var arg = Variable(typeof(object), "_structArg");
            var dispatch = isBaseCall ? Call(null, StructEqualsInfo, recv, arg) : null;
            if (dispatch is null) {
                var dispatcher = SyntaxToStringFor(ctx);
                dispatch = Call(Constant(dispatcher, typeof(SyntaxToStringDispatcher)),
                    StructDispatcherEqualsInfo, ctx.State, recv, arg);
            }
            return Block([recv, arg],
                Assign(recv, Convert(receiver, typeof(object))),
                Assign(arg, Convert(methodArgs[0], typeof(object))),
                Condition(
                    Call(null, StructIsValueInfo, recv),
                    dispatch,
                    Call(recv, methodInfo, parameterType == typeof(object) ? arg : Convert(arg, parameterType))));
        }
        if (!isStatic && receiver is not null && methodInfo.Name == "GetHashCode"
            && methodInfo.GetParameters().Length == 0) {
            var recv = Variable(typeof(object), "_structRecv");
            Expression dispatch;
            if (isBaseCall)
                dispatch = Call(null, StructGetHashCodeInfo, recv);
            else {
                var dispatcher = SyntaxToStringFor(ctx);
                dispatch = Call(Constant(dispatcher, typeof(SyntaxToStringDispatcher)),
                    StructDispatcherGetHashCodeInfo, ctx.State, recv);
            }
            return Block([recv],
                Assign(recv, Convert(receiver, typeof(object))),
                Condition(
                    Call(null, StructIsValueInfo, recv),
                    dispatch,
                    Call(recv, methodInfo)));
        }
        if (isStatic && methodInfo.Name == "Equals" && methodInfo.GetParameters().Length == 2) {
            var left = Variable(typeof(object), "_equalsLeft");
            var right = Variable(typeof(object), "_equalsRight");
            var dispatcher = SyntaxToStringFor(ctx);
            return Block([left, right],
                Assign(left, Convert(methodArgs[0], typeof(object))),
                Assign(right, Convert(methodArgs[1], typeof(object))),
                Call(Constant(dispatcher, typeof(SyntaxToStringDispatcher)),
                    StructDispatcherObjectEqualsStaticInfo, ctx.State, left, right));
        }
        return callExpr;
    }

    /// <summary>Receiver guards for a CLR instance call: an unset heap receiver, and a record
    /// reached through an object-typed ToString/Equals/GetHashCode (typed fail-closed).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static Expression? ClrMethodReceiverGuard(
        Node receiver, Expression handle, MethodInfo method, Context ctx) {
        if (method.DeclaringType == typeof(Enumerable)
            && method.Name is "Distinct" or "Contains" or "GroupBy" or "ToHashSet" or "ToDictionary"
            && CarriesRecordFlow(receiver, ctx))
            throw RecordFlowRejection(receiver, method.DeclaringType, method.Name);
        var unset = UnsetReceiverGuard(receiver, handle, ctx);
        Expression? recordGuard = null;
        if (method.DeclaringType == typeof(object)
            && method.Name is "ToString" or "Equals" or "GetHashCode") {
            var receiverClr = ctx.ClrTypeOf(receiver) ?? typeof(object);
            var receiverObject = MemberReceiver(receiver, handle, receiverClr, typeof(object), ctx);
            recordGuard = Call(RecordRejectObjectDispatchInfo,
                Convert(receiverObject, typeof(object)), Constant(method.Name));
        }
        if (unset is null)
            return recordGuard;
        return recordGuard is null ? unset : Block(unset, recordGuard);
    }

    /// <summary>
    /// Instance call on a heap value whose handle is null. Names the member
    /// (<c>'Expiry' is not set</c>) instead of a raw null dereference.
    /// Scalars stay on the ring; only heap receivers are checked.
    /// </summary>
    private static Expression? UnsetReceiverGuard(Node receiver, Expression handle, Context ctx) {
        if (receiver is not Member member || IsTypeNameReceiver(member.Value, ctx))
            return null;
        if (ctx.KindOf(receiver) is not ValueRepresentationKind.HeapRef)
            return null;
        var ctor = typeof(ConstraintFailureException)
            .GetConstructor([typeof(string)]);
        if (ctor is null)
            return null;
        return IfThen(
            Equal(handle, Constant(0L)),
            Throw(New(ctor, Constant($"'{member.MemberName}' is not set"))));
    }

    /// <summary>
    /// Records may cross into CLR code only through the allow-list: List&lt;T&gt; storage and
    /// iteration, arrays, object.ReferenceEquals, and record string conversions.
    /// </summary>
    private static bool IsAllowedRecordCrossing(MethodBase method, bool isStatic, Type? parameterType) {
        var declaring = method.DeclaringType;
        var name = method.Name;
        if (IsAllowedListClrMethod(declaring, name))
            return true;
        if (!isStatic && declaring == typeof(StringBuilder) && name == "Append" && parameterType == typeof(object))
            return true;
        if (declaring == typeof(string) && name == "Concat")
            return true;
        if (declaring == typeof(object) && name == "ReferenceEquals")
            return true;
        return false;
    }

    private static bool IsAllowedListClrMethod(Type? declaring, string name) {
        if (declaring is null || !declaring.IsGenericType)
            return false;
        var definition = declaring.GetGenericTypeDefinition();
        if (definition == typeof(List<>)
            || definition == typeof(IList<>)
            || definition == typeof(ICollection<>)
            || definition == typeof(IReadOnlyList<>)
            || definition == typeof(IReadOnlyCollection<>)
            || definition == typeof(IEnumerable<>))
            return name is "Add" or "Insert" or "get_Item" or "set_Item" or "get_Count" or "ToArray" or "GetEnumerator";
        return false;
    }

    private static bool IsAllowedListCopyConstructor(ConstructorInfo ctor, Type? parameterType) {
        if (parameterType is null
            || ctor.DeclaringType is not { IsGenericType: true } declaring
            || declaring.GetGenericTypeDefinition() != typeof(List<>))
            return false;
        return parameterType == typeof(System.Collections.IEnumerable)
            || (parameterType.IsGenericType
                && parameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>));
    }

    private static bool IsCollectionStaticType(Node argument, Context ctx) {
        if (ctx.Analysis is not { } analysis)
            return false;
        return analysis.GetResolvedType(analysis.GetNodeReplacement(argument) ?? argument) switch {
            AstCollectionTypeDefinition => true,
            ClrTypeDefinition clr => clr.RuntimeType != typeof(string)
                && typeof(System.Collections.IEnumerable).IsAssignableFrom(clr.RuntimeType),
            _ => false
        };
    }

    /// <summary>
    /// <c>Enum.IsDefined(typeof(SyntaxEnum), value)</c> on the VM: a Syntax enum is a lowered
    /// string-member family, not a CLR enum, so the membership test compares the value's member
    /// name against the enum's declared names. A CLR enum keeps the normal <see cref="Enum"/> call.
    /// </summary>
    private static Expression? TryEmitSyntaxEnumIsDefined(Invoke invoke, MethodInfo methodInfo, Context ctx) {
        if (methodInfo.DeclaringType != typeof(Enum)
            || methodInfo.Name != "IsDefined"
            || methodInfo.IsGenericMethod
            || methodInfo.GetParameters().Length != 2
            || invoke.Arguments.Length != 2
            || invoke.Arguments[0] is not TypeOf typeOf
            || ctx.Analysis is not { } analysis)
            return null;
        var typeNode = analysis.GetNodeReplacement(typeOf.Type) ?? typeOf.Type;
        if (analysis.GetResolvedType(typeNode) is not AstTypeDefinition { Form: TypeDeclarationForm.Enum } enumType
            || enumType.Syntax.Fields is not { Count: > 0 } fields)
            return null;
        var ring = ctx.OpenRing();
        var valueSlot = ring.Add(CompileValue(invoke.Arguments[1], ctx));
        var valueText = RingCodec.ToClr(
            ctx.RingVar(valueSlot), typeof(string), invoke.Arguments[1], analysis, ctx.HeapLocal);
        Expression? any = null;
        foreach (var field in fields) {
            var equal = Equal(valueText, Constant(field.Name, typeof(string)));
            any = any is null ? equal : OrElse(any, equal);
        }
        var resultSlot = ring.Base + ring.Count;
        ctx.RingDepth = resultSlot + 1;
        return Block([.. ring.Steps,
            Assign(ctx.RingVar(resultSlot), Condition(any!, Constant(1L), Constant(0L)))]);
    }

    private static Type? EnumerableGuardElementType(Type parameterType) {
        if (parameterType == typeof(System.Collections.IEnumerable))
            return typeof(object);
        if (parameterType.IsGenericType
            && parameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            return parameterType.GetGenericArguments()[0];
        return null;
    }

    private static void ValidateRecordFlowArgument(
        Node argument, Type? parameterType, MethodBase method, bool isStatic, int argumentIndex, Context ctx) {
        if (!CarriesRecordFlow(argument, ctx))
            return;
        if (IsAllowedRecordCrossing(method, isStatic, parameterType))
            return;
        throw RecordFlowRejection(argument, method.DeclaringType, method.Name);
    }

    private static VmCompileRejectedException RecordFlowRejection(Node at, Type? declaring, string member) =>
        new($"record-typed value passed to CLR member '{declaring?.Name}.{member}'; records have no CLR-side value semantics on the VM.",
            at: at);

    private static bool CarriesRecordFlow(Node node, Context ctx) {
        if (ctx.Analysis is not { } analysis)
            return false;
        var effective = analysis.GetNodeReplacement(node) ?? node;
        var type = analysis.GetResolvedType(effective) ?? analysis.GetResolvedType(node);
        if (type is null && effective is Member member)
            type = analysis.GetResolvedMember(member)?.MemberTypeDefinition;
        return Poly.AbstractSyntax.Analysis.RecordFlowAnalysis.IsRecordFlowType(type, analysis);
    }

    /// <summary>A CLR call argument: static record flow obeys the allow-list; object/
    /// unconstrained/interface flows are guarded at runtime, with the record string
    /// conversions routed through the runtime record ToString.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static Expression ClrCallArgument(
        int slot, Node argument, Type parameterType, MethodInfo method, bool isStatic, int argumentIndex, Context ctx) {
        if (parameterType.IsByRef)
            throw new VmCompileRejectedException(
                $"CLR method '{method.DeclaringType?.Name}.{method.Name}' has a by-ref parameter, which the VM does not support.", at: argument);
        ValidateRecordFlowArgument(argument, parameterType, method, isStatic, argumentIndex, ctx);
        var declaring = method.DeclaringType;
        var name = method.Name;
        var value = ClrArgument(slot, argument, parameterType, ctx);
        if (IsAllowedListClrMethod(declaring, name))
            return value;
        if (declaring == typeof(object) && name == "ReferenceEquals")
            return value;
        if (declaring == typeof(StringBuilder) && name == "Append" && parameterType == typeof(object))
            return EmitRuntimeRecordStringOrSelf(Convert(value, typeof(object)), ctx);
        if (declaring == typeof(string) && name == "Concat") {
            if (parameterType == typeof(object)) {
                if (method.GetParameters().Length == 1 && IsCollectionStaticType(argument, ctx)) {
                    var rawEnumerable = RecordWordToObject(argument, ctx.RingVar(slot), ctx);
                    var materialized = IsCharCollection(argument, ctx)
                        ? Call(RecordCharEnumerableToObjectArrayInfo, Convert(rawEnumerable, typeof(object)))
                        : Call(RecordEnumerableToObjectArrayInfo, Convert(rawEnumerable, typeof(object)));
                    var transformed = EmitConcatArrayTransform(materialized, ctx);
                    return Convert(Call(null, StringConcatObjectArrayInfo, transformed), typeof(object));
                }
                if (IsDefinitelyNonSyntaxValue(argument, ctx))
                    return value;
                return EmitRuntimeRecordStringOrSelf(Convert(value, typeof(object)), ctx);
            }
            if (parameterType == typeof(object[])) {
                var rawArray = RecordWordToObject(argument, ctx.RingVar(slot), ctx);
                return EmitConcatArrayTransform(rawArray, ctx);
            }
            if (parameterType.IsGenericType
                && parameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)) {
                var rawEnumerable = RecordWordToObject(argument, ctx.RingVar(slot), ctx);
                var materialized = IsCharCollection(argument, ctx)
                    ? Call(RecordCharEnumerableToObjectArrayInfo, Convert(rawEnumerable, typeof(object)))
                    : Call(RecordEnumerableToObjectArrayInfo, Convert(rawEnumerable, typeof(object)));
                var transformed = EmitConcatArrayTransform(materialized, ctx);
                if (parameterType.IsAssignableFrom(typeof(object[])))
                    return Convert(transformed, parameterType);
                var genericArguments = parameterType.GetGenericArguments();
                if (genericArguments.Length == 1) {
                    var cast = typeof(Enumerable).GetMethod(nameof(Enumerable.Cast))!
                        .MakeGenericMethod(genericArguments[0]);
                    return Call(null, cast, transformed);
                }
                throw new VmCompileRejectedException(
                    $"string.Concat over '{parameterType}' cannot carry converted record elements on the VM.", at: argument);
            }
            return value;
        }
        if (declaring == typeof(string) && name == "Format" && parameterType == typeof(object))
            return Call(RecordStringConversionArgumentInfo, Convert(value, typeof(object)),
                Constant("String.Format"));
        if (parameterType.IsValueType)
            return value;
        var rawObject = RecordWordToObject(argument, ctx.RingVar(slot), ctx);
        var elementType = EnumerableGuardElementType(parameterType);
        var guarded = Call(RecordGuardBoundaryInfo, Convert(rawObject, typeof(object)),
            Constant($"{declaring?.Name}.{name}"),
            Constant(elementType, typeof(Type)));
        return parameterType == typeof(object) ? guarded : Convert(guarded, parameterType);
    }

    private static Expression ClrConstructorArgument(
        int slot, Node argument, Type parameterType, ConstructorInfo ctor, int argumentIndex, Context ctx) {
        if (IsAllowedListCopyConstructor(ctor, parameterType))
            return ClrArgument(slot, argument, parameterType, ctx);
        ValidateRecordFlowArgument(argument, parameterType, ctor, isStatic: false, argumentIndex, ctx);
        if (parameterType.IsValueType)
            return ClrArgument(slot, argument, parameterType, ctx);
        var rawObject = RecordWordToObject(argument, ctx.RingVar(slot), ctx);
        var elementType = EnumerableGuardElementType(parameterType);
        var guarded = Call(RecordGuardBoundaryInfo, Convert(rawObject, typeof(object)),
            Constant($"{ctor.DeclaringType?.Name}..ctor"),
            Constant(elementType, typeof(Type)));
        return parameterType == typeof(object) ? guarded : Convert(guarded, parameterType);
    }

    private static Expression ClrArgument(int slot, Node argument, Type parameterType, Context ctx) {
        var sourceClr = ctx.ClrTypeOf(argument);
        return Nullable.GetUnderlyingType(parameterType) is not null
            && sourceClr is not null
            && Nullable.GetUnderlyingType(sourceClr) is not null
            ? ConvertRingWord(ctx.RingVar(slot), sourceClr, parameterType, argument, ctx,
                explicitAllowed: false, frameWord: false)
            : RingCodec.ToClr(ctx.RingVar(slot), parameterType, argument, ctx.Analysis, ctx.HeapLocal);
    }

    /// <summary>The receiver of a member call as <paramref name="target"/>: the object the call runs
    /// on. A word the ABI stores inline is the value it denotes — a number, a flag, or a temporal word
    /// decoded to its date or time — never a heap index; any other word is the object's handle. The
    /// resolved call reads it as the method's declaring type, a name-dispatched call as <c>object</c>.
    /// (#493)</summary>
    private static Expression MemberReceiver(
        Node receiver, Expression word, Type? clr, Type target, Context ctx) {
        if (ctx.KindOf(receiver) is not ValueRepresentationKind.StackScalar)
            return Convert(Call(ctx.HeapLocal, HeapUnsafeGet, Convert(word, typeof(int))), target);
        var source = TemporalWord(clr) ? clr : TemporalWord(target) ? target : clr ?? target;
        return LocalType.Decode(word, source, target, ctx.HeapLocal);
    }

    /// <summary>A scalar argument of a name-dispatched call: the word read as its own type, then boxed, so a
    /// <c>bool</c> arrives as a bool and a <c>double</c> as the double, not its IEEE bits.</summary>
    private static Expression WrapFallbackCollectionResult(Expression call, ITypeMethod? method) {
        if (method?.MemberTypeDefinition is not AstCollectionTypeDefinition collection)
            return call;
        return Call(SyntaxTagCollectionInfo, Convert(call, typeof(object)),
            Constant(collection, typeof(AstCollectionTypeDefinition)));
    }

    private static Expression ScalarArgument(Expression word, Type? clr, Context ctx) =>
        clr is null
            ? throw new VmCompileRejectedException("cannot resolve the type of a name-dispatched argument.")
            : Convert(LocalType.Decode(word, clr, clr, ctx.HeapLocal), typeof(object));

    private static bool TemporalWord(Type? clr) =>
        clr is not null && LocalType.Of(clr) is LocalType.TemporalLocal { IsWord: true };

    private static Expression MissingClrArgument(ParameterInfo parameter) {
        if (!parameter.HasDefaultValue)
            throw new VmCompileRejectedException(
                $"argument '{parameter.Name}' of '{parameter.Member.Name}' has no value.");
        var value = parameter.DefaultValue;
        if (value is null
            && parameter.ParameterType.IsValueType
            && Nullable.GetUnderlyingType(parameter.ParameterType) is null)
            return Default(parameter.ParameterType);
        return Constant(value, parameter.ParameterType);
    }

    private static object? InvokeAndUnwrap(MethodInfo method, object instance, object?[] args) {
        try {
            return method.Invoke(instance, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null) {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

}
