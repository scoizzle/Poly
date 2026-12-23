using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

using Poly.AbstractSyntax.Analysis;
using Poly.Interpretation.Analysis;
using Poly.Interpretation.Analysis.ConstantFolding;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection.CommonLanguageRuntime;

using static System.Linq.Expressions.Expression;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using ParameterModifier = Poly.AbstractSyntax.Nodes.ParameterModifier;

namespace Poly.Interpretation.Vm.Abi;

/// <summary>Direct AST-to-VM-ABI emitter — the primary (and sole) compilation path.
/// Walks the analyzed AST and emits <see cref="Expression"/> trees targeting the
/// bespoke VM ABI (<see cref="VmState"/>, ring registers, 2-word frame model,
/// heap). No intermediate primitive flattening or expansion step exists.</summary>
/// <remarks>
/// <para>This is the canonical lowering path described in
/// <see href="../../../../docs/decisions/2026-07-04-primitives-as-canonical-ir.md">primitives-as-canonical-ir.md</see>.
/// The emitter produces a single <c>Action&lt;VmState&gt;</c> delegate per program.
/// All control flow (loops, branches, try/catch/finally) uses native CLR Expression
/// nodes — no side tables or handler dispatching.</para>
///
/// <para>Key design points:</para>
/// <list type="bullet">
///   <item><b>Ring registers</b> — Values flow through <c>_r0.._rN</c> locals
///   allocated inline during the AST walk. No global pre-pass (RingAllocator).</item>
///   <item><b>Structured EH</b> — Uses native <c>Expression.TryCatchFinally</c>
///   directly for TryCatchFinally nodes.</item>
///   <item><b>Frame model</b> — 2-word header (previousFP + savedSP) with
///   compile-time-known argument/local counts.</item>
///   <item><b>Debug modes</b> — <see cref="CompilationMode.Normal"/> includes
///   DebugHook, PC tracking, and loop-tick guards; <see cref="CompilationMode.NoDebug"/> omits
///   them for maximum speed.</item>
/// </list>
/// </remarks>
public static partial class AbiEmitter {
    /// <summary>
    /// Describes a captured binding. Analysis records free bindings per
    /// <see cref="Lambda"/>; stored closures share a heap <c>long[1]</c>
    /// cell with the enclosing frame so later writes are visible.
    /// </summary>
    private sealed record Capture(Variable? Variable, Parameter? Parameter) {
        public object Binding => (object?)Variable ?? Parameter!;
    }

    // Cached reflection lookups
    /// <summary>The one out-parameter predicate: the parameter carries the <c>out</c> modifier.</summary>
    private static bool IsOutParameter(Parameter parameter) =>
        parameter.Modifier == ParameterModifier.Out;

    private static readonly MethodInfo EnsureTraceFrameSlotsInfo = Ref.Method(
        (Expression<Action<long[], int, int>>)((slots, framePos, frameSlots) =>
            VmCall.EnsureFrameSlots(slots, framePos, frameSlots)));

    private static Expression EnsureTraceFrameSlots(Context ctx, int frameSlots) =>
        Call(null, EnsureTraceFrameSlotsInfo, ctx.SlotsLocal, ctx.FramePosLocal, Constant(frameSlots));

    private static readonly MethodInfo HeapUnsafeGet = Ref<VmManagedObjectHeap>.Method(h => h.UnsafeGet(0));
    private static readonly MethodInfo HeapAllocate = Ref<VmManagedObjectHeap>.Method(h => h.Allocate(default!));
    private static readonly MethodInfo HeapRecycle = Ref<VmManagedObjectHeap>.Method(h => h.Recycle(0));
    private static readonly ConstructorInfo AstDictionaryCtor =
        typeof(Dictionary<string, object?>).GetConstructor([typeof(IEqualityComparer<string>)])!;
    private static readonly MethodInfo ObjectEquals = Ref.Method(
        (Expression<Func<object?, object?, bool>>)((a, b) => object.Equals(a, b)));

    private static readonly MethodInfo VmHeapCompare = Ref.Method(
        (Expression<Func<object?, object?, int>>)((a, b) => VmHeapComparison.Compare(a, b)));
    private static readonly MethodInfo BitOperationsPopCount = Ref.Method(
        (Expression<Func<ulong, int>>)(v => System.Numerics.BitOperations.PopCount(v)));
    private static readonly MethodInfo IDisposableDispose =
        Ref<IDisposable>.Method(d => d.Dispose());
    private static readonly ConstructorInfo InvalidOperationExceptionStringCtor =
        Ref.Constructor(() => new InvalidOperationException(""));
    private static readonly MethodInfo GetEnumeratorOrThrowInfo =
        Ref.Method((Expression<Func<object?, IEnumerator>>)(c => GetEnumeratorOrThrow(c)));
    private static readonly MethodInfo EnumeratorMoveNext =
        Ref<IEnumerator>.Method(e => e.MoveNext());
    private static readonly PropertyInfo EnumeratorCurrent =
        Ref<IEnumerator>.Property(e => e.Current);
    private static readonly MethodInfo TypeAsAbiInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, Type, long>>)((h, r, t) => RingCodec.TypeAs(h, r, t)));
    private static readonly MethodInfo UnboxNullableToLongInfo =
        Ref.Method((Expression<Func<VmManagedObjectHeap, long, long>>)((h, v) => RingCodec.UnboxNullable(h, v)));
    // Expression<Func<T>> cannot close over a ref struct (CS9244).
    private static readonly ConstructorInfo ReadOnlySpanLongArrayCtor =
        typeof(ReadOnlySpan<long>).GetConstructor([typeof(long[])])!;
    private static readonly ConstructorInfo ReadOnlySpanLongSliceCtor =
        typeof(ReadOnlySpan<long>).GetConstructor([typeof(long[]), typeof(int), typeof(int)])!;

    private static readonly ConditionalWeakTable<AnalysisResult, StaticState> AnalysisStaticScopes = new();

    public static VmProgram Emit(
        Node root,
        AnalysisResult analysis,
        CompilationMode mode = CompilationMode.Normal,
        IReadOnlyList<Parameter>? rootParameters = null) =>
        EmitWithScope(root, analysis, mode, rootParameters, staticScope: null);

    internal static VmProgram EmitWithScope(
        Node root,
        AnalysisResult analysis,
        CompilationMode mode,
        IReadOnlyList<Parameter>? rootParameters,
        VmStaticScope? staticScope) {
        var built = Build(root, analysis, mode, rootParameters, staticScope);
        var del = (Action<VmState>)built.Expression.Compile();
        return new VmProgram(del, built.MaxRingDepth,
            RootValueKind: built.RootValueKind,
            RootClrType: built.RootClrType,
            StepNodes: built.StepNodes, DebugInfo: built.DebugInfo,
            RootParameterClrTypes: built.RootParameterClrTypes,
            TypeSystem: analysis.TypeSystem) {
            Mode = mode,
            RootParameterCellSlots = built.RootParameterCellSlots
        };
    }

    /// <summary>Build the program's <see cref="LambdaExpression"/> and metadata
    /// without compiling it. <see cref="Emit"/> compiles this expression; tests and
    /// the VM README inspect it to show the produced body.</summary>
    internal static BuiltVmProgram Build(
        Node root,
        AnalysisResult analysis,
        CompilationMode mode = CompilationMode.Normal,
        IReadOnlyList<Parameter>? rootParameters = null,
        VmStaticScope? staticScope = null) {
        var state = staticScope?.State
            ?? AnalysisStaticScopes.GetValue(analysis, static _ => new StaticState());
        lock (state.CompileGate) {
            return BuildWithState(root, analysis, mode, rootParameters, state);
        }
    }

    private static BuiltVmProgram BuildWithState(
        Node root,
        AnalysisResult analysis,
        CompilationMode mode,
        IReadOnlyList<Parameter>? rootParameters,
        StaticState state) {

        var ctx = new Context {
            Mode = mode,
            Analysis = analysis,
            StaticState = state
        };
        // C1a root module bodies (SetArgs(this, params…)): slot 0 = this, params at 1+.
        // Nested CompileFunctionBody uses a fresh Context and keeps slots from 0.
        // Locals must not reuse SetArgs slots — EmitScopeStores would wipe them.
        // Ordinary root programs (no rootParameters) keep the pre-C1a layout.
        var rootArgCount = 0;
        if (rootParameters is not null) {
            ctx.IsCompiledFunctionBody = true;
            ctx.RestoreParamSlots(1);
            foreach (var parameter in rootParameters)
                ctx.DeclareParameter(parameter);
            rootArgCount = 1 + rootParameters.Count;
            ctx.ReserveFrameSlots(rootArgCount);
        }
        var body = new List<Expression>();

        var lambdas = new List<Lambda>();
        lambdas.AddRange(CollectBodyLambdas(root));
        // The root is the program block, not the compilation unit, so a stored typed-delegate
        // lambda declared inside an AST method also needs its frame in the shared lambda table.
        var seenLambdas = new HashSet<Lambda>(lambdas, ReferenceEqualityComparer.Instance);
        foreach (var source in analysis.TypeSystem.Sources.OfType<ITypeDefinitionNodeProvider>()) {
            foreach (var typeNode in source.GetTypeDefinitionNodes()) {
                void CollectStoredTypeLambdas(Node node) {
                    if (node is Lambda lambda) {
                        if (!IsStoredTypedParameterlessLambda(typeNode, lambda)
                            || !AdmissibleStoredLambdaTree(typeNode, lambda, analysis))
                            return;
                        if (seenLambdas.Add(lambda))
                            lambdas.Add(lambda);
                    }
                    foreach (var child in node.Children)
                        CollectStoredTypeLambdas(child);
                }
                CollectStoredTypeLambdas(typeNode);
            }
        }
        var capturedBindings = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var captureMeta = analysis.GetMetadata<VariableAnalysisMetadata>(root);
        if (captureMeta is not null) {
            foreach (var v in captureMeta.CapturedVariables)
                capturedBindings.Add(v);
            foreach (var p in captureMeta.CapturedParameters)
                capturedBindings.Add(p);
        }
        else {
            foreach (var lam in lambdas) {
                foreach (var cap in FindBodyCaptures(lam, analysis))
                    capturedBindings.Add(cap.Binding);
            }
        }
        ctx.CapturedBindings = capturedBindings;
        ctx.RegisterOutTargets(root, rootParameters);
        var rootParameterCellInits = ctx.EmitParameterCellInits(rootParameters ?? []);
        var rootParameterCellSlots = ctx.RootParameterCellSlots(rootParameters ?? []);
        var inlineInvoked = new HashSet<Lambda>(ReferenceEqualityComparer.Instance);
        CollectInlineInvokedLambdas(root, inlineInvoked);
        var quoteOnly = CollectQuoteOnlyLambdas(root, analysis);
        ctx.QuoteOnlyLambdas = quoteOnly;
        for (int i = 0; i < lambdas.Count; i++)
            ctx.LambdaIndexMap[lambdas[i]] = i;
        var functionTable = new Action<VmState>[lambdas.Count];
        ctx.FunctionTableExpr = Constant(functionTable);
        ctx.StaticState.FunctionTable = functionTable;
        for (int i = 0; i < lambdas.Count; i++) {
            var lam = lambdas[i];
            if (inlineInvoked.Contains(lam)) {
                functionTable[i] = _ => throw new InvalidOperationException(
                    "VM: a lambda invoked inline is emitted in the caller's frame and cannot be reached through the function table.");
                continue;
            }
            // The bridge decides a quoted lambda's body; the main emitter's rules would refuse it first.
            if (quoteOnly.Contains(lam)) {
                functionTable[i] = _ => throw new InvalidOperationException(
                    "VM: a lambda quoted for an Expression<> parameter is an expression tree and cannot be reached through the function table.");
                continue;
            }
            functionTable[i] = CompileFunctionBody(
                lam.Body, lam.Parameters, FindBodyCaptures(lam, analysis), functionTable, mode, analysis,
                capturedBindings, quoteOnlyLambdas: quoteOnly, staticState: ctx.StaticState,
                lambdaIndices: ctx.LambdaIndexMap);
            if (mode != CompilationMode.NoDebug)
                VmTracer.RegisterCallable(
                    functionTable[i], "<lambda>", lam.Parameters.Select(p => p.Name).ToArray(), hasReceiver: false,
                    LambdaProducesValue(lam, ctx));
        }

        body.Add(Label(ctx.EntryLabel));
        body.Add(Assign(ctx.SlotsLocal, ctx.SlotsInitExpression));
        body.Add(Assign(ctx.HeapLocal, ctx.HeapInitExpression));
        body.Add(Assign(ctx.FramePosLocal,
            Condition(
                Equal(Property(ctx.State, nameof(VmState.Status)),
                    Constant(InterpreterStatus.Resuming)),
                Property(ctx.State, nameof(VmState.FramePos)),
                Constant(0))));
        body.Add(Assign(ctx.InstanceHandle, ArrayAccess(ctx.SlotsLocal, ctx.FramePosLocal)));
        if (rootParameterCellInits.Count > 0) {
            body.Add(IfThen(
                NotEqual(
                    Property(ctx.State, nameof(VmState.Status)),
                    Constant(InterpreterStatus.Resuming)),
                Block([.. rootParameterCellInits, Empty()])));
        }

        if (mode != CompilationMode.NoDebug)
            ctx.DebugHookProp = Property(ctx.State, nameof(VmState.CombinedHook));

        ctx.IsRootBody = true;
        // Compile root BEFORE PC dispatch so SuspendNode resume labels are registered.
        var rootExpr = CompileStatement(root, ctx);
        // Seed one heap entry per distinct typeof type before anything can read it. Guarded so a
        // resume (which re-enters above the PC dispatch) reuses the handle it already allocated
        // instead of leaking one per resume.
        foreach (var (runtimeType, local) in ctx.TypeHandles) {
            body.Add(IfThen(
                Equal(local, Constant(0L)),
                Assign(local, Convert(
                    Call(ctx.HeapLocal, HeapAllocate,
                        Convert(Constant(runtimeType, typeof(object)), typeof(object))),
                    typeof(long)))));
        }
        body.Add(ctx.EmitPcDispatch(Goto(ctx.ExitLabel)));
        // Nested AST calls (ProbeCreate/CreateIn host jobs) allocate frames at
        // StackPointer. SetArgs writes this+params at slots[0..] without
        // advancing SP, so a nested frame at SP=0 would overwrite them. Park
        // SP past the reserved frame (runs only on a fresh start: resume jumps
        // away in PC dispatch above).
        if (rootArgCount > 0)
            body.Add(Assign(ctx.SlotsStackPointer, Constant(ctx.FrameSlotHighWater)));
        body.Add(rootExpr);
        var rootResult = ctx.RingDepth > 0
            ? new SlotLocation.Ring(ctx.RingDepth - 1, rootExpr.Type)
            : null;
        if (rootResult is not null) {
            body.Add(new SlotLocation.Frame(0).Write(ctx, rootResult.Read(ctx)));
            body.Add(Assign(ctx.SlotsStackPointer,
                Add(ctx.FramePosLocal, Constant(1))));
        }
        body.Add(Label(ctx.ExitLabel));

        var (rootKind, rootClr) = ctx.RepresentationOf(root);
        if (RootDeclaredReturnConversionType(root, analysis) is { } convertedRootType) {
            rootKind = LocalType.Of(convertedRootType).Kind;
            rootClr = convertedRootType;
        }
        var delegateExpr = Lambda<Action<VmState>>(Block(ctx.Locals, body), ctx.State);
        var debugInfo = new VmDebugInfo(mode != CompilationMode.NoDebug && rootParameters is not null
            ? ctx.FrameLayout(rootParameters)
            : ctx.VariableLayouts);
        return new BuiltVmProgram(delegateExpr, ctx.MaxRingDepth,
            rootKind is ValueRepresentationKind.Unknown ? null : rootKind,
            rootClr, ctx.StepNodes, debugInfo, ctx.RootParameterClrTypes, rootResult,
            rootParameterCellSlots);
    }

    /// <summary>When a root return was rewritten with a declared-return conversion, the root's
    /// result word has the converted type rather than the source expression's type.</summary>
    private static Type? RootDeclaredReturnConversionType(Node root, AnalysisResult analysis) {
        Type? converted = null;
        void Visit(Node node) {
            if (node is Return ret) {
                var effective = analysis.GetNodeReplacement(node) as Return ?? ret;
                if (!ReferenceEquals(effective.Value, ret.Value)
                    && analysis.GetMetadata<TypeAndMemberResolver.ReturnSlotMetadata>(effective) is { } slot
                    && slot.Type.GetRuntimeType() is { } clr)
                    converted = clr;
            }
            foreach (var child in node.Children) {
                if (child is not null)
                    Visit(child);
            }
        }
        Visit(root);
        return converted;
    }

    /// <summary>The expression and metadata produced by <see cref="Build"/>.
    /// <c>RootResult</c> is where the root's result lives — the slot the program copies
    /// out — or null for a root that leaves none.</summary>
    internal sealed record BuiltVmProgram(
        LambdaExpression Expression,
        int MaxRingDepth,
        ValueRepresentationKind? RootValueKind,
        Type? RootClrType,
        IReadOnlyList<Node>? StepNodes,
        VmDebugInfo DebugInfo,
        IReadOnlyList<Type?>? RootParameterClrTypes,
        SlotLocation? RootResult,
        IReadOnlySet<int>? RootParameterCellSlots = null);

    private static Value CompileNode(Node node, Context ctx) => CompileValue(node, ctx);

    /// <summary>Compile a node and name its value. <see cref="Value.Code"/> is the
    /// expression to run; <see cref="Value.Read"/> is the value it leaves. The
    /// location is the node's <see cref="CompiledNode.Result"/>, so a consumer that
    /// wants the value after the code has run uses <c>Read</c> and never
    /// <c>RingDepth - 1</c>.</summary>
    private static Value CompileValue(Node node, Context ctx) {
        var compiled = Compile(node, ctx);
        var read = compiled.Result is { } place ? place.Read(ctx) : compiled.Code;
        var type = compiled.Result is { } p ? LocalType.Of(p.Representation) : null;
        return new Value(compiled.Code, read, compiled.Result, type);
    }

    /// <summary>A node's value: its code, then a read of the slot that code left the result
    /// in. Every arm leaves one, so this is the only way a value is reached — there is no
    /// second value compiler, and an arm that leaves nothing fails closed here.</summary>
    private static Expression ValueOf(Node node, Context ctx) {
        var compiled = Compile(node, ctx);
        return Block(compiled.Code, compiled.RequireResult(node).Read(ctx));
    }

    /// <summary>Compile a node as a <see cref="Value"/> with its static form: pure result
    /// read and producing code kept separate. Fails closed when the node has no static type
    /// or leaves no value.</summary>
    private static Value StaticValueOf(Node node, Context ctx, Node at) {
        var compiled = Compile(node, ctx);
        var clr = ctx.StaticClrTypeOf(node)
            ?? throw new VmCompileRejectedException(
                $"cannot resolve the type of '{node}'.", at: at);
        if (compiled.Result is not { } place)
            throw new VmCompileRejectedException(
                $"'{node}' leaves no value.", at: at);
        return Value.WithForm(LocalType.Of(clr), compiled.Code, place.Read(ctx), place);
    }

    /// <summary>The one boundary-conversion helper: convert <paramref name="source"/> from its analysis CLR
    /// type to <paramref name="targetClr"/> through <see cref="ValueCast"/>. A frame-word boundary gets the
    /// target's encoded word; a typed boundary gets the target's CLR value (a typed nullable when nullable).</summary>
    private static Expression ConvertBoundary(
        Value source, Type sourceClr, Type targetClr, Node? at, Context ctx,
        bool explicitAllowed = false, bool frameWord = true) {
        var converted = source with { Form = LocalType.Of(sourceClr) };
        var target = LocalType.Of(targetClr);
        return frameWord
            ? ValueCast.CastToFrame(converted, target, @checked: false, ctx, at, explicitAllowed)
            : ValueCast.CastToClr(converted, targetClr, @checked: false, ctx, at, explicitAllowed);
    }

    /// <summary>Convert a ring word from its analysis CLR type to <paramref name="targetClr"/> through the one
    /// boundary helper, as a frame word (or typed CLR value when <paramref name="frameWord"/> is false).</summary>
    private static Expression ConvertRingWord(
        Expression word, Type sourceClr, Type targetClr, Node? at, Context ctx,
        bool explicitAllowed = false, bool frameWord = true) =>
        ConvertBoundary(
            Value.WithForm(LocalType.Of(sourceClr), Expression.Empty(), word, null),
            sourceClr, targetClr, at, ctx, explicitAllowed, frameWord);

    /// <summary>Convert a compiled value from its analysis CLR type to <paramref name="targetClr"/> through
    /// the one conversion path and return the target's frame word.</summary>
    private static Expression ConvertCompiledWord(
        Value compiled, Type sourceClr, Type targetClr, Node at, Context ctx,
        bool explicitAllowed = false) {
        var word = ConvertBoundary(compiled, sourceClr, targetClr, at, ctx, explicitAllowed, frameWord: true);
        return compiled.Place is not null ? Block(compiled.Code, word) : word;
    }

    /// <summary>A statement's ring answer: <c>0L</c> at <c>RingDepth - 1</c>. A node with no
    /// value — a loop, a branch, a jump, a throw — answers the same way a value does, so a
    /// caller never has to ask which kind of node it read. <paramref name="code"/> is a
    /// delegate so the slot is reserved before the statement compiles: the statement's own
    /// slots sit above its result instead of leaving a branch's value behind as it.</summary>
    private static Expression Statement(Context ctx, Func<Expression> code) {
        int slot = ctx.AllocSlot();
        var body = code();
        ctx.RingDepth = slot + 1;
        return Block(body, Assign(ctx.RingVar(slot), Constant(0L)));
    }

    /// <summary>Compile a node and report where its result lives. Every arm of
    /// <see cref="CompileNodeInner"/> leaves its result at the top of the ring — a node
    /// with no value leaves <c>0L</c> — so <see cref="CompiledNode.Result"/> is the slot a
    /// consumer reads. Only a node that emits no code at all has no
    /// location, and a consumer that needs one asks with
    /// <see cref="CompiledNode.RequireResult"/>, which fails closed.</summary>
    private static CompiledNode Compile(Node node, Context ctx) {
        // The emitter recurses once per tree level and once per inlined callee; both are unbounded by a counted
        // limit, so the compile refuses before the parse thread's stack runs out (#1115).
        ExecutionStack.EnsureCompileFrame();
        if (ctx.Analysis?.GetNodeReplacement(node) is { } replacement && replacement != node)
            return Compile(replacement, ctx);
        int entryDepth = ctx.RingDepth;
        var code = CompileNodeInner(node, ctx);
        // The arm's own type names the local it wrote: an IEEE arm assigns the value
        // itself, every other arm the word. Reading the reported result from the code
        // rather than from the analysis keeps producer and consumer in one answer.
        var result = ctx.RingDepth > entryDepth
            ? new SlotLocation.Ring(ctx.RingDepth - 1, code.Type)
            : null;
        return new CompiledNode(code, result);
    }

    private static Expression CompileStatement(Node node, Context ctx) {
        if (ctx.DebugHookProp is null) return CompileNode(node, ctx);
        var stores = ctx.EmitScopeStores();
        var body = CompileNode(node, ctx);
        int localCount = ctx.FrameSlotHighWater;
        Expression spanExpr = localCount == 0
            ? New(ReadOnlySpanLongArrayCtor,
                NewArrayBounds(typeof(long), Constant(0)))
            : New(ReadOnlySpanLongSliceCtor,
                ctx.SlotsLocal, ctx.FramePosLocal, Constant(localCount));
        var invoke = Block(
            EnsureTraceFrameSlots(ctx, localCount),
            Block(stores),
            Assign(Property(ctx.State, nameof(VmState.CurrentAstNode)), Constant(node)),
            Invoke(ctx.DebugHookProp, Constant(node), spanExpr, ctx.HeapLocal));
        return Block(
            IfThen(NotEqual(ctx.DebugHookProp, Constant(null, ctx.DebugHookProp.Type)),
                invoke),
            body);
    }

    private static Expression CompileNodeInner(Node node, Context ctx) {
        return node switch {
            Constant c => EmitConstant(c, ctx),
            Add n => EmitBinaryArithmetic(n.LeftHandValue, n.RightHandValue, Add, ctx),
            Subtract n => EmitBinaryArithmetic(n.LeftHandValue, n.RightHandValue, Subtract, ctx),
            Multiply n => EmitBinaryArithmetic(n.LeftHandValue, n.RightHandValue, Multiply, ctx),
            Divide n => EmitBinaryArithmetic(n.LeftHandValue, n.RightHandValue, Divide, ctx),
            Modulo n => EmitBinaryArithmetic(n.LeftHandValue, n.RightHandValue, Modulo, ctx),
            BitwiseAnd n => EmitBinaryArithmetic(n.LeftHandValue, n.RightHandValue, And, ctx),
            BitwiseOr n => EmitBinaryArithmetic(n.LeftHandValue, n.RightHandValue, Or, ctx),
            BitwiseXor n => EmitBinaryArithmetic(n.LeftHandValue, n.RightHandValue, ExclusiveOr, ctx),
            ShiftLeft n => EmitBinaryArithmetic(n.LeftHandValue, n.RightHandValue, LeftShift, ctx),
            ShiftRight n => EmitBinaryArithmetic(n.LeftHandValue, n.RightHandValue, RightShift, ctx),
            Equal n => EmitComparison(n.LeftHandValue, n.RightHandValue, Equal, ctx),
            NotEqual n => EmitComparison(n.LeftHandValue, n.RightHandValue, NotEqual, ctx),
            LessThan n => EmitComparison(n.LeftHandValue, n.RightHandValue, LessThan, ctx),
            LessThanOrEqual n => EmitComparison(n.LeftHandValue, n.RightHandValue, LessThanOrEqual, ctx),
            GreaterThan n => EmitComparison(n.LeftHandValue, n.RightHandValue, GreaterThan, ctx),
            GreaterThanOrEqual n => EmitComparison(n.LeftHandValue, n.RightHandValue, GreaterThanOrEqual, ctx),
            Variable v => EmitVariable(v, ctx),
            Default d => EmitDefault(d, ctx),
            ThisReference _ => EmitThis(ctx),
            ParameterReference => RejectCompile("ParameterReference is not a VM value; bind a Parameter."),
            NamedTypeReference or TypeReference =>
                RejectCompile("Type name is not a VM value; use it as a Member/Invoke/New receiver."),
            NullForgiving n => CompileNode(n.Operand, ctx),
            TypeAs t => EmitTypeAs(t, ctx),
            TypeCast t => EmitTypeCast(t, ctx),
            Await aw => EmitAwait(aw, ctx),
            TypeOf t => EmitTypeOf(t, ctx),
            ThrowExpression te => EmitThrow(new ThrowStatement(te.Value), ctx),
            Not n => EmitNot(n, ctx),
            UnaryMinus n => EmitUnaryMinus(n, ctx),
            BitwiseNot n => EmitBitwiseNot(n, ctx),
            Conditional c => EmitConditional(c, ctx),
            Coalesce n => EmitCoalesce(n, ctx),
            And n => EmitLogicalAnd(n, ctx),
            Or n => EmitLogicalOr(n, ctx),
            PopCount pc => EmitPopCount(pc, ctx),
            Member m => EmitMember(m, ctx),
            TypeIs t => EmitTypeIs(t, ctx),
            Return r => Statement(ctx, () => EmitReturn(r, ctx)),
            IfStatement ifStmt => Statement(ctx, () => EmitIfStatement(ifStmt, ctx)),
            WhileLoop wl => Statement(ctx, () => EmitWhileLoop(wl, ctx)),
            DoWhileLoop dwl => Statement(ctx, () => EmitDoWhileLoop(dwl, ctx)),
            ForLoop fl => Statement(ctx, () => EmitForLoop(fl, ctx)),
            ForEachLoop fel => Statement(ctx, () => EmitForEachLoop(fel, ctx)),
            BreakStatement bs => Statement(ctx, () => EmitBreakStatement(bs, ctx)),
            ContinueStatement cs => Statement(ctx, () => EmitContinueStatement(cs, ctx)),
            GotoStatement gs => Statement(ctx, () => EmitGotoStatement(gs, ctx)),
            YieldStatement ys => Statement(ctx, () => EmitYield(ys, ctx)),
            // A label is a marker over its statement and answers with that statement's
            // result, so it adds no slot of its own.
            LabelDeclaration ld => EmitLabelDeclaration(ld, ctx),
            ThrowStatement ts => Statement(ctx, () => EmitThrow(ts, ctx)),
            // A try answers with its try block's result, so it adds no slot of its own —
            // the classifier reads a TryCatchFinally as what its try block yields.
            TryCatchFinally tcf => EmitTryCatchFinally(tcf, ctx),
            UsingStatement us => Statement(ctx, () => EmitUsingStatement(us, ctx)),
            // Transparent, not a statement: a comment emits nothing and leaves whatever the
            // previous statement put on the ring, so `[x, comment]` still yields x. It has no
            // ring location, and a consumer that asks for one fails closed.
            Comment => Empty(),
            SuspendNode sn => Statement(ctx, () => EmitSuspendNode(sn, ctx)),
            Assignment a => EmitAssignment(a, ctx),
            Block b => EmitBlock(b, ctx),
            Parameter p => EmitParameter(p, ctx),
            Lambda l => EmitLambda(l, ctx),
            Invoke inv => EmitInvoke(inv, ctx),
            InterpolatedString interp => EmitInterpolatedString(interp, ctx),
            New n => EmitNew(n, ctx),
            TargetTypedNew n => EmitNewCore(n, n.Arguments, null, ctx),
            CollectionExpression n => EmitCollectionExpression(n, ctx),
            Poly.AbstractSyntax.Nodes.SwitchExpression n => EmitSwitchExpression(n, ctx),
            NewArray n => EmitNewArray(n, ctx),
            IndexAccess n => EmitIndexAccess(n, ctx),
            StridedSetBits ssb => EmitStridedSetBits(ssb, ctx),
            SwitchStatement sw => EmitSwitch(sw, ctx),
            WithExpression withExpression => EmitWith(withExpression, ctx),
            BaseConstructorInvocationNode baseCtor => throw new VmCompileRejectedException(
                "'base' is valid only as a member access receiver or in a constructor initializer (CS0175).", at: baseCtor),
            AttributeNode or AttributedNode or CollectionTypeReference
                or CompilationUnitNode or ConstructorDefinitionNode or FieldDefinitionNode
                or MapTypeReference or MethodDefinitionNode or OptionalTypeReference
                or PropertyDefinitionNode or PropertyGetterDefinitionNode
                or PropertyInitializerDefinitionNode or PropertySetterDefinitionNode
                or ResolvedTypeReference or TypeDefinitionNode or UnionTypeReference =>
                throw new NotSupportedException($"AbiEmitter: unsupported node type {node.GetType().Name}"),
            ExtensionNode =>
                throw new NotSupportedException($"AbiEmitter: unsupported node type {node.GetType().Name}")
        };
    }

    private static Expression RejectCompile(string message) =>
        throw new VmCompileRejectedException(message);

    /// <summary>A rejection a nested-frame fallback must propagate, not swallow: the body
    /// it rejected would otherwise compile into a frame no resume can re-enter.</summary>
    private sealed class UnresumableBodyRejection(string reason) : VmCompileRejectedException(reason);

    private static Expression EmitConstant(Constant c, Context ctx) {
        if (c.Value is double d)
            return Assign(ctx.HoldRing(typeof(double)), Constant(d));
        if (c.Value is float f)
            return Assign(ctx.HoldRing(typeof(float)), Constant(f));
        // An int literal is an int: its boxed CLR type is the width analysis resolves for
        // the constant, so the slot carries the same width and an all-int expression pays
        // no conversion between a variable and a literal.
        if (c.Value is int i)
            return Assign(ctx.HoldRing(typeof(int)), Constant(i));
        if (RingCodec.TryInlineConstant(c.Value, out long val))
            return Assign(ctx.HoldRing(typeof(long)), Constant(val));
        return Assign(ctx.HoldRing(typeof(long)),
            RingCodec.Box(Convert(Constant(c.Value), typeof(object)), ctx.HeapLocal));
    }

    private static bool IsOwnGenericFactoryForwarding(Node n, IReadOnlyList<Node> arguments, AstTypeDefinition created, Context ctx) =>
        arguments.Count > 0
        && created.Syntax.GenericParameters is { Count: > 0 } parameters
        && arguments.All(argument => argument is Parameter parameter
            && ctx.Analysis?.GetResolvedType(parameter) is { } parameterType
            && parameters.Any(generic => string.Equals(generic.Name, parameterType.Name, StringComparison.Ordinal)));

    private static Value CompileMemberReceiver(Node receiver, Context ctx) =>
        receiver is BaseConstructorInvocationNode ? CompileNode(new ThisReference(), ctx) : CompileNode(receiver, ctx);

    private static Expression EmitNew(New n, Context ctx) =>
        EmitNewCore(n, n.Arguments, n.Type, ctx);

    private static Expression EmitNewCore(Node n, IReadOnlyList<Node> arguments, Node? typeSyntax, Context ctx) {
        if (ctx.Analysis?.GetResolvedType(n) is AstTypeDefinition { Form: TypeDeclarationForm.Class } created
            && (created.HasForeignOpenTypeArguments
                || (created.HasOpenTypeArguments && !IsOwnGenericFactoryForwarding(n, arguments, created, ctx))))
            throw new VmCompileRejectedException(
                $"cannot construct '{created.FullName}' over an open type parameter.", at: n);
        var resolved = ctx.Analysis?.GetResolvedMember(n);
        if (resolved is AstConstructorDefinition astCtor)
            return EmitAstNew(n, typeSyntax, arguments, astCtor, ctx);
        if (resolved is AstCollectionParameterlessConstructor or AstCollectionCopyConstructor)
            return EmitSyntheticCollection(n, arguments, (AstCollectionTypeDefinition)resolved.DeclaringTypeDefinition, ctx);

        ConstructorInfo? ctor = (resolved as ClrConstructor)?.ConstructorInfo;
        Type? targetType = ctx.TryClrType(n) ?? (typeSyntax is null ? null : ctx.TryClrType(typeSyntax));
        if (ctor is not null) {
            var args = ctx.OpenRing();
            int[] argSlots = new int[arguments.Count];
            for (int i = 0; i < arguments.Count; i++)
                argSlots[i] = args.Add(CompileNode(arguments[i], ctx));
            var ctorParams = ctor.GetParameters();
            var ctorArgs = new Expression[ctorParams.Length];
            for (int i = 0; i < ctorParams.Length; i++) {
                var paramType = ctorParams[i].ParameterType;
                if (i < arguments.Count) {
                    ctorArgs[i] = ClrConstructorArgument(argSlots[i], arguments[i], paramType, ctor, i, ctx);
                }
                else if (ctorParams[i].HasDefaultValue) {
                    ctorArgs[i] = Constant(ctorParams[i].DefaultValue, paramType);
                }
                else {
                    throw new VmCompileRejectedException(
                        $"constructor argument {i} has no value.");
                }
            }
            var newExpr = New(ctor, ctorArgs);
            int slot = ctx.AllocSlot();
            ctx.RingDepth = slot + 1;
            // An inline value (a temporal word, an int, an IEEE bit pattern) is the
            // word itself. Boxing it and then reading the handle as that word returns
            // the default.
            Expression stored = targetType is not null && RingCodec.IsInline(targetType)
                ? LocalType.Encode(newExpr, targetType, ctx.HeapLocal)
                : Convert(
                    Call(ctx.HeapLocal, HeapAllocate, Convert(newExpr, typeof(object))),
                    typeof(long));
            return args.Then(Assign(ctx.RingVar(slot), stored));
        }
        var typeName = targetType?.Name ?? typeSyntax?.ToString() ?? "type";
        throw new VmCompileRejectedException(
            $"no matching constructor for {typeName} with {arguments.Count} argument(s).", at: n);
    }

    /// <summary>
    /// <c>new List&lt;Entity&gt;()</c> and <c>new List&lt;Entity&gt;(items)</c>. The
    /// element is an AST type, so the collection is not a closed CLR
    /// <c>List&lt;T&gt;</c>. The instance is <c>List&lt;object&gt;</c> (or
    /// <c>HashSet&lt;object&gt;</c>), which <c>Add</c> finds by name.
    /// </summary>
    private static Expression EmitSyntheticCollection(Node n, IReadOnlyList<Node> arguments, AstCollectionTypeDefinition collection, Context ctx) {
        var seq = new List<Expression>();
        Expression created;
        if (arguments.Count == 0) {
            created = Call(null, NewEmptyCollectionInfo, Constant((int)collection.Kind));
        }
        else {
            var ring = ctx.OpenRing();
            int got = ring.Add(CompileNode(arguments[0], ctx));
            seq.AddRange(ring.Steps);
            var source = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(ctx.RingVar(got), typeof(int)));
            created = Call(null, CopyCollectionInfo, Constant((int)collection.Kind), source);
        }
        created = Call(SyntaxTagCollectionInfo, Convert(created, typeof(object)),
            Constant(collection, typeof(AstCollectionTypeDefinition)));
        int slot = ctx.AllocSlot();
        var handle = Call(ctx.HeapLocal, HeapAllocate, created);
        ctx.RingDepth = slot + 1;
        seq.Add(Assign(ctx.RingVar(slot), Convert(handle, typeof(long))));
        return Block(seq);
    }

    private static readonly MethodInfo NewEmptyCollectionInfo = Ref.Method((Expression<Func<int, object>>)(kind => NewEmptyCollection(kind)));
    private static readonly MethodInfo CollectionItemReadInfo =
        Ref.Method((Expression<Func<object?, int, object?>>)((collection, index) => ReadCollectionItem(collection, index)));
    private static readonly MethodInfo CollectionItemWriteInfo =
        Ref.Method((Expression<Action<object?, int, object?>>)((collection, index, value) => WriteCollectionItem(collection, index, value)));

    private static object? ReadCollectionItem(object? collection, int index) =>
        collection is System.Collections.IList list
            ? list[index]
            : throw new InvalidOperationException(
                $"collection type '{collection?.GetType().Name ?? "null"}' has no list indexer.");

    private static void WriteCollectionItem(object? collection, int index, object? value) {
        if (collection is not System.Collections.IList list)
            throw new InvalidOperationException(
                $"collection type '{collection?.GetType().Name ?? "null"}' has no list indexer.");
        list[index] = value;
    }

    private static bool IsListStorageType(ITypeDefinition? type) => type switch {
        AstCollectionTypeDefinition { Kind: CollectionKind.List } => true,
        ClrTypeDefinition clr => !clr.RuntimeType.IsArray
            && typeof(System.Collections.IList).IsAssignableFrom(clr.RuntimeType),
        _ => false
    };

    /// <summary>A compiled value as the CLR object stored in a synthetic list element of <paramref name="elementType"/>.</summary>
    private static Expression CollectionElementObject(
        Node node, Expression word, ITypeDefinition elementType, Context ctx, Type? sourceClr = null) {
        if (elementType is AstTypeDefinition or AstCollectionTypeDefinition)
            return RecordWordToObject(node, word, ctx);
        var clr = elementType.GetRuntimeType();
        if (clr is { IsValueType: true }) {
            var source = sourceClr ?? ctx.ClrTypeOf(node) ?? clr;
            return Convert(LocalType.Decode(word, source, clr, ctx.HeapLocal), typeof(object));
        }
        if (clr is not null && clr != typeof(object))
            return RecordWordToObject(node, word, ctx);
        return RingCodec.IsStackScalar(node, ctx.Analysis)
            ? ScalarArgument(word, ctx.ClrTypeOf(node), ctx)
            : RecordWordToObject(node, word, ctx);
    }

    /// <summary>A synthetic list element back as the frame word of <paramref name="elementType"/>.</summary>
    private static Expression CollectionElementWord(
        Expression itemObject, ITypeDefinition elementType, Context ctx) {
        if (elementType is AstTypeDefinition or AstCollectionTypeDefinition)
            return RingCodec.Box(itemObject, ctx.HeapLocal);
        var clr = elementType.GetRuntimeType();
        if (clr is { IsValueType: true })
            return LocalType.Encode(Convert(itemObject, clr), clr, ctx.HeapLocal);
        return RingCodec.Box(itemObject, ctx.HeapLocal);
    }

    private static readonly MethodInfo CopyCollectionInfo = Ref.Method((Expression<Func<int, object?, object>>)((kind, source) => CopyCollection(kind, source)));

    private static object NewEmptyCollection(int kind) => (CollectionKind)kind switch {
        CollectionKind.Set => new HashSet<object>(),
        CollectionKind.List => new List<object>(),
        _ => throw new VmCompileRejectedException(
            $"synthetic {(CollectionKind)kind} has no parameterless constructor.")
    };

    private static object CopyCollection(int kind, object? source) {
        ArgumentNullException.ThrowIfNull(source);
        var items = source as IEnumerable
            ?? throw new InvalidOperationException(
                $"Collection constructor source '{source.GetType().Name}' is not IEnumerable.");
        switch ((CollectionKind)kind) {
            case CollectionKind.Set: {
                    var set = new HashSet<object>();
                    foreach (var item in items)
                        set.Add(item!);
                    return set;
                }
            case CollectionKind.List: {
                    var list = new List<object>();
                    foreach (var item in items)
                        list.Add(item!);
                    return list;
                }
            default:
                throw new VmCompileRejectedException(
                    $"synthetic {(CollectionKind)kind} has no copy constructor.");
        }
    }

    /// <summary>
    /// AST <c>new</c> allocates <see cref="Dictionary{TKey,TValue}"/> and, when the
    /// constructor body is non-empty, runs that body as its own VM function.
    /// Frame slot 0 is the new handle (<c>this</c>); parameters follow it.
    /// The <c>new</c> result is the dictionary handle. A constructor
    /// <c>return</c> stays inside that function and is not the result.
    /// </summary>
    private static Expression EmitAstNew(Node n, Node? typeSyntax, IReadOnlyList<Node> arguments, AstConstructorDefinition astCtor, Context ctx) {
        var definition = astCtor.Definition;
        var parameters = definition.Parameters ?? [];
        var seq = new List<Expression>();
        var ctorExpanded = ctx.Analysis?.GetMetadata<ParamsExpansionMetadata>(n)?.Expanded ?? false;
        var argumentPlan = EmitAstArguments(n, arguments, parameters, astCtor.Parameters.ToArray(),
            "constructor", seq, ctx, astCtor.DeclaringTypeDefinition as AstTypeDefinition, ctorExpanded);
        var args = argumentPlan.Words;

        int slot = ctx.AllocSlot();
        ctx.RingDepth = slot + 1;
        var dict = New(AstDictionaryCtor, Constant(StringComparer.Ordinal));
        var handle = Call(ctx.HeapLocal, HeapAllocate, Convert(dict, typeof(object)));
        seq.Add(Assign(ctx.RingVar(slot), Convert(handle, typeof(long))));
        var syntaxType = astCtor.DeclaringTypeDefinition as AstTypeDefinition
            ?? ctx.Analysis?.GetResolvedType(n) as AstTypeDefinition;
        if (syntaxType is not null
            && ctx.ClosedOwnerType is { IsClosedGeneric: true } closedOwner
            && syntaxType.CloseWithOwner(closedOwner) is AstTypeDefinition closedSyntax
            && !closedSyntax.HasOpenTypeArguments
            && !(closedSyntax.GenericParameters.Any() && !closedSyntax.IsClosedGeneric))
            syntaxType = closedSyntax;
        if (syntaxType is not null && IsOpenGenericReference(syntaxType))
            throw new VmCompileRejectedException(
                $"cannot construct '{syntaxType.FullName}' without a closed owner type.", at: n);
        if (syntaxType is not null) {
            seq.Add(Call(null, SyntaxTagHandleInfo, ctx.HeapLocal, ctx.RingVar(slot), Constant(syntaxType, typeof(AstTypeDefinition))));
            if (syntaxType.Form is TypeDeclarationForm.Record or TypeDeclarationForm.Class) {
                var defaultBagObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(ctx.RingVar(slot), typeof(int)));
                AppendDefaultStoredMembers(syntaxType, defaultBagObj, seq);
            }
        }

        // A positional record's synthesized primary constructor stores each parameter into its property.
        if (syntaxType is { Form: TypeDeclarationForm.Record }
            && definition.Body is null
            && ReferenceEquals(definition.Parameters, syntaxType.Syntax.PrimaryConstructorParameters)
            && parameters.Count == args.Count) {
            var bagObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(ctx.RingVar(slot), typeof(int)));
            var declaredParameters = astCtor.Parameters.ToArray();
            for (int i = 0; i < parameters.Count; i++) {
                var declaredClr = declaredParameters[i].ParameterTypeDefinition.GetRuntimeType();
                Expression obj;
                if (OwnerGenericParameterOf(parameters[i].TypeReference, syntaxType).IsErased)
                    obj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(args[i], typeof(int)));
                else
                    obj = RecordFrameWordValue(i < arguments.Count ? arguments[i] : null, args[i], declaredClr, ctx);
                seq.Add(Call(RecordSetMemberInfo, bagObj, Constant(parameters[i].Name), obj));
            }
        }

        var baseCall = syntaxType is null ? null : ResolveBaseConstructor(definition, syntaxType, ctx);
        if (!HasExecutableBody(definition.Body) && baseCall is null) {
            seq.Add(ctx.RingVar(slot));
            return Block(seq);
        }

        var body = definition.Body ?? new Block([]);
        var table = TryCompileAstCallable(
            definition, body, parameters, ctx, instanceSlot: true, rejection: out var rejection,
            closedOwner: ClosedMemberOwner(syntaxType, astCtor.DeclaringTypeDefinition as AstTypeDefinition),
            constructorDefinition: definition,
            constructorOwner: syntaxType)
            ?? throw new VmCompileRejectedException(
                "AST constructor body could not be compiled. " + (rejection is null ? "" : VmCompileRejectedException.ReasonOf(rejection)), rejection, n);
        var inits = new List<Expression>(parameters.Count + 1) { ctx.RingVar(slot) };
        inits.AddRange(args);

        var ignored = Variable(typeof(long), "_astCtor");
        seq.Add(Assign(ignored, EmitCallFrame(ArrayIndex(Constant(table), Constant(0)), inits, ctx)));
        seq.Add(ctx.RingVar(slot));
        return Block([ignored], seq);
    }

    private readonly record struct BaseConstructorCall(
        AstConstructorDefinition Constructor, IReadOnlyList<Node> Arguments, Node? At);

    /// <summary>The base constructor a derived constructor invokes (explicit <c>: base(args)</c> or
    /// implicit parameterless <c>base()</c>), resolved on the closed base view. An explicit base call uses
    /// the analyzer's constructor resolution — the same binding <c>new</c> uses — and maps its resolved
    /// definition onto the closed base view.</summary>
    private static BaseConstructorCall? ResolveBaseConstructor(
        ConstructorDefinitionNode definition, AstTypeDefinition owner, Context ctx) {
        if (owner.BaseType is not AstTypeDefinition {
                Form: TypeDeclarationForm.Class or TypeDeclarationForm.Record or TypeDeclarationForm.Struct
            } baseType)
            return null;
        var candidates = baseType.Constructors.OfType<AstConstructorDefinition>().ToArray();
        if (definition.BaseConstructorInvocation is { } baseInvocation) {
            IReadOnlyList<Node> arguments = baseInvocation.Arguments.Cast<Node>().ToArray();
            if (candidates.Length == 0) {
                if (arguments.Count == 0)
                    return null;
                throw new VmCompileRejectedException(
                    $"base type '{baseType.Name}' has no constructor taking {arguments.Count} argument(s).", at: baseInvocation);
            }
            if (ctx.Analysis?.GetResolvedMember(baseInvocation) is not AstConstructorDefinition resolved)
                throw new VmCompileRejectedException(
                    $"base type '{baseType.Name}' has no matching constructor for {arguments.Count} argument(s).", at: baseInvocation);
            var constructor = candidates.FirstOrDefault(candidate =>
                ReferenceEquals(candidate.Definition, resolved.Definition));
            if (constructor is null)
                throw new VmCompileRejectedException(
                    $"base type '{baseType.Name}' has no matching constructor for {arguments.Count} argument(s).", at: baseInvocation);
            return new BaseConstructorCall(constructor, arguments, baseInvocation);
        }
        if (definition.BaseCall is { } baseCall) {
            var constructor = candidates.FirstOrDefault(candidate =>
                candidate.Parameters.Count() == baseCall.Count
                || (candidate.Parameters.Count() > baseCall.Count && candidate.Parameters.Skip(baseCall.Count).All(parameter => parameter.IsOptional)));
            if (constructor is null) {
                if (candidates.Length == 0 && baseCall.Count == 0)
                    return null;
                throw new VmCompileRejectedException(
                    $"base type '{baseType.Name}' has no matching constructor for {baseCall.Count} argument(s).", at: definition);
            }
            return new BaseConstructorCall(constructor, baseCall, definition);
        }
        var parameterless = candidates.FirstOrDefault(candidate =>
            candidate.Parameters.All(parameter => parameter.IsOptional));
        return parameterless is null ? null : new BaseConstructorCall(parameterless, [], definition);
    }

    /// <summary>Compiles the base constructor call as a prelude inside the derived constructor frame,
    /// so base initializer arguments can read the derived constructor's parameters and the base body
    /// runs on the same receiver before the derived body.</summary>
    private static Expression? CompileBaseConstructorPrelude(
        ConstructorDefinitionNode definition, AstTypeDefinition owner, Context fnCtx) {
        if (ResolveBaseConstructor(definition, owner, fnCtx) is not { } call)
            return null;
        var baseOwner = owner.BaseType as AstTypeDefinition;
        if (baseOwner is null)
            return null;
        var baseCtor = call.Constructor;
        var baseBody = baseCtor.Definition.Body ?? new Block([]);
        var baseTable = TryCompileAstCallable(
            baseCtor.Definition, baseBody, baseCtor.Definition.Parameters ?? [], fnCtx,
            instanceSlot: true, rejection: out var rejection,
            closedOwner: baseOwner,
            constructorDefinition: baseCtor.Definition,
            constructorOwner: baseOwner)
            ?? throw new VmCompileRejectedException(
                $"base constructor could not be compiled. {VmCompileRejectedException.ReasonOf(rejection ?? new InvalidOperationException())}",
                rejection, call.At ?? (Node)definition);
        using var scope = fnCtx.OpenRingScope();
        var steps = new List<Expression>();
        var basePlan = EmitAstArguments(
            call.At ?? (Node)definition,
            call.Arguments,
            baseCtor.Definition.Parameters ?? [],
            baseCtor.Parameters.ToArray(),
            "base constructor",
            steps,
            fnCtx,
            baseCtor.DeclaringTypeDefinition as AstTypeDefinition);
        var baseWords = basePlan.Words;
        var inits = new List<Expression>(baseWords.Count + 1) { fnCtx.InstanceHandle };
        inits.AddRange(baseWords);
        var ignored = Variable(typeof(long), "_baseCtor");
        steps.Add(Assign(ignored, EmitCallFrame(ArrayIndex(Constant(baseTable), Constant(0)), inits, fnCtx)));
        return Block([ignored], steps);
    }

    private static readonly MethodInfo BuildCollectionArrayInfo = Ref.Method(
        (Expression<Func<Type, bool[], object?[], object>>)((elementType, spreads, parts) =>
            BuildCollectionArray(elementType, spreads, parts)));
    private static readonly MethodInfo BuildCollectionListInfo = Ref.Method(
        (Expression<Func<Type, bool[], object?[], object>>)((elementType, spreads, parts) =>
            BuildCollectionList(elementType, spreads, parts)));

    private static List<object?> FlattenCollectionParts(bool[] spreads, object?[] parts) {
        var items = new List<object?>();
        for (var i = 0; i < parts.Length; i++) {
            if (i < spreads.Length && spreads[i]) {
                if (parts[i] is not IEnumerable source)
                    throw new InvalidOperationException("A collection spread source is not enumerable.");
                foreach (var item in source)
                    items.Add(item);
            }
            else {
                items.Add(parts[i]);
            }
        }
        return items;
    }

    private static long RawCollectionWord(object? item, Type elementType) {
        if (item is null)
            return 0L;
        if (elementType == typeof(double))
            return item is double d ? BitConverter.DoubleToInt64Bits(d)
                : item is long bits ? bits
                : BitConverter.DoubleToInt64Bits(System.Convert.ToDouble(item));
        if (elementType == typeof(float))
            return item is float f ? BitConverter.DoubleToInt64Bits(f)
                : item is long fbits ? fbits
                : BitConverter.DoubleToInt64Bits(System.Convert.ToDouble(item));
        if (elementType == typeof(bool))
            return System.Convert.ToBoolean(item) ? 1L : 0L;
        if (elementType == typeof(char))
            return System.Convert.ToUInt16(System.Convert.ToChar(item));
        if (elementType == typeof(ulong))
            return unchecked((long)System.Convert.ToUInt64(item));
        if (elementType == typeof(uint))
            return System.Convert.ToUInt32(item);
        if (elementType == typeof(ushort))
            return System.Convert.ToUInt16(item);
        if (elementType == typeof(byte))
            return System.Convert.ToByte(item);
        if (elementType == typeof(sbyte))
            return System.Convert.ToSByte(item);
        if (elementType == typeof(short))
            return System.Convert.ToInt16(item);
        if (elementType == typeof(nint))
            return item is nint ni ? ni : System.Convert.ToInt64(item);
        if (elementType == typeof(nuint))
            return unchecked((long)(nuint)(item is nuint nu ? nu : System.Convert.ToUInt64(item)));
        return System.Convert.ToInt64(item);
    }

    private static object BuildCollectionArray(Type elementType, bool[] spreads, object?[] parts) {
        var items = FlattenCollectionParts(spreads, parts);
        if (elementType.IsValueType) {
            var array = new long[items.Count];
            for (var i = 0; i < items.Count; i++)
                array[i] = RawCollectionWord(items[i], elementType);
            return array;
        }
        var objects = new object?[items.Count];
        for (var i = 0; i < items.Count; i++)
            objects[i] = items[i];
        return objects;
    }

    private static object BuildCollectionList(Type elementType, bool[] spreads, object?[] parts) {
        var items = FlattenCollectionParts(spreads, parts);
        var listType = typeof(List<>).MakeGenericType(elementType);
        var list = (IList)Activator.CreateInstance(listType)!;
        foreach (var item in items) {
            if (elementType.IsValueType) {
                object? value = item;
                if (item is long raw && elementType != typeof(long)) {
                    if (elementType == typeof(double)) value = BitConverter.Int64BitsToDouble(raw);
                    else if (elementType == typeof(float)) value = (float)BitConverter.Int64BitsToDouble(raw);
                    else if (elementType == typeof(int)) value = checked((int)raw);
                    else if (elementType == typeof(uint)) value = checked((uint)raw);
                    else if (elementType == typeof(bool)) value = raw != 0;
                    else if (elementType == typeof(char)) value = (char)raw;
                    else if (elementType == typeof(byte)) value = checked((byte)raw);
                    else if (elementType == typeof(sbyte)) value = checked((sbyte)raw);
                    else if (elementType == typeof(short)) value = checked((short)raw);
                    else if (elementType == typeof(ushort)) value = checked((ushort)raw);
                    else if (elementType == typeof(ulong)) value = unchecked((ulong)raw);
                    else if (elementType == typeof(nint)) value = (nint)raw;
                    else if (elementType == typeof(nuint)) value = (nuint)raw;
                }
                list.Add(value is null ? null : System.Convert.ChangeType(value, elementType));
            }
            else {
                list.Add(item is null ? null : (elementType == typeof(object) || elementType.IsInstanceOfType(item)
                    ? item : System.Convert.ChangeType(item, elementType)));
            }
        }
        return list;
    }

    private static Expression EmitCollectionExpression(CollectionExpression expression, Context ctx) {
        var target = ctx.Analysis?.GetResolvedType(expression)
            ?? throw new VmCompileRejectedException("collection expression has no resolved target type.", at: expression);
        var elementDefinition = ctx.Analysis!.TypeSystem.ElementType(target)
            ?? throw new VmCompileRejectedException(
                $"collection expression target type '{target.Name}' has no element type.", at: expression);
        var elementClr = elementDefinition.GetRuntimeType();
        var targetClr = target.GetRuntimeType();
        var isArray = targetClr?.IsArray == true
            || target is AstCollectionTypeDefinition { Kind: CollectionKind.Array };
        var elementType = elementClr ?? typeof(object);
        if (isArray && elementType.IsValueType && !RingCodec.IsInline(elementType))
            throw new VmCompileRejectedException(
                $"a collection expression array of '{elementType.Name}' is not supported.", at: expression);
        var ring = ctx.OpenRing();
        var slots = new List<int>();
        var partNodes = new List<Node>();
        var spreads = new bool[expression.Elements.Count];
        for (var i = 0; i < expression.Elements.Count; i++) {
            var element = expression.Elements[i];
            spreads[i] = element.IsSpread;
            slots.Add(ring.Add(CompileNode(element.Value, ctx)));
            partNodes.Add(element.Value);
        }
        var partExpressions = new Expression[slots.Count];
        for (var i = 0; i < slots.Count; i++) {
            var word = ctx.RingVar(slots[i]);
            var value = RecordWordToObject(partNodes[i], word, ctx);
            partExpressions[i] = Convert(value, typeof(object));
        }
        var partsArray = NewArrayInit(typeof(object), partExpressions);
        var spreadArray = Constant(spreads, typeof(bool[]));
        Expression built = isArray
            ? Call(null, BuildCollectionArrayInfo, Constant(elementType, typeof(Type)), spreadArray, partsArray)
            : Call(null, BuildCollectionListInfo, Constant(elementType, typeof(Type)), spreadArray, partsArray);
        int slot = ctx.AllocSlot();
        ctx.RingDepth = slot + 1;
        var handle = Call(ctx.HeapLocal, HeapAllocate, Convert(built, typeof(object)));
        return ring.Then(Assign(ctx.RingVar(slot), Convert(handle, typeof(long))));
    }

    private static Expression EmitSwitchExpression(Poly.AbstractSyntax.Nodes.SwitchExpression sw, Context ctx) {
        var ring = ctx.OpenRing();
        var value = ring.AddValue(CompileNode(sw.Value, ctx));
        var savedDepth = value.RingSlot + 1;
        var outValue = ctx.Reserve();
        ctx.RingDepth = savedDepth;
        Expression rest = Assign(outValue.Read, Constant(0L));
        for (var i = sw.Arms.Count - 1; i >= 0; i--) {
            var arm = sw.Arms[i];
            Expression armBody;
            using (ctx.OpenRingScope()) {
                var body = Compile(arm.Value, ctx);
                armBody = Block(body.Code, Assign(outValue.Read, RingCodec.ToWord(body.RequireResult(arm.Value).Read(ctx))));
            }
            Expression matched = armBody;
            if (arm.When is not null) {
                var guardLocal = Variable(typeof(bool), "_guard");
                using (ctx.OpenRingScope()) {
                    var guard = CompileConditionAsBool(arm.When, ctx);
                    matched = Block([guardLocal], Assign(guardLocal, guard),
                        IfThenElse(guardLocal, armBody, rest));
                }
            }
            if (arm.Pattern is null) {
                rest = matched;
                continue;
            }
            Expression patternCode;
            Expression test;
            using (ctx.OpenRingScope()) {
                var pattern = Compile(arm.Pattern, ctx);
                patternCode = pattern.Code;
                test = Equal(value.Read, RingCodec.ToWord(pattern.RequireResult(arm.Pattern).Read(ctx)));
            }
            rest = Block(patternCode, IfThenElse(test, matched, rest));
        }
        ctx.RingDepth = outValue.RingSlot + 1;
        return ring.Then(Block(rest, outValue.Read));
    }

    private static Expression EmitNewArray(NewArray n, Context ctx) =>
        EmitNewArray(n, ctx, cacheLocal: null);

    /// <summary>Create an array. When <paramref name="cacheLocal"/> is supplied the one
    /// array built here is bound to it <em>and</em> to the heap: a promoted definition
    /// allocates once, so the local and the variable's slot hold the same object.</summary>
    private static Expression EmitNewArray(NewArray n, Context ctx, ParameterExpression? cacheLocal) {
        var ring = ctx.OpenRing();
        var lenSlot = ring.AddValue(CompileNode(n.Length, ctx));
        var slot = ctx.Reserve();
        // A VM array stores scalar slots in a `long[]` and heap handles in an `object[]`;
        // the index routes key on the element's CLR value-type-ness, so creation must agree
        // (a ground-type element such as `long` used to become `object`).
        // A value-type element that is not a ring slot (decimal, Guid) is a heap
        // handle, and a fresh array's zero slot would be the null handle, not default(T);
        // reject the optional spelling rather than read null where C# gives the default.
        var elementClr = ArrayElementClrType(n.ElementType, ctx);
        if ((n.ElementType is OptionalTypeReference && elementClr is null or { IsValueType: true })
            || (elementClr is { IsValueType: true } nonSlot && !RingCodec.IsInline(nonSlot))) {
            throw new VmCompileRejectedException(
                $"an array of '{elementClr?.Name ?? "?"}' is not supported.");
        }
        // Always a heap array here. The frame-local small-array encoding was removed: it was
        // not readable through a member access and no caller tracked its base offset.
        Type elemType = RingCodec.ArraySlotElementType(elementClr);
        var arr = NewArrayBounds(elemType, Convert(lenSlot.Read, typeof(int)));
        if (cacheLocal is not null)
            ring.AddUncounted(Assign(cacheLocal, arr));
        Expression source = cacheLocal is null ? arr : cacheLocal;
        if (ctx.Analysis?.GetResolvedType(n) is AstCollectionTypeDefinition arraySyntax)
            source = Call(SyntaxTagCollectionInfo, Convert(source, typeof(object)),
                Constant(arraySyntax, typeof(AstCollectionTypeDefinition)));
        var handle = Call(ctx.HeapLocal, HeapAllocate, Convert(source, typeof(object)));
        return ring.Then(Assign(slot.Read, Convert(handle, typeof(long))));
    }

    /// <summary>The CLR type of an array's element from the type pass, or null when it
    /// cannot be resolved statically.</summary>
    private static Type? ArrayElementClrType(Node elementType, Context ctx) =>
        ctx.TryClrType(elementType);

    private static Expression EmitIndexAccess(IndexAccess n, Context ctx) {
        if (ctx.KindOf(n.Value) is ValueRepresentationKind.StackScalar)
            throw new VmCompileRejectedException(
                "index access requires an array or indexer.");
        var ring = ctx.OpenRing();
        // A promoted array is the CLR local the definition bound, so the element is the
        // array object indexed — one bounds check, no heap deref, no cast.
        if (n.Value is Variable cached && ctx.TryArrayCache(cached, out var arrayLocal)) {
            var cachedIdxSlot = ring.AddValue(CompileNode(
                n.Arguments.Length > 0 ? n.Arguments[0] : new Constant(0), ctx));
            var cachedOutSlot = ctx.Reserve();
            var cachedRead = RingCodec.CachedElementRead(
                arrayLocal, cachedIdxSlot.Read, ctx.HeapLocal);
            return ring.Then(Assign(cachedOutSlot.Read, cachedRead));
        }
        var arrSlot = ring.AddValue(CompileNode(n.Value, ctx));
        var idxSlot = ring.AddValue(CompileNode(
            n.Arguments.Length > 0 ? n.Arguments[0] : new Constant(0), ctx));
        var outSlot = ctx.Reserve();
        if (IsListStorageType(ctx.Analysis?.GetResolvedType(n.Value)) && n.Arguments.Length == 1
            && ctx.Analysis?.GetResolvedType(n) is { } listElement) {
            var listObj = Call(ctx.HeapLocal, HeapUnsafeGet, Convert(arrSlot.Read, typeof(int)));
            var item = Call(CollectionItemReadInfo, listObj, Convert(idxSlot.Read, typeof(int)));
            return ring.Then(Assign(outSlot.Read, CollectionElementWord(item, listElement, ctx)));
        }
        Type? elementType = ctx.Analysis?.GetResolvedType(n) is ClrTypeDefinition clrElem
            ? clrElem.RuntimeType
            : null;
        var read = RingCodec.ArrayElementRead(
            ctx.HeapLocal, arrSlot.Read, idxSlot.Read, elementType);
        return ring.Then(Assign(outSlot.Read, read));
    }

    private static Expression SpillToRing(Expression value, Context ctx) {
        // An IEEE value keeps its own local: that is the whole point of the typed
        // slot, and the reason an all-IEEE expression needs no bitcast between operands.
        using var scope = ctx.Scope();
        return scope.Yield(value);
    }

    private static Expression EmitBinaryArithmeticValue(
        Node left, Node right,
        Func<Expression, Expression, BinaryExpression> factory,
        Context ctx) {
        if ((factory == LeftShift || factory == RightShift)
            && (ContainsSuspend(left) || ContainsSuspend(right)))
            return EmitShiftAcrossSuspend(left, right, factory, ctx);
        var leftVal = ValueOf(left, ctx);
        var rightVal = ValueOf(right, ctx);
        if (Nullable.GetUnderlyingType(leftVal.Type) is not null
            || Nullable.GetUnderlyingType(rightVal.Type) is not null) {
            if (factory == LeftShift || factory == RightShift)
                return EmitLiftedShift(left, right, leftVal, rightVal, factory, ctx);
            var nullable = typeof(Nullable<>).MakeGenericType(
                PromoteUnderlying(left, right, leftVal, rightVal, ctx, shift: false));
            return factory(
                AsNullableOperand(left, leftVal, nullable, ctx),
                AsNullableOperand(right, rightVal, nullable, ctx));
        }
        bool leftIeee = RingCodec.IsIeee(left, ctx.Analysis);
        bool rightIeee = RingCodec.IsIeee(right, ctx.Analysis);
        if (leftIeee || rightIeee) {
            var target = IeeeArithmeticType(
                leftIeee ? ctx.ClrTypeOf(left) : null,
                rightIeee ? ctx.ClrTypeOf(right) : null);
            return factory(
                RingCodec.FromFrame(leftVal, ctx.ClrTypeOf(left) ?? leftVal.Type, target, ctx.HeapLocal),
                RingCodec.FromFrame(rightVal, ctx.ClrTypeOf(right) ?? rightVal.Type, target, ctx.HeapLocal));
        }
        // ulong is a bitcast in the word. Dividing or shifting the signed word turns
        // ulong.MaxValue into -1, so the operands are materialised as ulong first.
        var leftUnderlying = UnderlyingOf(left, leftVal, ctx) ?? leftVal.Type;
        var rightUnderlying = UnderlyingOf(right, rightVal, ctx) ?? rightVal.Type;
        if (leftUnderlying == typeof(ulong) || rightUnderlying == typeof(ulong)) {
            if (factory == LeftShift || factory == RightShift)
                return factory(
                    RingCodec.FromFrame(leftVal, leftUnderlying, typeof(ulong), ctx.HeapLocal),
                    RingCodec.AsRepresentation(rightVal, typeof(int)));
            return factory(
                RingCodec.FromFrame(leftVal, leftUnderlying, typeof(ulong), ctx.HeapLocal),
                RingCodec.FromFrame(rightVal, rightUnderlying, typeof(ulong), ctx.HeapLocal));
        }
        // A shift's result width is its left operand's; its count is always an int in C#.
        if (factory == LeftShift || factory == RightShift)
            return factory(
                RingCodec.AsRepresentation(leftVal, IntegerWidthOf(left, ctx)),
                RingCodec.AsRepresentation(rightVal, typeof(int)));
        if (ctx.Analysis is { } analysis
            && ConstantNumericPromotion.TryUnsignedResult(
                analysis.TypeSystem,
                analysis.TypeSystem.ClrDefinitionOf(leftUnderlying), ConstantFoldingPass.EvaluateConstant(analysis, left),
                analysis.TypeSystem.ClrDefinitionOf(rightUnderlying), ConstantFoldingPass.EvaluateConstant(analysis, right),
                out var promoted) && promoted?.GetRuntimeType() is { } promotedClr)
            return factory(
                RingCodec.AsRepresentation(leftVal, promotedClr),
                RingCodec.AsRepresentation(rightVal, promotedClr));
        // decimal wins over an integral operand. decimal with float or double has no
        // operator. Do not convert the decimal to double, and do not ask the integer
        // width: a decimal is not a 32-bit or 64-bit integer, so that width is long
        // and Expression.Multiply(decimal, long) is not defined.
        if (leftUnderlying == typeof(decimal) || rightUnderlying == typeof(decimal)) {
            if (RingCodec.IsIeee(leftUnderlying) || RingCodec.IsIeee(rightUnderlying)
                || !ConvertsToDecimal(leftUnderlying) || !ConvertsToDecimal(rightUnderlying))
                throw RejectBinary(leftUnderlying, rightUnderlying);
            return factory(
                DecimalArithmeticOperand(leftVal, leftUnderlying, ctx),
                DecimalArithmeticOperand(rightVal, rightUnderlying, ctx));
        }
        // Every other integer operator — bitwise included — runs at the width analysis
        // resolved for its operands, so `Expression.Add(int, int)` wraps at 32 bits because
        // the CLR does, and an all-int expression needs no conversion between operations.
        var width = IntegerArithmeticWidthOf(left, right, ctx);
        return factory(
            RingCodec.AsRepresentation(leftVal, width),
            RingCodec.AsRepresentation(rightVal, width));
    }

    /// <summary>Binary numeric promotion of the underlying types, kept in the Syntax
    /// module as a fixed rule (not pluggable): the one C# generator keeps VM arithmetic
    /// equal to compiled C#. A null constant takes the other operand's type. A shift's
    /// width is its left operand, and <c>ulong</c> stays <c>ulong</c> so the right shift
    /// is logical.</summary>
    private static Type PromoteUnderlying(
        Node left, Node right, Expression leftVal, Expression rightVal, Context ctx, bool shift) {
        var leftType = UnderlyingOf(left, leftVal, ctx);
        var rightType = UnderlyingOf(right, rightVal, ctx);
        if (leftType is null)
            leftType = rightType;
        if (rightType is null)
            rightType = leftType;
        if (leftType is null || rightType is null)
            throw new VmCompileRejectedException(
                "cannot resolve the width of a nullable arithmetic operand.");
        // A non-negative int or long constant beside a nuint converts to it (C# 10.2.11; ConstantOperandRule, T-26).
        if (!shift && IsNativeUnsigned(left, ctx) && IsNonNegativeIntegralConstant(right))
            rightType = leftType;
        if (!shift && IsNativeUnsigned(right, ctx) && IsNonNegativeIntegralConstant(left))
            leftType = rightType;
        // An int constant converts to uint/ulong in binary numeric promotion (C# 10.2.11; the one conversion table).
        if (!shift && ctx.Analysis is { } analysis
            && ConstantNumericPromotion.TryUnsignedResult(
                analysis.TypeSystem,
                analysis.TypeSystem.ClrDefinitionOf(leftType), ConstantFoldingPass.EvaluateConstant(analysis, left),
                analysis.TypeSystem.ClrDefinitionOf(rightType), ConstantFoldingPass.EvaluateConstant(analysis, right),
                out var promoted) && promoted?.GetRuntimeType() is { } promotedClr) {
            leftType = promotedClr;
            rightType = promotedClr;
        }
        return BinaryNumericType(leftType, rightType, shift);
    }

    private static bool IsNativeUnsigned(Node node, Context ctx) =>
        ctx.ClrTypeOf(node) is { } clr && (Nullable.GetUnderlyingType(clr) ?? clr) == typeof(nuint);

    private static bool IsNonNegativeIntegralConstant(Node node) =>
        node is Constant { Value: int i } ? i >= 0 : node is Constant { Value: long l } && l >= 0;

    /// <summary>The type a binary operator on these underlying types takes.
    /// <c>decimal</c> with <c>float</c> or <c>double</c>, and <c>ulong</c> with a
    /// signed operand, have no operator and fail closed.</summary>
    private static Type BinaryNumericType(Type left, Type right, bool shift) {
        if (shift)
            return left == typeof(ulong) ? typeof(ulong)
                : left == typeof(uint) ? typeof(uint)
                : RingCodec.IsInt32Width(left) ? typeof(int) : typeof(long);
        if (left == typeof(bool) || right == typeof(bool))
            throw RejectBinary(left, right);
        if (left == typeof(decimal) || right == typeof(decimal)) {
            if (RingCodec.IsIeee(left) || RingCodec.IsIeee(right)
                || !ConvertsToDecimal(left) || !ConvertsToDecimal(right))
                throw RejectBinary(left, right);
            return typeof(decimal);
        }
        if (RingCodec.IsIeee(left) || RingCodec.IsIeee(right))
            return IeeeArithmeticType(
                RingCodec.IsIeee(left) ? left : null,
                RingCodec.IsIeee(right) ? right : null);
        // DateTime, TimeSpan, and an enum compare as themselves. Routing them
        // through the integer width turns the operator into a long comparison.
        if (left == right && !IsBinaryIntegral(left))
            return left;
        if (left == typeof(ulong) || right == typeof(ulong)) {
            if (IsUnsignedOrChar(left) && IsUnsignedOrChar(right))
                return typeof(ulong);
            throw RejectBinary(left, right);
        }
        if (left == typeof(long) || right == typeof(long))
            return typeof(long);
        return RingCodec.IntegerArithmeticWidth(left, right);
    }

    private static VmCompileRejectedException RejectBinary(Type? left, Type? right) =>
        new($"no operator for '{left?.Name ?? "unresolved"}' and '{right?.Name ?? "unresolved"}'.");

    /// <summary>A decimal already in hand stays a decimal. A word converts at the
    /// operator, the same conversion an integral-to-decimal comparison uses.</summary>
    private static Expression DecimalArithmeticOperand(Expression value, Type source, Context ctx) {
        if (value.Type == typeof(decimal))
            return value;
        return RingCodec.FromFrame(value, source, typeof(decimal), ctx.HeapLocal);
    }

    private static bool ConvertsToDecimal(Type? type) =>
        type == typeof(decimal) || IsBinaryIntegral(type);

    private static bool IsBinaryIntegral(Type? type) =>
        type == typeof(byte) || type == typeof(sbyte) || type == typeof(short)
        || type == typeof(ushort) || type == typeof(int) || type == typeof(uint)
        || type == typeof(long) || type == typeof(ulong) || type == typeof(char);

    /// <summary>Types that promote to <c>ulong</c> rather than to a signed width.</summary>
    private static bool IsUnsignedOrChar(Type type) =>
        type == typeof(byte) || type == typeof(ushort) || type == typeof(char)
        || type == typeof(uint) || type == typeof(ulong);

    /// <summary>The operand's CLR type with <c>Nullable&lt;T&gt;</c> removed, at its word type
    /// (<see cref="LocalType.WordTypeOf"/>: <c>nint</c> is <c>long</c>, <c>nuint</c> is <c>ulong</c>).
    /// A null constant has no numeric type. A parameter use is a different node
    /// from its declaration: the use has no type reference, and the word is the
    /// handle. The declaration's CLR type is what the word means.</summary>
    private static Type? UnderlyingOf(Node node, Expression value, Context ctx) {
        if (node is Constant { Value: null })
            return null;
        var clr = ctx.ClrTypeOf(node)
            ?? ctx.TryClrType(node)
            ?? BoundParameterClr(node, ctx)
            ?? (node is Constant constant ? constant.Value?.GetType() : null)
            ?? value.Type;
        return LocalType.WordTypeOf(Nullable.GetUnderlyingType(clr) ?? clr);
    }

    /// <summary>CLR type of the declaration a parameter use is bound to.
    /// The use itself carries no type reference, so analysis resolves the
    /// declaration. Emit does not peel the type-reference node.</summary>
    private static Type? BoundParameterClr(Node node, Context ctx) {
        if (node is not Parameter parameter)
            return null;
        var declaration = ctx.BoundDeclaredParameter(parameter);
        if (declaration is null || ReferenceEquals(declaration, parameter))
            return null;
        var clr = ctx.TryClrType(declaration);
        if (clr is null && declaration.TypeReference is not null)
            clr = ctx.TryClrType(declaration.TypeReference);
        return clr;
    }

    /// <summary>A shift's left operand promotes like the non-nullable shift, then
    /// lifts. The count stays an <c>int</c>. Expression trees have no lifted shift,
    /// so an absent left, or an absent count, answers <c>default</c> without shifting.</summary>
    private static Expression EmitLiftedShift(
        Node left, Node right, Expression leftVal, Expression rightVal,
        Func<Expression, Expression, BinaryExpression> factory,
        Context ctx) {
        var nullable = typeof(Nullable<>).MakeGenericType(
            PromoteUnderlying(left, right, leftVal, rightVal, ctx, shift: true));
        using var shift = ctx.LeaseHelper(nullable, "_shift");
        var local = shift.Local;
        Expression present = Property(local, "HasValue");
        var countValue = RingCodec.AsRepresentation(rightVal, typeof(int));
        var counted = new List<Expression>();
        using var count = ctx.LeaseHelper(typeof(int?), "_count");
        if (Nullable.GetUnderlyingType(rightVal.Type) is not null) {
            counted.Add(Assign(count.Local, AsNullableOperand(right, rightVal, typeof(int?), ctx)));
            present = AndAlso(present, Property(count.Local, "HasValue"));
            countValue = Property(count.Local, "Value");
        }
        var shifted = factory(Property(local, "Value"), countValue);
        return Block([
            Assign(local, AsNullableOperand(left, leftVal, nullable, ctx)),
            .. counted,
            Condition(present, Convert(shifted, nullable), Default(nullable))]);
    }

    private static Expression AsNullableOperand(
        Node node, Expression value, Type nullable, Context ctx) {
        if (node is Constant { Value: null })
            return Default(nullable);
        if (value.Type == nullable)
            return value;
        var underlying = Nullable.GetUnderlyingType(nullable)!;
        if (Nullable.GetUnderlyingType(value.Type) is not null) {
            var local = Variable(value.Type, "_nullable");
            var present = ConvertScalar(Property(local, "Value"), underlying, node);
            return Block([local],
                Assign(local, value),
                Condition(Property(local, "HasValue"), Convert(present, nullable), Default(nullable)));
        }
        var sourceClr = ctx.ClrTypeOf(node);
        if (sourceClr is not null && Nullable.GetUnderlyingType(sourceClr) is not null)
            return RingCodec.FromFrame(value, sourceClr, nullable, ctx.HeapLocal);
        if (value.Type == underlying)
            return Convert(ConvertScalar(value, underlying, node), nullable);
        value = RingCodec.FromFrame(value, UnderlyingOf(node, value, ctx) ?? value.Type, underlying, ctx.HeapLocal);
        return value.Type == nullable ? value : Convert(value, nullable);
    }

    /// <summary>True when a long slot holds a heap handle for this non-nullable
    /// value type. An inline primitive, including an enum, is the word itself.</summary>
    private static bool NeedsHeapUnbox(Type source) =>
        source.IsValueType
        && Nullable.GetUnderlyingType(source) is null
        && !RingCodec.IsInline(source);

    /// <summary>The object stored for a <c>Nullable&lt;T&gt;</c> member. A nullable
    /// source's word is a handle (0 is null). A scalar word is the number, so 0
    /// stays present. A boxed decimal or enum is already the object.</summary>
    private static Expression NullableMemberWrite(
        Node value, int valueSlot, Type nullableType, Type underlying, bool explicitAllowed, Context ctx) {
        if (value is Constant { Value: null })
            return Constant(null, typeof(object));
        var word = ctx.RingVar(valueSlot);
        var valueClr = ctx.ClrTypeOf(value);
        // The region word of a nullable is a handle; a source of another nullable type converts through the
        // shared conversion owner before the codec reads the target underlying type.
        if (valueClr is not null && Nullable.GetUnderlyingType(valueClr) is not null)
            return Convert(
                ConvertRingWord(ctx.RingVar(valueSlot), valueClr, nullableType, value, ctx,
                    explicitAllowed: explicitAllowed, frameWord: false),
                typeof(object));
        if (valueClr is not null && NeedsHeapUnbox(valueClr))
            return Call(ctx.HeapLocal, HeapUnsafeGet, Convert(word, typeof(int)));
        return Convert(
            RingCodec.FromFrame(word, ctx.ClrTypeOf(value) ?? word.Type, underlying, ctx.HeapLocal),
            typeof(object));
    }

    /// <summary>The width an integer operation runs at, from the operand types analysis
    /// resolved. An operand whose width is unresolved is a compile rejection that names it:
    /// falling back to the word is how
    /// [#289](https://github.com/scoizzle/Poly/issues/289) arose.</summary>
    private static Type IntegerArithmeticWidthOf(Node left, Node right, Context ctx) =>
        RingCodec.IntegerArithmeticWidth(
            ResolvedOperandType(left, ctx), ResolvedOperandType(right, ctx));

    /// <summary>The width one operand's own arithmetic runs at: <c>int</c> for the types C#
    /// promotes to 32 bits, <c>uint</c> for the 32-bit unsigned set, the word otherwise.</summary>
    private static Type IntegerWidthOf(Node node, Context ctx) {
        var type = ResolvedOperandType(node, ctx);
        return type == typeof(ulong) ? typeof(ulong)
            : type == typeof(uint) ? typeof(uint)
            : RingCodec.IsInt32Width(type) ? typeof(int) : typeof(long);
    }

    /// <summary>The CLR type analysis resolved for an arithmetic operand, or a rejection
    /// that names the operand.</summary>
    private static Type ResolvedOperandType(Node node, Context ctx) =>
        ctx.ClrTypeOf(node)
        ?? throw new VmCompileRejectedException(
            "cannot resolve the integer width of "
            + $"'{node}' ({node.GetType().Name}).");

    /// <summary>The type an IEEE arithmetic result takes: <c>double</c> as soon as
    /// either operand is one, otherwise <c>float</c> — C#'s own promotion, which keeps
    /// a <c>float</c> expression 32-bit.</summary>
    private static Type IeeeArithmeticType(Type? left, Type? right) =>
        left == typeof(double) || right == typeof(double) ? typeof(double) : typeof(float);

    /// <summary>The CLR type analysis resolved for a node, including a parameter use
    /// bound to its declaration and a constant's own value type.</summary>
    private static Type? AnalysisClrOf(Node node, Context ctx) => ctx.StaticClrTypeOf(node);

    private static Expression EmitConditionalValue(Conditional c, Context ctx) {
        var test = CompileConditionAsBool(c.Condition, ctx);
        var ifTrue = CompileConditionalBranch(c, c.IfTrue, ctx);
        var ifFalse = CompileConditionalBranch(c, c.IfFalse, ctx);
        var trueIsNull = c.IfTrue is Constant { Value: null };
        var falseIsNull = c.IfFalse is Constant { Value: null };
        Type? nullTarget = null;
        if (trueIsNull != falseIsNull) {
            var otherNode = trueIsNull ? c.IfFalse : c.IfTrue;
            var other = trueIsNull ? ifFalse : ifTrue;
            nullTarget = NullableConditionalTarget(c, otherNode, other, ctx);
            if (nullTarget is not null) {
                if (trueIsNull)
                    ifTrue = Default(nullTarget);
                else
                    ifFalse = Default(nullTarget);
            }
        }
        RejectMixedRepresentationArms("conditional", c.IfTrue, c.IfFalse, ctx);
        if (ifTrue.Type != typeof(void) && ifFalse.Type != typeof(void)) {
            var analysisTarget = nullTarget ?? AnalysisClrOf(c, ctx);
            var useAnalysis = analysisTarget is not null
                && ConditionalTargetUsable(c, analysisTarget, ctx);
            var target = useAnalysis ? analysisTarget! : ValueTypeOf(ifTrue.Type, ifFalse.Type);
            if (useAnalysis) {
                var failClosedNull = IsValueRepresented(c, ctx) && nullTarget is null;
                ifTrue = failClosedNull && trueIsNull
                    ? (ifTrue.Type == target ? ifTrue : Convert(ifTrue, target))
                    : ConvertOperandTo(c.IfTrue, ifTrue, target, ctx);
                ifFalse = failClosedNull && falseIsNull
                    ? (ifFalse.Type == target ? ifFalse : Convert(ifFalse, target))
                    : ConvertOperandTo(c.IfFalse, ifFalse, target, ctx);
            }
            else {
                if (ifTrue.Type != ifFalse.Type) {
                    ifTrue = DecodeIeeeWordArm(ifTrue, c.IfTrue, ctx);
                    ifFalse = DecodeIeeeWordArm(ifFalse, c.IfFalse, ctx);
                }
                if (ifTrue.Type != ifFalse.Type) {
                    if (Nullable.GetUnderlyingType(target) is not null) {
                        ifTrue = AsNullableOperand(c.IfTrue, ifTrue, target, ctx);
                        ifFalse = AsNullableOperand(c.IfFalse, ifFalse, target, ctx);
                    }
                    else {
                        ifTrue = Convert(ifTrue, target);
                        ifFalse = Convert(ifFalse, target);
                    }
                }
            }
            return Condition(test, ifTrue, ifFalse);
        }

        // A `throw` arm compiles to a void block, and Expression.Condition rejects a
        // void arm. Give the void arm the other arm's type so the ternary still
        // type-checks: the arm throws when taken, so the default it appends is
        // unreachable. A conditional whose arms both throw has no value at all, so
        // branch with statements instead.
        if (ifTrue.Type == typeof(void) && ifFalse.Type == typeof(void))
            return Block(IfThenElse(test, ifTrue, ifFalse), Constant(0L));
        return ifTrue.Type == typeof(void)
            ? Condition(test, Block(ifTrue, Expression.Default(ifFalse.Type)), ifFalse)
            : Condition(test, ifTrue, Block(ifFalse, Expression.Default(ifTrue.Type)));
    }

    /// <summary>Whether both non-null arms can convert to the conditional's analysis
    /// type. Arms of unrelated representations (a decimal against text) keep the
    /// historical path that lets each taken arm read back as itself.</summary>
    private static bool ConditionalTargetUsable(Conditional c, Type target, Context ctx) =>
        CanConvertToTarget(c.IfTrue, target, ctx) && CanConvertToTarget(c.IfFalse, target, ctx);

    private static bool CanConvertToTarget(Node arm, Type target, Context ctx) {
        if (arm is Constant { Value: null } or Poly.AbstractSyntax.Nodes.Default)
            return true;
        if (AnalysisClrOf(arm, ctx) is not { } source)
            return true;
        return CanConvertAnalysisType(source, target);
    }

    private static bool CanConvertAnalysisType(Type source, Type target) {
        if (source == target)
            return true;
        if (Nullable.GetUnderlyingType(target) is { } targetUnderlying) {
            return Nullable.GetUnderlyingType(source) is { } sourceUnderlying
                ? CanConvertAnalysisType(sourceUnderlying, targetUnderlying)
                : CanConvertAnalysisType(source, targetUnderlying);
        }
        if (Nullable.GetUnderlyingType(source) is { } peeledSource)
            return CanConvertAnalysisType(peeledSource, target);
        if (target.IsAssignableFrom(source) || source.IsAssignableFrom(target))
            return true;
        return IsNumericCast(source) && IsNumericCast(target)
            || source.IsEnum && IsNumericCast(target)
            || target.IsEnum && IsNumericCast(source)
            || source == typeof(bool) && target == typeof(bool);
    }

    /// <summary>An inline scalar arm against a heap-handle arm (a whole number against a Decimal) merges two
    /// words of different meaning, and the result is read as one or the other. Fail closed at compile time
    /// (#605). This is a backstop: analysis owns conversion, so a tree that analysed clean never reaches it.
    /// A nullable operand is judged by its underlying type; an arm that is a null literal, void, or of unknown
    /// representation is not judged.</summary>
    private static void RejectMixedRepresentationArms(string construct, Node first, Node second, Context ctx) {
        if (JudgedRepresentation(first, ctx) is not { } left || JudgedRepresentation(second, ctx) is not { } right)
            return;
        var mixed = (left.Kind, right.Kind) is (ValueRepresentationKind.StackScalar, ValueRepresentationKind.HeapRef)
            or (ValueRepresentationKind.HeapRef, ValueRepresentationKind.StackScalar);
        if (mixed)
            throw new VmCompileRejectedException(
                $"{construct} arms differ in representation: '{first}' ({left.Clr?.Name ?? "?"}) vs "
                + $"'{second}' ({right.Clr?.Name ?? "?"}); convert one arm to the other's type.");
    }

    private static (ValueRepresentationKind Kind, Type? Clr)? JudgedRepresentation(Node arm, Context ctx) {
        if (arm is Constant { Value: null })
            return null;
        var (kind, clr) = ctx.RepresentationOf(arm);
        if (clr is not null && Nullable.GetUnderlyingType(clr) is { } underlying)
            (kind, clr) = (ValueRepresentationClassifier.KindFor(underlying), underlying);
        return kind is ValueRepresentationKind.Void or ValueRepresentationKind.Unknown ? null : (kind, clr);
    }

    private static Expression DecodeIeeeWordArm(Expression arm, Node branch, Context ctx) =>
        arm.Type == typeof(long) && ctx.ClrTypeOf(branch) is { } clr && RingCodec.IsIeee(clr)
            ? RingCodec.FromFrame(arm, clr, clr, ctx.HeapLocal)
            : arm;

    /// <summary>The nullable type a null or target-typed default arm takes from the
    /// conditional itself or the other arm, so the null arm is an absent nullable value
    /// rather than a numeric zero word.</summary>
    private static Type? NullableConditionalTarget(Node conditional, Node otherNode, Expression other, Context ctx) {
        if (Nullable.GetUnderlyingType(other.Type) is not null)
            return other.Type;
        if (AnalysisClrOf(otherNode, ctx) is { } otherClr && Nullable.GetUnderlyingType(otherClr) is not null)
            return otherClr;
        if (AnalysisClrOf(conditional, ctx) is { } conditionalClr && Nullable.GetUnderlyingType(conditionalClr) is not null)
            return conditionalClr;
        return null;
    }

    /// <summary>Compiles one arm of a <see cref="Conditional"/>. A literal <c>null</c>
    /// arm of a value-represented conditional — the null-receiver arm of a <c>?.</c>
    /// or <c>?[</c> whose selected member or element is a scalar, as in <c>s?.Length</c>
    /// — has no slot representation: the value slot would hold <c>0</c>, a silently
    /// wrong result where C# produces <c>int?</c> (a shape this subset cannot
    /// represent). Fail closed by throwing when that arm is taken instead of yielding
    /// the sentinel.</summary>
    private static Expression CompileConditionalBranch(Conditional c, Node branch, Context ctx) {
        if (branch is Constant { Value: null } && IsValueRepresented(c, ctx))
            return Block(
                Throw(New(InvalidOperationExceptionStringCtor,
                    Constant("Conditional access on a null receiver has no value in this subset."))),
                Constant(0L));
        return ValueOf(branch, ctx);
    }

    private static bool IsValueRepresented(Node node, Context ctx) =>
        ctx.KindOf(node) is ValueRepresentationKind.StackScalar;

    /// <summary>The one type two arms of a value can share.
    /// <para>A nullable arm lifts the other one: C#'s conditional has the nullable type when
    /// one arm is <c>T?</c> and the other converts to <c>T</c> (#803). Without this, the
    /// <c>long</c> rule below turned a <c>long?</c> arm into <c>long</c>, and reading the
    /// lifted value threw <c>Nullable object must have a value</c> when it was null.</para>
    /// <para>Otherwise: <c>double</c> if either is one, else <c>float</c> if either is one,
    /// else <c>long</c> if either is one, else the left type unchanged.</para></summary>
    private static Type ValueTypeOf(Type left, Type right) {
        if (Nullable.GetUnderlyingType(left) is not null || Nullable.GetUnderlyingType(right) is not null) {
            var leftUnderlying = Nullable.GetUnderlyingType(left) ?? left;
            var rightUnderlying = Nullable.GetUnderlyingType(right) ?? right;
            if (IsNumericArm(leftUnderlying) && IsNumericArm(rightUnderlying)) {
                try {
                    return typeof(Nullable<>).MakeGenericType(
                        BinaryNumericType(leftUnderlying, rightUnderlying, shift: false));
                }
                catch (InvalidOperationException) {
                    // No lifted operator (decimal beside double): the non-nullable rule
                    // below chooses a target and the conversion fails closed.
                }
            }
        }
        return left == typeof(double) || right == typeof(double) ? typeof(double)
            : left == typeof(float) || right == typeof(float) ? typeof(float)
            : left == typeof(long) || right == typeof(long) ? typeof(long)
            : left;
    }

    private static bool IsNumericArm(Type type) =>
        type != typeof(bool) && (type.IsPrimitive || type == typeof(decimal) || type.IsEnum);

    private static bool ContainsSuspend(Node node) {
        if (node is SuspendNode)
            return true;
        return node.AnyChild(ContainsSuspend);
    }

    /// <summary>A shift whose operand suspends cannot leave the resume label inside
    /// the value assigned to the ring. The helper is leased before either operand is
    /// compiled, so a suspend in the count still sees <c>_shift</c>.</summary>
    private static Expression EmitShiftAcrossSuspend(
        Node left, Node right,
        Func<Expression, Expression, BinaryExpression> factory,
        Context ctx) {
        if (NullableOperand(left, ctx) || NullableOperand(right, ctx)) {
            var nullable = typeof(Nullable<>).MakeGenericType(ShiftWidth(left, ctx));
            using var shift = ctx.LeaseHelper(nullable, "_shift");
            var local = shift.Local;
            var leftCompiled = Compile(left, ctx);
            var leftRead = leftCompiled.RequireResult(left).Read(ctx);
            var rightCompiled = Compile(right, ctx);
            var rightRead = rightCompiled.RequireResult(right).Read(ctx);
            var shifted = factory(
                Property(local, "Value"),
                RingCodec.AsRepresentation(rightRead, typeof(int)));
            return Block(
                leftCompiled.Code,
                Assign(local, AsNullableOperand(left, leftRead, nullable, ctx)),
                rightCompiled.Code,
                Condition(
                    Property(local, "HasValue"),
                    Convert(shifted, nullable),
                    Default(nullable)));
        }
        var leftCode = Compile(left, ctx);
        var rightCode = Compile(right, ctx);
        return Block(
            leftCode.Code,
            rightCode.Code,
            factory(
                RingCodec.AsRepresentation(leftCode.RequireResult(left).Read(ctx), IntegerWidthOf(left, ctx)),
                RingCodec.AsRepresentation(rightCode.RequireResult(right).Read(ctx), typeof(int))));
    }

    private static bool NullableOperand(Node node, Context ctx) {
        var clr = ctx.ClrTypeOf(node);
        return clr is not null && Nullable.GetUnderlyingType(clr) is not null;
    }

    private static Type ShiftWidth(Node left, Context ctx) {
        var clr = ctx.ClrTypeOf(left);
        var underlying = clr is null ? null : Nullable.GetUnderlyingType(clr) ?? clr;
        if (underlying is null)
            throw new VmCompileRejectedException(
                "cannot resolve the width of a nullable arithmetic operand.");
        return underlying == typeof(ulong) ? typeof(ulong)
            : underlying == typeof(uint) ? typeof(uint)
            : RingCodec.IsInt32Width(underlying) ? typeof(int) : typeof(long);
    }

    /// <summary>A coalesce whose arm suspends cannot leave the resume label inside
    /// <c>Expression.Coalesce</c> or an assignment. <c>_coal</c> is leased before the
    /// suspending arm is compiled. The right arm runs only when the left has no value,
    /// as a statement, and the result is a condition that does not contain the label.</summary>
    private static Expression EmitCoalesceAcrossSuspend(Coalesce n, Context ctx) {
        bool leftSuspends = ContainsSuspend(n.LeftHandValue);
        var leftAnalysis = AnalysisClrOf(n.LeftHandValue, ctx);
        var leftNullable = leftAnalysis is not null && Nullable.GetUnderlyingType(leftAnalysis) is not null;
        CompiledNode leftCompiled = default;
        Expression leftRead;
        Type helperType;
        if (!leftSuspends) {
            leftCompiled = Compile(n.LeftHandValue, ctx);
            leftRead = leftCompiled.RequireResult(n.LeftHandValue).Read(ctx);
            helperType = leftNullable
                ? leftAnalysis!
                : Nullable.GetUnderlyingType(leftRead.Type) is not null ? leftRead.Type : typeof(long);
        }
        else {
            helperType = leftNullable ? leftAnalysis! : typeof(long);
            leftRead = Constant(0L);
        }
        using var coal = ctx.LeaseHelper(helperType, "_coal");
        if (leftSuspends) {
            leftCompiled = Compile(n.LeftHandValue, ctx);
            leftRead = leftCompiled.RequireResult(n.LeftHandValue).Read(ctx);
        }
        var rightCompiled = Compile(n.RightHandValue, ctx);
        var rightRead = rightCompiled.RequireResult(n.RightHandValue).Read(ctx);
        var done = Label("coalDone");
        var tmp = coal.Local;
        if (leftNullable) {
            var leftTyped = ConvertOperandTo(n.LeftHandValue, leftRead, leftAnalysis!, ctx);
            var resultType = AnalysisClrOf(n, ctx) ?? Nullable.GetUnderlyingType(leftAnalysis!)!;
            var right = ConvertOperandTo(n.RightHandValue, rightRead, resultType, ctx);
            Expression whenPresent = Nullable.GetUnderlyingType(resultType) is { } resultUnderlying
                ? Convert(ConvertScalar(Property(tmp, "Value"), resultUnderlying, n), resultType)
                : ConvertScalar(Property(tmp, "Value"), resultType, n);
            return Block(
                leftCompiled.Code,
                Assign(tmp, leftTyped),
                IfThen(Property(tmp, "HasValue"), Goto(done)),
                rightCompiled.Code,
                Label(done),
                Condition(Property(tmp, "HasValue"), whenPresent, right));
        }
        bool sentinel = RingCodec.UsesNullSentinel(n.LeftHandValue, ctx.Analysis);
        Expression leftWord = leftRead!.Type == typeof(long) ? leftRead : RingCodec.ToWord(leftRead);
        Expression whenLeft = sentinel
            ? UnboxIfHeapNullable(ctx, n.LeftHandValue, tmp)
            : tmp;
        Expression present = sentinel ? NotEqual(tmp, Constant(0L)) : Constant(true);
        return Block(
            leftCompiled.Code,
            Assign(tmp, leftWord),
            IfThen(present, Goto(done)),
            rightCompiled.Code,
            Label(done),
            Condition(present, whenLeft, RingCodec.ToWord(rightRead)));
    }

    private static Expression EmitCoalesceValue(Coalesce n, Context ctx) {
        RejectMixedRepresentationArms("coalesce", n.LeftHandValue, n.RightHandValue, ctx);
        if (ContainsSuspend(n))
            return EmitCoalesceAcrossSuspend(n, ctx);
        var leftVal = ValueOf(n.LeftHandValue, ctx);
        var leftAnalysis = AnalysisClrOf(n.LeftHandValue, ctx)
            ?? (Nullable.GetUnderlyingType(leftVal.Type) is not null ? leftVal.Type : null);
        if (leftAnalysis is not null && Nullable.GetUnderlyingType(leftAnalysis) is { } leftUnderlying) {
            var leftTyped = ConvertOperandTo(n.LeftHandValue, leftVal, leftAnalysis, ctx);
            var resultType = AnalysisClrOf(n, ctx) ?? leftUnderlying;
            var right = ConvertOperandTo(n.RightHandValue, ValueOf(n.RightHandValue, ctx), resultType, ctx);
            using var coal = ctx.LeaseHelper(leftAnalysis, "_coal");
            var leftLocal = coal.Local;
            Expression whenPresent = Nullable.GetUnderlyingType(resultType) is { } resultUnderlying
                ? Convert(ConvertScalar(Property(leftLocal, "Value"), resultUnderlying, n), resultType)
                : ConvertScalar(Property(leftLocal, "Value"), resultType, n);
            return Block(Assign(leftLocal, leftTyped),
                Condition(Property(leftLocal, "HasValue"), whenPresent, right));
        }
        using var held = ctx.LeaseHelper(typeof(long), "_coal");
        var tmp = held.Local;
        // A coalesce answers in the word: its left side is a nullable heap handle, so
        // an IEEE right arm crosses the boundary here rather than widening the result.
        var rightVal = RingCodec.ToWord(ValueOf(n.RightHandValue, ctx));
        Expression whenLeft = RingCodec.UsesNullSentinel(n.LeftHandValue, ctx.Analysis)
            ? UnboxIfHeapNullable(ctx, n.LeftHandValue, tmp)
            : tmp;
        return Block(
            Assign(tmp, leftVal),
            Condition(
                RingCodec.UsesNullSentinel(n.LeftHandValue, ctx.Analysis)
                    ? NotEqual(tmp, Constant(0L))
                    : Constant(true),
                whenLeft,
                rightVal));
    }

    /// <summary>A coalesce arm whose frame is a word and whose CLR type is not a number: a
    /// <c>bool</c> or a CLR enum. Its word is decoded by its own representation, never converted
    /// numerically (#907).</summary>
    private static bool IsWordDecoded(Type underlying) =>
        underlying == typeof(bool) || underlying.IsEnum;

    private static Expression UnboxIfHeapNullable(Context ctx, Node node, Expression handle) {
        var clr = ctx.ClrTypeOf(node);
        var underlying = clr is null ? null : Nullable.GetUnderlyingType(clr);
        if (underlying is null || !RingCodec.IsInline(underlying))
            return handle;
        return Call(null, UnboxNullableToLongInfo, ctx.HeapLocal, handle);
    }

    private static Expression CompileConditionAsBool(Node node, Context ctx) =>
        node switch {
            Equal n => CompileCompareTest(n.LeftHandValue, n.RightHandValue, Equal, ctx),
            NotEqual n => CompileCompareTest(n.LeftHandValue, n.RightHandValue, NotEqual, ctx),
            LessThan n => CompileCompareTest(n.LeftHandValue, n.RightHandValue, LessThan, ctx),
            LessThanOrEqual n => CompileCompareTest(n.LeftHandValue, n.RightHandValue, LessThanOrEqual, ctx),
            GreaterThan n => CompileCompareTest(n.LeftHandValue, n.RightHandValue, GreaterThan, ctx),
            GreaterThanOrEqual n => CompileCompareTest(n.LeftHandValue, n.RightHandValue, GreaterThanOrEqual, ctx),
            Not n => Not(CompileConditionAsBool(n.Value, ctx)),
            And n => AndAlso(CompileConditionAsBool(n.LeftHandValue, ctx),
                CompileConditionAsBool(n.RightHandValue, ctx)),
            Or n => OrElse(CompileConditionAsBool(n.LeftHandValue, ctx),
                CompileConditionAsBool(n.RightHandValue, ctx)),
            _ => IsNonZero(ValueOf(node, ctx))
        };

    /// <summary>Truthiness at the value's own width: an <c>int</c> slot compares with an
    /// <c>int</c> zero, a word with the word's.</summary>
    private static Expression IsNonZero(Expression value) =>
        value.Type == typeof(int) ? NotEqual(value, Constant(0)) : NotEqual(value, Constant(0L));

}