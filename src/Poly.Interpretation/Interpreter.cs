using Poly.Interpretation.Analysis;
using Poly.Interpretation.Analysis.ConstantFolding;
using Poly.Interpretation.Analysis.ControlFlow;
using Poly.Interpretation.Analysis.Nullability;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Vm;
using Poly.Interpretation.Vm.Abi;

using PrimValueKind = Poly.Interpretation.Vm.Abi.ValueRepresentationKind;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation;

/// <summary>
/// Language VM: analyze, compile, and execute <c>Poly.AbstractSyntax</c> programs.
/// DomainModeling is a client that lowers into this language — not a VM concern.
///
/// Direct AST-to-VM-ABI lowering is the sole compilation path.
/// <see cref="Compile(Node, CompilationMode)"/> fails closed on analysis errors.
/// </summary>
public static class Interpreter {
    private static readonly Analyzer _analyzer = new AnalyzerBuilder()
        .UseTypeDefinitionNodeAnalyzer()
        .UseUnitTypeScope()
        .UseThisReferenceContext()
        // Bindings precede type/member resolution so a use's type projects from its
        // declaration; the bind pass resolves dotted type names against the scope.
        .UseVariableScopeValidator()
        .UseTypeAndMemberResolver()
        .UseParameterModifiers()
        .UseLambdaReturnTypeResolution()
        .UseSideEffectAnalysis()
        .UseConstantFolding()
        .UseJumpTargetResolution()
        .UseControlFlowAnalysis()
        .UseAvailableExpressions()
        .UseLoopInvariantMotion()
        .UseExceptionRegionAnalysis()
        .UseSyntaxTypeCompatibility()
        .UseConversionMetadata()
        .UseIteratorLegality()
        .UseCallSiteCatalog()
        .UseDefiniteAssignmentAnalysis()
        .UseNullFlowAnalysis()
        .Build();

    /// <summary>
    /// Gets the cached <see cref="Analyzer"/> instance for the standard VM pipeline.
    /// </summary>
    public static Analyzer Analyzer => _analyzer;

    /// <summary>
    /// Analyze <paramref name="node"/> through the standard pipeline.
    /// The analysis pipeline runs before compilation to produce metadata.
    /// Direct AST lowering is the primary execution path.
    /// </summary>
    public static AnalysisResult Analyze(Node node) =>
        _analyzer.Analyze(node);

    /// <summary>Analyze <paramref name="node"/> with the explicit target type system.</summary>
    public static AnalysisResult Analyze(Node node, ITypeSystem typeSystem) {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(typeSystem);
        return _analyzer.Analyze(node, settings: AnalysisSettings.Default.With(typeSystem));
    }

    /// <summary>
    /// Analyze <paramref name="node"/> with the AST type declarations its source supplies.
    /// The declarations and the root are one compilation unit, so every member body the
    /// root can reach is analyzed in the same result. Emit never analyzes.
    /// </summary>
    public static AnalysisResult Analyze(Node node, ITypeSource source) =>
        Analyze(node, source, setup: null);

    /// <summary>Analyze <paramref name="node"/> over <paramref name="source"/> with the root setup callback.</summary>
    public static AnalysisResult Analyze(
        Node node,
        ITypeSource source,
        Action<AnalysisContext>? setup) {
        ArgumentNullException.ThrowIfNull(source);
        return Analyze(node, [source], setup);
    }

    /// <summary>Analyze <paramref name="node"/> over <paramref name="source"/> with the explicit target type system.</summary>
    public static AnalysisResult Analyze(
        Node node,
        ITypeSource source,
        ITypeSystem typeSystem) =>
        Analyze(node, source, typeSystem, setup: null);

    /// <summary>Analyze <paramref name="node"/> over <paramref name="source"/> with the explicit target type system.</summary>
    public static AnalysisResult Analyze(
        Node node,
        ITypeSource source,
        ITypeSystem typeSystem,
        Action<AnalysisContext>? setup) {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(typeSystem);
        return Analyze(node, [source], typeSystem, setup);
    }

    /// <summary>
    /// Analyze <paramref name="node"/> with the AST type declarations its sources supply, in the sources' order
    /// (#998 T12b). Each source is registered as the analysis' own, so it answers a name before the analysis' target.
    /// </summary>
    public static AnalysisResult Analyze(
        Node node,
        IReadOnlyList<ITypeSource> sources) =>
        Analyze(node, sources, setup: null);

    /// <summary>Analyze <paramref name="node"/> over <paramref name="sources"/> with the root setup callback.</summary>
    public static AnalysisResult Analyze(
        Node node,
        IReadOnlyList<ITypeSource> sources,
        Action<AnalysisContext>? setup) {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(sources);
        return _analyzer.Analyze(
            AnalysisRoot(node, sources),
            setup: context => {
                context.AddSources(sources);
                setup?.Invoke(context);
            });
    }

    /// <summary>Analyze <paramref name="node"/> over <paramref name="sources"/> with the explicit target type system.</summary>
    public static AnalysisResult Analyze(
        Node node,
        IReadOnlyList<ITypeSource> sources,
        ITypeSystem typeSystem) =>
        Analyze(node, sources, typeSystem, setup: null);

    /// <summary>Analyze <paramref name="node"/> over <paramref name="sources"/> with the explicit target type system.</summary>
    public static AnalysisResult Analyze(
        Node node,
        IReadOnlyList<ITypeSource> sources,
        ITypeSystem typeSystem,
        Action<AnalysisContext>? setup) {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(typeSystem);
        return _analyzer.Analyze(
            AnalysisRoot(node, sources),
            setup: context => {
                context.AddSources(sources);
                setup?.Invoke(context);
            },
            settings: AnalysisSettings.Default.With(typeSystem));
    }

    /// <summary>
    /// Analyze and compile a Syntax program. Analysis errors fail closed.
    /// Diagnostics on AST member bodies the root does not contain are handled by
    /// the emitter's callable path, not by the root gate.
    /// </summary>
    public static VmProgram Compile(Node node, ITypeSource source) =>
        Compile(node, [source]);

    /// <summary>Analyze and compile over <paramref name="source"/>.</summary>
    public static VmProgram Compile(Node node, ITypeSource source, CompilationMode mode) =>
        Compile(node, [source], mode);

    /// <summary>Analyze and compile over <paramref name="source"/> with the explicit target type system.</summary>
    public static VmProgram Compile(Node node, ITypeSource source, ITypeSystem typeSystem) =>
        Compile(node, [source], typeSystem);

    /// <summary>Analyze and compile over <paramref name="source"/> with the explicit target type system.</summary>
    public static VmProgram Compile(Node node, ITypeSource source, ITypeSystem typeSystem, CompilationMode mode) =>
        Compile(node, [source], typeSystem, mode);

    /// <summary>
    /// Analyze and compile a Syntax program over the given sources. Analysis errors fail closed.
    /// </summary>
    public static VmProgram Compile(Node node, IReadOnlyList<ITypeSource> sources) =>
        Compile(node, sources, CompilationMode.Normal);

    /// <summary>Analyze and compile over <paramref name="sources"/> with the given mode.</summary>
    public static VmProgram Compile(Node node, IReadOnlyList<ITypeSource> sources, CompilationMode mode) {
        var analysis = Analyze(node, sources);
        FailLoudOnAnalysisErrors(analysis, node);
        return AbiEmitter.Emit(node, analysis, mode);
    }

    /// <summary>Analyze and compile over <paramref name="sources"/> with the explicit target type system.</summary>
    public static VmProgram Compile(Node node, IReadOnlyList<ITypeSource> sources, ITypeSystem typeSystem) =>
        Compile(node, sources, typeSystem, CompilationMode.Normal);

    /// <summary>Analyze and compile over <paramref name="sources"/> with the explicit target type system.</summary>
    public static VmProgram Compile(Node node, IReadOnlyList<ITypeSource> sources, ITypeSystem typeSystem, CompilationMode mode) {
        var analysis = Analyze(node, sources, typeSystem, null);
        FailLoudOnAnalysisErrors(analysis, node);
        return AbiEmitter.Emit(node, analysis, mode);
    }

    /// <summary>The analyzed root: a compilation unit containing the sources' AST type declarations and
    /// <paramref name="node"/> as its top-level statement. A root that already is a unit or a type declaration is used as
    /// is.</summary>
    private static Node AnalysisRoot(Node node, IReadOnlyList<ITypeSource> sources) =>
        AnalysisRoot(node, sources, usings: null);

    private static Node AnalysisRoot(Node node, IReadOnlyList<ITypeSource> sources, IReadOnlyList<string>? usings) {
        if (node is CompilationUnitNode or TypeDefinitionNode)
            return node;
        var types = sources
            .OfType<ITypeDefinitionNodeProvider>()
            .SelectMany(static provider => provider.GetTypeDefinitionNodes())
            .Distinct<TypeDefinitionNode>(ReferenceEqualityComparer.Instance)
            .ToArray();
        return types.Length == 0 && usings is not { Count: > 0 }
            ? node
            : new CompilationUnitNode(usings ?? [], null, types, [node]);
    }

    /// <summary>Alias of <see cref="Compile(Node, ITypeSource)"/>.</summary>
    public static VmProgram CompileChecked(Node node, ITypeSource source) =>
        Compile(node, source);

    /// <summary>Alias of <see cref="Compile(Node, ITypeSource, CompilationMode)"/>.</summary>
    public static VmProgram CompileChecked(Node node, ITypeSource source, CompilationMode mode) =>
        Compile(node, source, mode);

    /// <summary>Analyze and compile over <paramref name="source"/> with the explicit target type system.</summary>
    public static VmProgram CompileChecked(Node node, ITypeSource source, ITypeSystem typeSystem) =>
        Compile(node, source, typeSystem);

    /// <summary>Analyze and compile over <paramref name="source"/> with the explicit target type system.</summary>
    public static VmProgram CompileChecked(Node node, ITypeSource source, ITypeSystem typeSystem, CompilationMode mode) =>
        Compile(node, source, typeSystem, mode);

    /// <summary>
    /// Analyze and compile a Syntax program. Analysis errors fail closed.
    /// This is the language-VM compile door.
    /// </summary>
    public static VmProgram Compile(Node node) =>
        Compile(node, CompilationMode.Normal);

    /// <summary>Analyze and compile a Syntax program with the given mode.</summary>
    public static VmProgram Compile(Node node, CompilationMode mode) {
        var analysis = _analyzer.Analyze(node);
        FailLoudOnAnalysisErrors(analysis);
        return AbiEmitter.Emit(node, analysis, mode);
    }

    /// <summary>Analyze and compile <paramref name="node"/> with the explicit target type system.</summary>
    public static VmProgram Compile(Node node, ITypeSystem typeSystem) =>
        Compile(node, typeSystem, CompilationMode.Normal);

    /// <summary>Analyze and compile <paramref name="node"/> with the explicit target type system.</summary>
    public static VmProgram Compile(Node node, ITypeSystem typeSystem, CompilationMode mode) {
        var analysis = Analyze(node, typeSystem);
        FailLoudOnAnalysisErrors(analysis, node);
        return AbiEmitter.Emit(node, analysis, mode);
    }

    /// <summary>
    /// Illegal programs do not emit. Call <see cref="Analyze"/> to inspect diagnostics
    /// without compiling.
    /// </summary>
    private static void FailLoudOnAnalysisErrors(AnalysisResult analysis) {
        foreach (var d in analysis.Diagnostics) {
            if (d.Severity != DiagnosticSeverity.Error) continue;
            throw new VmCompileRejectedException(d);
        }
    }

    /// <summary>Fail on an error that belongs to the root's own subtree. A
    /// diagnostic on an AST member body outside the root is a callable concern:
    /// the emitter compiles that body and either rejects the forwarder or falls
    /// back.</summary>
    private static void FailLoudOnAnalysisErrors(AnalysisResult analysis, Node root) {
        foreach (var diagnostic in analysis.Diagnostics) {
            if (diagnostic.Severity != DiagnosticSeverity.Error)
                continue;
            if (diagnostic.Node is not { } node)
                continue;
            // A declaration-level error on the type itself fails closed even when the
            // declaration sits in a source outside the root node's subtree.
            var declarationError = node is TypeDefinitionNode;
            if (!declarationError && !ReferenceEquals(node, root) && !ContainsNode(root, node))
                continue;
            throw new VmCompileRejectedException(diagnostic);
        }
    }

    private static bool ContainsNode(Node root, Node target) {
        foreach (var child in root.Children) {
            if (ReferenceEquals(child, target) || ContainsNode(child, target))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Compile a previously-analyzed node. Analysis errors on
    /// <paramref name="analysis"/> fail closed.
    /// </summary>
    public static VmProgram Compile(Node node, AnalysisResult analysis) =>
        Compile(node, analysis, CompilationMode.Normal);

    /// <summary>Compile a previously-analyzed node with the given mode.</summary>
    public static VmProgram Compile(Node node, AnalysisResult analysis, CompilationMode mode) {
        FailLoudOnAnalysisErrors(analysis, node);
        return AbiEmitter.Emit(node, analysis, mode);
    }

    /// <summary>
    /// Compile a previously-analyzed node into a program that shares <paramref name="staticScope"/>
    /// with every other program compiled for the same simulation/module instance.
    /// </summary>
    public static VmProgram Compile(
        Node node,
        AnalysisResult analysis,
        CompilationMode mode,
        VmStaticScope staticScope) {
        ArgumentNullException.ThrowIfNull(staticScope);
        FailLoudOnAnalysisErrors(analysis, node);
        return AbiEmitter.EmitWithScope(node, analysis, mode, null, staticScope);
    }

    /// <summary>
    /// Compile a root module body (parameters after <c>this</c>) into a program that shares
    /// <paramref name="staticScope"/> with the simulation's other bodies.
    /// </summary>
    public static VmProgram Compile(
        Node node,
        AnalysisResult analysis,
        IReadOnlyList<Parameter> rootParameters,
        CompilationMode mode,
        VmStaticScope staticScope) {
        ArgumentNullException.ThrowIfNull(rootParameters);
        ArgumentNullException.ThrowIfNull(staticScope);
        FailLoudOnAnalysisErrors(analysis, node);
        return AbiEmitter.EmitWithScope(node, analysis, mode, rootParameters, staticScope);
    }

    /// <summary>
    /// Compile a root module body whose declared parameters sit after <c>this</c>
    /// (SetArgs slot 0). <paramref name="rootParameters"/> are pre-declared in order
    /// at slots 1+ so they match <c>SetArgs(this, …)</c>.
    /// </summary>
    public static VmProgram Compile(
        Node node,
        AnalysisResult analysis,
        IReadOnlyList<Parameter> rootParameters) =>
        Compile(node, analysis, rootParameters, CompilationMode.Normal);

    /// <summary>Compile a root module body with the given mode.</summary>
    public static VmProgram Compile(
        Node node,
        AnalysisResult analysis,
        IReadOnlyList<Parameter> rootParameters,
        CompilationMode mode) {
        ArgumentNullException.ThrowIfNull(rootParameters);
        FailLoudOnAnalysisErrors(analysis, node);
        return AbiEmitter.Emit(node, analysis, mode, rootParameters);
    }

    /// <summary>
    /// The failure-returning form of the parameterised compile for a host that must classify a refusal
    /// without catching it: analyze, then emit, and report a <see cref="CompileResult"/> whose case names
    /// the invoke-chain or stack-budget stop, or a plain rejection whose original exception is kept. A host
    /// branches on the case, never on message text.
    /// </summary>
    public static CompileResult TryCompile(
        Node node,
        IReadOnlyList<ITypeSource> sources,
        ITypeSystem typeSystem,
        Action<AnalysisContext>? setup,
        IReadOnlyList<Parameter> rootParameters) =>
        TryCompileCore(node, sources, typeSystem, setup, rootParameters, staticScope: null);

    /// <summary>
    /// <see cref="TryCompile(Node, IReadOnlyList{ITypeSource}, ITypeSystem, Action{AnalysisContext}?, IReadOnlyList{Parameter})"/>
    /// with an explicit static scope shared by the simulation's other compiled bodies.
    /// </summary>
    public static CompileResult TryCompile(
        Node node,
        IReadOnlyList<ITypeSource> sources,
        ITypeSystem typeSystem,
        Action<AnalysisContext>? setup,
        IReadOnlyList<Parameter> rootParameters,
        VmStaticScope staticScope) {
        ArgumentNullException.ThrowIfNull(staticScope);
        return TryCompileCore(node, sources, typeSystem, setup, rootParameters, staticScope);
    }

    /// <summary>
    /// <see cref="TryCompile(Node, IReadOnlyList{ITypeSource}, ITypeSystem, Action{AnalysisContext}?, IReadOnlyList{Parameter}, VmStaticScope)"/>
    /// with the compilation unit's <c>using</c> directives, so a root body's bare type names bind a
    /// source namespace (the simulation host's <c>Poly.Runtime</c> support declarations).
    /// </summary>
    public static CompileResult TryCompile(
        Node node,
        IReadOnlyList<ITypeSource> sources,
        ITypeSystem typeSystem,
        Action<AnalysisContext>? setup,
        IReadOnlyList<Parameter> rootParameters,
        VmStaticScope staticScope,
        IReadOnlyList<string> usings) {
        ArgumentNullException.ThrowIfNull(staticScope);
        ArgumentNullException.ThrowIfNull(usings);
        return TryCompileCore(node, sources, typeSystem, setup, rootParameters, staticScope, usings);
    }

    private static CompileResult TryCompileCore(
        Node node,
        IReadOnlyList<ITypeSource> sources,
        ITypeSystem typeSystem,
        Action<AnalysisContext>? setup,
        IReadOnlyList<Parameter> rootParameters,
        VmStaticScope? staticScope,
        IReadOnlyList<string>? usings = null) {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(typeSystem);
        ArgumentNullException.ThrowIfNull(rootParameters);
        try {
            var analysis = _analyzer.Analyze(
                AnalysisRoot(node, sources, usings),
                setup: context => {
                    context.AddSources(sources);
                    setup?.Invoke(context);
                },
                settings: AnalysisSettings.Default.With(typeSystem));
            FailLoudOnAnalysisErrors(analysis, node);
            return AbiEmitter.EmitWithScope(
                node, analysis, CompilationMode.Normal,
                rootParameters, staticScope);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or NotSupportedException or InsufficientExecutionStackException) {
            // LOCAL: the analysis and the emitter's refusals unwind to this compile entry, where they become
            // the result; the emitter keeps throwing them.
            return ex switch {
                AbiEmitter.InvokeChainTooDeepException deep =>
                    new InvokeChainTooDeep(deep.Message, deep),
                InsufficientExecutionStackException =>
                    new StackBudgetSpent(ex.Message, ex),
                _ => new CompileRejected(ex.Message, ex),
            };
        }
    }

    /// <summary>
    /// Analyze, compile, and execute <paramref name="node"/>, returning the
    /// top-of-stack value.
    /// </summary>
    public static long Execute(Node node) {
        using var result = Execute(Compile(node, CompilationMode.Normal));
        return result.RawValue;
    }

    /// <summary>Analyze, compile and execute <paramref name="node"/> with the explicit target type system.</summary>
    public static long Execute(Node node, ITypeSystem typeSystem) {
        using var result = Execute(Compile(node, typeSystem, CompilationMode.Normal));
        return result.RawValue;
    }

    /// <summary>
    /// Execute a pre-compiled <paramref name="program"/>, constructing a
    /// <see cref="VmState"/> internally and returning an <see cref="ExecutionResult"/>
    /// that owns the state.  The result carries both the <see cref="InterpreterResult"/>
    /// and the <see cref="VmState"/> for inspection or resumption.
    /// </summary>
    public static ExecutionResult Execute(VmProgram program, params IEnumerable<object?> args) =>
        Execute(program, s => s.SetArgs(args));

    /// <summary>
    /// Execute a pre-compiled <paramref name="program"/> with state configuration
    /// before the compiled delegate runs.  The <paramref name="configure"/> callback
    /// can set state properties (e.g. <c>MaxLoopIterations</c>) and
    /// call <c>state.SetArgs(...)</c> to seed arguments.
    /// </summary>
    public static ExecutionResult Execute(VmProgram program, Action<VmState> configure) =>
        Execute(program, configure, valueStackSlots: 256);

    /// <inheritdoc cref="Execute(VmProgram, Action{VmState})"/>
    /// <param name="valueStackSlots">Slots the value stack starts with, for a program whose call chain a host
    /// knows is deep. A live frame caches the backing array, so the buffer is sized before execution rather
    /// than grown under it.</param>
    public static ExecutionResult Execute(
        VmProgram program, Action<VmState> configure, int valueStackSlots) {
        var state = new VmState(program, valueStackSlots);
        configure(state);
        state.Status = InterpreterStatus.Running;
        RunDelegate(state);
        return new ExecutionResult(state, InterpretResult(state));
    }

    /// <summary>
    /// Runs the compiled delegate and restores the entry frame state once if it throws. A throw that leaves the
    /// program is restored here, at the one entry point: a catch-and-rethrow in every call frame
    /// (<see cref="VmCall"/>) made an unwind cost thousands of bytes per live level, so a depth refusal thrown deep
    /// in an invoke chain overflowed the stack it was protecting (#1115). A throw that a guest catch handles is
    /// restored by that emitted catch handler instead.
    /// </summary>
    internal static void RunDelegate(VmState state) {
        var trace = VmTracer.IsEnabled() ? VmTracer.StartRun(state) : null;
        var previousTraceActive = state.TraceActive;
        if (trace is not null)
            state.TraceActive = true;
        try {
            state.Program.Delegate(state);
        }
        catch (Exception ex) {
            VmTracer.RecordException(trace, ex, state.TraceOptions);
            state.FramePos = 0;
            state.ClosureHandle = 0;
            state.Stack.Reset();
            throw;
        }
        finally {
            state.Stack.RestoreLimit();
            if (trace is not null) {
                state.TraceActive = previousTraceActive;
                VmTracer.ExitRun(state, trace);
            }
        }
    }

    // ── Shared implementation ─────────────────────────────────────

    /// <summary>
    /// Execute a pre-configured <see cref="VmState"/> inline (no new state
    /// created), for hosts and resumption scenarios.
    /// </summary>
    public static void Execute(VmState state) {
        RunDelegate(state);
    }

    /// <summary>
    /// Execute or resume on an existing <see cref="VmState"/> with new arguments.
    /// Internal — calling code should generally prefer the state-owning
    /// <see cref="ExecutionResult"/> API via the <c>Execute</c> overloads.
    /// </summary>
    internal static InterpreterResult Resume(VmState state, params IEnumerable<object?> args) {
        state.Status = InterpreterStatus.Resuming;
        if (state.Program.RootParameterCellSlots is not { Count: > 0 } cellSlots) {
            state.SetArgs(args);
        }
        else {
            var argList = args as IReadOnlyList<object?> ?? args.ToArray();
            var slots = state.Stack.RawSlots;
            var handles = new List<(int Slot, long Handle)>();
            for (int i = 0; i < argList.Count; i++) {
                if (cellSlots.Contains(i))
                    handles.Add((i, slots[i]));
            }
            state.SetArgs(argList);
            foreach (var (slot, handle) in handles) {
                var word = slots[slot];
                slots[slot] = handle;
                ((long[])state.Heap.UnsafeGet((int)handle)!)[0] = word;
            }
        }
        RunDelegate(state);
        return InterpretResult(state);
    }

    private static InterpreterResult InterpretResult(VmState state) {
        if (state.Status == InterpreterStatus.Suspended)
            return InterpreterResult.Suspend();

        int sp = state.Stack.StackPointer;
        if (sp <= 0)
            return InterpreterResult.Void;

        long raw = state.Stack.RawSlots[sp - 1];
        int handle = (int)raw;

        // The emit-side classifier records the effective root's slot kind; it
        // distinguishes heap handles from raw scalars (INT-002).
        var rootKind = state.Program.RootValueKind;
        var clr = state.Program.RootClrType;

        if (rootKind == PrimValueKind.Void)
            return InterpreterResult.Void;

        if (rootKind == PrimValueKind.StackScalar) {
            // The word is not the number for two shapes: a single-precision value stores a double's IEEE bits of the
            // float, and an unsigned 64-bit value stores its bitcast. Answer the type the program states, which is the
            // CLR value C# computes; every other word is the number itself.
            if (clr == typeof(double))
                return InterpreterResult.FromValue(BitConverter.Int64BitsToDouble(raw));
            if (clr == typeof(float))
                return InterpreterResult.FromValue((float)BitConverter.Int64BitsToDouble(raw));
            if (clr == typeof(ulong))
                return InterpreterResult.FromValue(unchecked((ulong)raw));
            if (clr == typeof(nuint))
                return InterpreterResult.FromValue(unchecked((nuint)(ulong)raw));
            // A temporal word is the value, not the bits. DateTime.FromBinary keeps Kind.
            if (clr is not null && LocalType.Of(clr) is LocalType.TemporalLocal { IsWord: true } temporal)
                return InterpreterResult.FromValue(temporal.Read(raw));
            return InterpreterResult.FromValue(raw);
        }

        if (rootKind == PrimValueKind.HeapRef) {
            if (raw == 0L)
                return InterpreterResult.FromValue(null);
            if (handle > 0 && handle < state.Heap.Count) {
                var heapObj = state.Heap.UnsafeGet(handle);
                if (heapObj is not null)
                    return InterpreterResult.FromValue(heapObj);
            }
            return InterpreterResult.FromValue(raw);
        }

        if (raw == 0L)
            return InterpreterResult.FromValue(raw);
        if (handle > 0 && handle < state.Heap.Count) {
            var heapObj = state.Heap.UnsafeGet(handle);
            if (heapObj is not null)
                return InterpreterResult.FromValue(heapObj);
        }

        return InterpreterResult.FromValue(raw);
    }

}