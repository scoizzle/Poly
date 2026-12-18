using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

using Poly.Interpretation.Vm;

namespace Poly.Interpretation;

/// <summary>The result of <see cref="Interpreter.TryCompile"/>: the emitted program, or the way the
/// compile refused. One case per refusal kind, so a new kind breaks every caller at compile time.</summary>
internal union CompileResult(VmProgram, InvokeChainTooDeep, StackBudgetSpent, CompileRejected);

/// <summary>The emitter's counted inline depth refused the invoke chain (#1115).</summary>
/// <param name="Message">The emitter's refusal text, which names the limit.</param>
/// <param name="Exception">The refusal the emitter threw, kept so a caller that rethrows is unchanged.</param>
internal sealed record InvokeChainTooDeep(string Message, Exception Exception);

/// <summary>The compile spent the parse thread's declared stack budget (#1115).</summary>
/// <param name="Message">The failure's own text; a host may replace it with its operation's context.</param>
/// <param name="Exception">The refusal the emitter threw, kept so a caller that rethrows is unchanged.</param>
internal sealed record StackBudgetSpent(string Message, Exception Exception);

/// <summary>The analysis or the emitter rejected the program; the message is the compile rejection the
/// throwing <see cref="Interpreter.Compile(Node, AnalysisResult, CompilationMode)"/> carries.</summary>
/// <param name="Message">The rejection text.</param>
/// <param name="Exception">The rejection to rethrow unchanged.</param>
internal sealed record CompileRejected(string Message, Exception Exception) {
    /// <summary>Rethrows the rejection this result carries, with its original stack.</summary>
    [DoesNotReturn]
    internal void Rethrow() =>
        ExceptionDispatchInfo.Capture(Exception).Throw();
}