using System.Runtime.ExceptionServices;

namespace Poly.Interpretation;

/// <summary>The ways <see cref="Interpreter.TryCompile"/> refuses to produce a program.</summary>
internal enum CompileFailureKind {
    /// <summary>The analysis or the emitter rejected the program; the message is the compile
    /// rejection the throwing <see cref="Interpreter.Compile(Node, AnalysisResult, CompilationMode)"/>
    /// carries, and the original exception is kept so a caller can rethrow it unchanged.</summary>
    Rejected,

    /// <summary>The emitter's counted inline depth refused the invoke chain (#1115).</summary>
    InvokeChainTooDeep,

    /// <summary>The compile spent the parse thread's declared stack budget (#1115).</summary>
    StackBudgetSpent,
}

/// <summary>
/// Why <see cref="Interpreter.TryCompile"/> returned no program: the kind a host branches on, the
/// exact message the throwing form would have carried, and — for a rejection — the exception to
/// rethrow so the caller's behaviour does not change.
/// </summary>
internal sealed class CompileFailure(CompileFailureKind kind, string message, Exception? exception = null) {
    internal CompileFailureKind Kind { get; } = kind;

    internal string Message { get; } = message;

    internal Exception? Exception { get; } = exception;

    /// <summary>Rethrows the rejection this failure carries, with its original stack.</summary>
    [DoesNotReturn]
    internal void Rethrow() =>
        ExceptionDispatchInfo.Capture(Exception ?? new InvalidOperationException(Message)).Throw();
}