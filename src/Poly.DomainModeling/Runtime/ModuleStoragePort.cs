using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Runtime.Support;
using Poly.Interpretation;
using Poly.Interpretation.Vm;
using Poly.Introspection;

namespace Poly.DomainModeling.Runtime;

/// <summary>
/// An internal key set the simulation host's journaled <see cref="ModuleStoragePort"/> is built
/// on. The default implementation runs the generated support <c>InMemoryStoragePort</c> on the VM;
/// a test double can substitute the same three operations plus <see cref="HoldsKey"/>.
/// </summary>
internal interface IPort {
    bool Exists(string entity, string property, string value);
    bool TryReserve(string entity, string property, string value);
    void Release(string entity, string property, string value);
    bool HoldsKey(string entity, string property, string value);
}

/// <summary>
/// Session-scoped storage port for module instances: the keys the session's instances have
/// reserved or recorded. The key set is the VM-run <c>InMemoryStoragePort</c> support type;
/// every change is journaled as the <c>(entity, property, value)</c> triple so a failed
/// operation can <see cref="RollbackTo"/> its <see cref="Mark"/>.
/// </summary>
/// <remarks>
/// Atomic under its own lock: one gate covers the journal and the inner port's call as a single
/// critical section, so a journal entry always describes the key set it was written against.
/// <see cref="RollbackTo"/> holds that gate across its whole revert loop and validates its mark
/// before it changes anything, and it drives the inner port directly, so replaying the journal
/// never writes new journal entries. The journal is flat, so one mark is in flight per port.
/// </remarks>
internal sealed class ModuleStoragePort : IPort {
    private readonly object _gate = new();
    private readonly IPort _keys;
    private readonly List<(bool Added, string Entity, string Property, string Value)> _journal = [];

    /// <summary>The executor's port with the host's per-execution trace options threaded into
    /// every VM state the key set executes.</summary>
    internal ModuleStoragePort(
        VmStaticScope scope, ITypeSystem typeSystem, AstTypeRegistry declarations, VmTraceOptions traceOptions)
        : this(new VmInMemoryStoragePort(scope, typeSystem, declarations, traceOptions)) { }

    /// <summary>A standalone port, used by tests and host probes: builds the support declarations itself
    /// and traces structure-only.</summary>
    internal ModuleStoragePort(ITypeSystem typeSystem)
        : this(new VmInMemoryStoragePort(
            new VmStaticScope(), typeSystem, SupportDeclarations(typeSystem), new VmTraceOptions())) { }

    internal ModuleStoragePort(IPort keys) => _keys = keys;

    private static AstTypeRegistry SupportDeclarations(ITypeSystem typeSystem) {
        var ctx = AnalysisContext.CreateDefault(typeSystem);
        var analyzer = new TypeDefinitionNodeAnalyzer();
        foreach (var type in RuntimeSupport.Types)
            analyzer.Analyze(ctx, type);
        return ctx.GetState<AstTypeRegistry>()
            ?? throw new InvalidOperationException("The support declarations were not registered.");
    }

    public bool Exists(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate)
            return _keys.Exists(entity, property, value);
    }

    public bool HoldsKey(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate)
            return _keys.HoldsKey(entity, property, value);
    }

    /// <summary>Host-dispatch entry for the generated module's <c>IStoragePort.TrackKey</c>.</summary>
    public bool TrackKey(string entity, string property, string value) {
        Record(entity, property, value);
        return true;
    }

    /// <summary>Host-dispatch entry for the generated module's <c>IStoragePort.UntrackKey</c>.</summary>
    public void UntrackKey(string entity, string property, string value) => Release(entity, property, value);

    public bool TryReserve(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate) {
            if (!_keys.TryReserve(entity, property, value))
                return false;

            _journal.Add((true, entity, property, value));
            return true;
        }
    }

    public void Record(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate) {
            if (_keys.TryReserve(entity, property, value))
                _journal.Add((true, entity, property, value));
        }
    }

    public void Release(string entity, string property, string value) {
        ThrowIfNull(entity, property, value);
        lock (_gate) {
            if (!_keys.Exists(entity, property, value))
                return;

            _keys.Release(entity, property, value);
            _journal.Add((false, entity, property, value));
        }
    }

    internal int Mark() {
        lock (_gate)
            return _journal.Count;
    }

    internal void RollbackTo(int mark) {
        lock (_gate) {
            // Fail closed: a mark outside the journal would revert every entry and then throw
            // from the indexer, leaving keys released and the journal unreverted.
            if (mark < 0 || mark > _journal.Count)
                throw new ArgumentOutOfRangeException(nameof(mark), mark,
                    $"The mark must be between 0 and the journal length ({_journal.Count}).");
            for (var i = _journal.Count - 1; i >= mark; i--) {
                var (added, entity, property, value) = _journal[i];
                if (added)
                    _keys.Release(entity, property, value);
                else
                    _ = _keys.TryReserve(entity, property, value);
            }
            _journal.RemoveRange(mark, _journal.Count - mark);
        }
    }

    private static void ThrowIfNull(string entity, string property, string value) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(value);
    }
}

/// <summary>
/// The default <see cref="IPort"/>: runs the single-source <c>Poly.Runtime.InMemoryStoragePort</c>
/// support type on the VM, using the simulation's shared <see cref="VmStaticScope"/>.
/// </summary>
internal sealed class VmInMemoryStoragePort : IPort {
    private static readonly Node StrType = TypeReference.To(typeof(string));
    private readonly VmStaticScope _scope;
    private readonly ITypeSystem _typeSystem;
    private readonly IReadOnlyList<ITypeSource> _sources;
    private readonly VmTraceOptions _traceOptions;
    private readonly object _gate = new();
    private Dictionary<string, object?>? _bag;
    private VmProgram? _exists;
    private VmProgram? _tryReserve;
    private VmProgram? _release;

    internal VmInMemoryStoragePort(
        VmStaticScope scope, ITypeSystem typeSystem, AstTypeRegistry declarations, VmTraceOptions traceOptions) {
        ArgumentNullException.ThrowIfNull(traceOptions);
        _scope = scope;
        _typeSystem = typeSystem;
        _sources = [declarations];
        _traceOptions = traceOptions;
    }

    public bool Exists(string entity, string property, string value) =>
        RunBool(ref _exists, "Exists", entity, property, value);

    public bool HoldsKey(string entity, string property, string value) =>
        RunBool(ref _exists, "Exists", entity, property, value);

    public bool TryReserve(string entity, string property, string value) =>
        RunBool(ref _tryReserve, "TrackKey", entity, property, value);

    public void Release(string entity, string property, string value) =>
        RunVoid(ref _release, "UntrackKey", entity, property, value);

    private bool RunBool(ref VmProgram? program, string method, string entity, string property, string value) {
        var compiled = ProgramFor(ref program, method, returnsBool: true);
        using var execution = Interpreter.Execute(compiled, s => {
            s.TraceOptions = _traceOptions;
            s.SetArgs(null, Bag(), entity, property, value);
        });
        return execution.Result.GetValue<bool>();
    }

    private void RunVoid(ref VmProgram? program, string method, string entity, string property, string value) {
        var compiled = ProgramFor(ref program, method, returnsBool: false);
        using var execution = Interpreter.Execute(compiled, s => {
            s.TraceOptions = _traceOptions;
            s.SetArgs(null, Bag(), entity, property, value);
        });
    }

    private Dictionary<string, object?> Bag() {
        lock (_gate) {
            if (_bag is not null)
                return _bag;
            var made = Compile(
                new New(new NamedTypeReference("InMemoryStoragePort", "Poly.Runtime")),
                []);
            using var execution = Interpreter.Execute(made, s => {
                s.TraceOptions = _traceOptions;
                s.SetArgs();
            });
            _bag = execution.Result.Value as Dictionary<string, object?>
                ?? throw new InvalidOperationException("The VM did not produce an InMemoryStoragePort instance.");
            return _bag;
        }
    }

    private VmProgram ProgramFor(ref VmProgram? program, string method, bool returnsBool) {
        lock (_gate) {
            if (program is not null)
                return program;
            var port = new Parameter("port", new NamedTypeReference("InMemoryStoragePort", "Poly.Runtime"));
            var entity = new Parameter("entity", StrType);
            var property = new Parameter("property", StrType);
            var value = new Parameter("value", StrType);
            var call = new Invoke(new Member(port, method), entity, property, value);
            Node body = returnsBool
                ? new Block([new Return(call)])
                : new Block([call]);
            program = Compile(body, [port, entity, property, value]);
            return program;
        }
    }

    private VmProgram Compile(Node body, IReadOnlyList<Parameter> parameters) {
        var result = Interpreter.TryCompile(body, _sources, _typeSystem, setup: null, parameters, _scope);
        return result switch {
            VmProgram program => program,
            InvokeChainTooDeep refusal => throw new InvalidOperationException(refusal.Message, refusal.Exception),
            StackBudgetSpent refusal => throw new InvalidOperationException(refusal.Message, refusal.Exception),
            CompileRejected refusal => throw new InvalidOperationException(refusal.Message, refusal.Exception),
            _ => throw new InvalidOperationException("The support storage port did not compile."),
        };
    }
}