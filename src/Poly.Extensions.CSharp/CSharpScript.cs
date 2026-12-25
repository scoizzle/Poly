using System.Globalization;

using Poly.Grammar;
using Poly.Interpretation.Vm;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.Semantics;

using Poly.Interpretation;
namespace Poly.Extensions.CSharp;

/// <summary>One structured reader, analysis or execution diagnostic for a snippet, positioned in the snippet's text.</summary>
public sealed record ScriptDiagnostic(
    string Severity,
    string? Code,
    string Message,
    int? Line,
    int? Column,
    int? EndLine,
    int? EndColumn);

/// <summary>A construct outside the snippet subset, refused before analysis with its source position.</summary>
internal sealed class UnsupportedConstructException : FormatException {
    public UnsupportedConstructException(string detail, int line, int column, int endLine, int endColumn)
        : base($"{detail} (line {line}, col {column})") {
        Detail = detail;
        Line = line;
        Column = column;
        EndLine = endLine;
        EndColumn = endColumn;
    }

    public string Detail { get; }
    public int Line { get; }
    public int Column { get; }
    public int EndLine { get; }
    public int EndColumn { get; }
}

/// <summary>
/// Runs a C#-subset snippet on the Poly VM: reads the text with
/// <see cref="CSharpReader"/>, analyzes and compiles it through
/// <see cref="Interpreter"/>, and either executes it (<see cref="Run"/>) or hands
/// back a stepping session over <see cref="VmDebugger"/> (<see cref="ScriptDebugSession"/>).
/// The engine behind the Poly console; it adds no language semantics of its own.
/// </summary>
public static class CSharpScript {
    /// <summary>Loop-iteration cap applied to a run or debug session unless overridden.</summary>
    public const long DefaultMaxLoopIterations = 1_000_000;

    /// <summary>Outcome of <see cref="Run"/>: the produced value, or the diagnostics that blocked it.</summary>
    /// <param name="Success">True when the snippet was read, compiled, and executed.</param>
    /// <param name="Diagnostics">Reader/analyzer/execution failures, formatted for display. Empty on success.</param>
    /// <param name="Value">Rendered result value, <c>(void)</c>, or <c>(suspended)</c>. Null on failure.</param>
    /// <param name="ValueType">CLR type name of the value when one was produced; null otherwise.</param>
    public sealed record ScriptResult(
        bool Success,
        IReadOnlyList<string> Diagnostics,
        string? Value,
        string? ValueType);

    /// <summary>
    /// Reads, analyzes, compiles, and executes <paramref name="snippet"/>. Never
    /// throws: reader, analyzer, and execution failures come back as
    /// <see cref="ScriptResult.Diagnostics"/>.
    /// </summary>
    public static ScriptResult Run(string snippet, long maxLoopIterations = DefaultMaxLoopIterations) {
        try {
            var unit = ReadUnit(snippet);
            var node = ProgramBlock(unit);
            var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
            var errors = Errors(analysis);
            if (errors.Count > 0)
                return new ScriptResult(false, errors, null, null);

            var program = Interpreter.Compile(node, analysis, CompilationMode.Normal);
            using var exec = Interpreter.Execute(program, state => state.MaxLoopIterations = maxLoopIterations);
            if (exec.IsSuspended)
                return new ScriptResult(true, [], "(suspended)", null);
            if (!exec.HasValue)
                return new ScriptResult(true, [], "(void)", null);
            // A boolean-typed root reaches Result.Value as a raw word (0/non-zero);
            // render it honestly. Other values are read off Result.Value, not
            // RawValue: a double result is boxed there, where RawValue would
            // expose its bit pattern.
            return exec.State.Program.RootClrType == typeof(bool)
                ? new ScriptResult(true, [], exec.Result.Value is long flag && flag != 0L ? "true" : "false", nameof(Boolean))
                : Describe(exec.Result.Value);
        }
        catch (Exception ex) {
            return new ScriptResult(false, [Describe(ex)], null, null);
        }
    }

    /// <summary>
    /// Outcome of <see cref="Evaluate"/>: the folded program node, its static result type and the
    /// runtime value, or the diagnostics that blocked the run.
    /// </summary>
    public sealed record EvaluationResult(
        bool Success,
        IReadOnlyList<ScriptDiagnostic> Diagnostics,
        string? FoldedNode,
        string? ResultType,
        string? Value);

    /// <summary>
    /// Reads, analyzes, folds, compiles and executes <paramref name="snippet"/>, reporting the node
    /// left after the shared analysis rewrites, the result type and the runtime value. Never throws:
    /// reader, analyzer and execution failures come back as <see cref="EvaluationResult.Diagnostics"/>.
    /// </summary>
    public static EvaluationResult Evaluate(string snippet, long maxLoopIterations = DefaultMaxLoopIterations) {
        var (firstLineShift, lineOffset, columnOffset) = (0, 0, 0);
        try {
            var unit = ReadUnit(snippet, out firstLineShift, out lineOffset, out columnOffset);
            var node = ProgramBlock(unit);
            var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
            var errors = StructuredErrors(analysis, firstLineShift, lineOffset, columnOffset);
            if (errors.Count > 0)
                return new EvaluationResult(false, errors, null, null, null);

            var effective = analysis.GetEffectiveNode(node);
            var folded = new CSharpWriter(analysis, applyReplacements: true).Write(effective);
            var program = Interpreter.Compile(node, analysis, CompilationMode.Normal);
            using var exec = Interpreter.Execute(program, state => state.MaxLoopIterations = maxLoopIterations);
            if (exec.IsSuspended)
                return new EvaluationResult(true, [], folded, "suspend", "(suspended)");
            if (!exec.HasValue)
                return new EvaluationResult(true, [], folded, "void", "(void)");

            var resultType = exec.State.Program.RootClrType?.FullName
                ?? analysis.GetResolvedType(effective)?.FullName
                ?? exec.Result.Value?.GetType().FullName;
            var value = exec.State.Program.RootClrType == typeof(bool)
                ? exec.Result.Value is long flag && flag != 0L ? "true" : "false"
                : Describe(exec.Result.Value).Value;
            return new EvaluationResult(true, [], folded, resultType, value);
        }
        catch (Exception ex) {
            return new EvaluationResult(false, [StructuredFromException(ex, firstLineShift, lineOffset, columnOffset)], null, null, null);
        }
    }

    /// <summary>
    /// Normalizes <paramref name="snippet"/> into a single runnable node. The
    /// reader only records <c>var</c> locals for declarations directly inside a
    /// block, so the snippet is wrapped in <c>{ … }</c>; a missing terminator is
    /// added unless the snippet already ends in <c>}</c>. A snippet ending in
    /// <c>}</c> is taken as a complete block and gets no trailing terminator, so
    /// an initializer or lambda whose text ends in <c>}</c> must supply its own
    /// <c>;</c>. A snippet with type declarations is parsed as a compilation unit;
    /// its top-level statements are wrapped in a block before analysis, and that
    /// same block is returned. Throws <see cref="FormatException"/> on empty or
    /// unsupported input.
    /// </summary>
    public static Node ReadProgram(string snippet) => ProgramBlock(ReadUnit(snippet));

    /// <summary>The parsed snippet as one compilation unit: the wrapper block is
    /// the top-level statement and any type declarations stay in <c>Types</c>, so
    /// analysis walks them with the block. Emit compiles the block.</summary>
    internal static CompilationUnitNode ReadUnit(string snippet) => ReadUnit(snippet, out _, out _, out _);

    internal static CompilationUnitNode ReadUnit(string snippet, out int firstLineShift, out int lineOffset, out int columnOffset) {
        ArgumentNullException.ThrowIfNull(snippet);
        firstLineShift = 0;
        var start = 0;
        while (start < snippet.Length && char.IsWhiteSpace(snippet[start]))
            start++;
        var body = snippet[start..].TrimEnd();
        if (body.Length == 0)
            throw new FormatException("Snippet is empty.");
        var leading = snippet[..start];
        lineOffset = leading.Count(static character => character == '\n');
        columnOffset = start - leading.LastIndexOf('\n') - 1;
        if (!body.EndsWith('}') && !body.EndsWith(';'))
            body += ";";

        // Type declarations belong at unit scope. Parse the snippet as a unit
        // when it has one; statement-only snippets keep the block wrapper that
        // records their `var` locals. Keep both errors so a syntax failure is
        // reported at its real source position rather than at the synthetic `{`.
        CompilationUnitNode? unit = null;
        FormatException? unitError = null;
        try {
            unit = CSharpLanguage.Read(body);
        }
        catch (FormatException ex) {
            unitError = ex;
        }
        if (unit is { Types.Count: > 0 }) {
            // Wrap the top-level statements before analysis, not after:
            // the emitted root must be the node the analysis stamped.
            var statements = unit.TopLevelStatements;
            if (statements is { Count: > 0 }
                && (statements.Count != 1 || statements[0] is not Block))
                unit = unit with {
                    TopLevelStatements = [new Block(statements, Array.Empty<Node>())]
                };
            RefuseLocalFunctions(unit, firstLineShift, lineOffset, columnOffset);
            return unit;
        }

        const int WrapperPrefix = 2;
        CompilationUnitNode? blockUnit = null;
        FormatException? blockError = null;
        try {
            blockUnit = CSharpLanguage.Read("{ " + body + " }");
        }
        catch (FormatException ex) {
            blockError = ex;
        }
        if (blockUnit is not null) {
            firstLineShift = WrapperPrefix;
            RefuseLocalFunctions(blockUnit, firstLineShift, lineOffset, columnOffset);
            return blockUnit;
        }

        if (unitError is not null
            && (StartsAtTypeDeclaration(body) || IsFurtherIntoText(unitError, blockError!, WrapperPrefix)))
            throw unitError;

        throw ShiftBlockError(blockError!, WrapperPrefix);
    }

    private static bool StartsAtTypeDeclaration(string body) {
        if (body.Length > 0 && body[0] == '[')
            return true;
        var word = body.TakeWhile(char.IsLetter).ToArray();
        var first = new string(word);
        return first is "class" or "record" or "interface" or "enum"
            or "public" or "private" or "internal" or "protected" or "sealed";
    }

    private static bool IsFurtherIntoText(FormatException unitError, FormatException blockError, int wrapperPrefix) {
        if (unitError is not GrammarException unitGrammar || blockError is not GrammarException blockGrammar)
            return false;
        var (blockLine, blockCol) = (blockGrammar.Line, blockGrammar.Column);
        if (blockLine == 1 && blockCol > wrapperPrefix)
            blockCol -= wrapperPrefix;
        return unitGrammar.Line > blockLine
            || (unitGrammar.Line == blockLine && unitGrammar.Column > blockCol);
    }

    private static FormatException ShiftBlockError(FormatException error, int wrapperPrefix) {
        if (error is not GrammarException grammar)
            return error;
        var line = grammar.Line;
        var column = grammar.Column;
        var offset = grammar.Offset;
        if (line == 1 && column > wrapperPrefix)
            column -= wrapperPrefix;
        if (offset >= wrapperPrefix)
            offset -= wrapperPrefix;
        return new GrammarException(grammar.Detail, line, column, offset, grammar.Length);
    }

    internal static Node ProgramBlock(CompilationUnitNode unit) {
        var statements = unit.TopLevelStatements;
        if (statements is null || statements.Count == 0)
            throw new FormatException(unit.Types.Count > 0
                ? "Only type declarations were found; there is nothing to run."
                : "Nothing to run.");
        // The wrapper guarantees a single block statement, so this is the only
        // branch in practice; the fallback is defensive and carries no declared
        // locals (a bare declaration outside a block never declares one anyway).
        return statements.Count == 1 && statements[0] is Block block
            ? block
            : new Block(statements, Array.Empty<Node>());
    }

    internal static List<string> Errors(AnalysisResult analysis) =>
        [.. StructuredErrors(analysis, 0, 0, 0).Select(static diagnostic =>
            diagnostic.Code is null ? diagnostic.Message : $"{diagnostic.Code}: {diagnostic.Message}")];

    private static List<ScriptDiagnostic> StructuredErrors(
        AnalysisResult analysis, int firstLineShift, int lineOffset, int columnOffset) =>
        [.. analysis.Diagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => {
                var (line, column, endLine, endColumn) = PositionOf(diagnostic.Node.Location, firstLineShift, lineOffset, columnOffset);
                return new ScriptDiagnostic("error", diagnostic.Code, diagnostic.Message, line, column, endLine, endColumn);
            })];

    private static ScriptDiagnostic StructuredFromException(
        Exception exception, int firstLineShift, int lineOffset, int columnOffset) {
        switch (exception) {
            case GrammarException grammar when grammar.Line > 0: {
                    var grammarLine = grammar.Line + lineOffset;
                    var grammarColumn = grammar.Column + (grammar.Line == 1 ? columnOffset : 0);
                    return new("error", nameof(GrammarException), grammar.Detail, grammarLine, grammarColumn, grammarLine,
                        grammarColumn + Math.Max(0, grammar.Length));
                }
            case GrammarException grammar:
                return new("error", nameof(GrammarException), grammar.Detail, null, null, null, null);
            case UnsupportedConstructException unsupported:
                return new("error", "UnsupportedConstruct", unsupported.Detail, unsupported.Line, unsupported.Column,
                    unsupported.EndLine, unsupported.EndColumn);
            case VmCompileRejectedException rejected:
                var (line, column, endLine, endColumn) = PositionOf(rejected.At?.Location, firstLineShift, lineOffset, columnOffset);
                return new("error", rejected.Code ?? nameof(VmCompileRejectedException), rejected.Reason, line, column, endLine, endColumn);
            default:
                return new("error", exception.GetType().Name, exception.Message, null, null, null, null);
        }
    }

    private static (int? Line, int? Column, int? EndLine, int? EndColumn) PositionOf(
        SourceLocation? location, int firstLineShift, int lineOffset, int columnOffset) {
        if (location is not { } loc || loc.Line <= 0)
            return (null, null, null, null);
        var bodyEndLine = loc.EndLine > 0 ? loc.EndLine : loc.Line;
        var rawColumn = ShiftColumn(loc.Line, loc.Column, firstLineShift);
        var rawEndColumn = loc.EndColumn > 0 ? ShiftColumn(bodyEndLine, loc.EndColumn, firstLineShift) : rawColumn;
        var line = loc.Line + lineOffset;
        var endLine = bodyEndLine + lineOffset;
        var column = rawColumn + (loc.Line == 1 ? columnOffset : 0);
        var endColumn = rawEndColumn + (bodyEndLine == 1 ? columnOffset : 0);
        if (endLine == line && endColumn < column)
            endColumn = column;
        return (line, column, endLine, endColumn);

        static int ShiftColumn(int line, int value, int shift) =>
            shift > 0 && line == 1 && value > shift ? value - shift : Math.Max(1, value);
    }

    private static void RefuseLocalFunctions(Node root, int firstLineShift, int lineOffset, int columnOffset) {
        if (FindLocalFunction(root) is not { } local)
            return;
        var (line, column, endLine, endColumn) = PositionOf(local.Location, firstLineShift, lineOffset, columnOffset);
        throw new UnsupportedConstructException(
            $"Local function '{local.Name}' is not supported by this C# snippet evaluator.",
            line ?? 1, column ?? 1, endLine ?? line ?? 1, endColumn ?? column ?? 1);

        static MethodDefinitionNode? FindLocalFunction(Node node) {
            if (node is Block block) {
                foreach (var statement in block.Nodes) {
                    if (statement is MethodDefinitionNode method)
                        return method;
                }
            }
            foreach (var child in node.Children) {
                if (FindLocalFunction(child) is { } found)
                    return found;
            }
            return null;
        }
    }

    private static ScriptResult Describe(object? value) => value switch {
        null => new ScriptResult(true, [], "null", null),
        string text => new ScriptResult(true, [], $"\"{text}\"", nameof(String)),
        bool flag => new ScriptResult(true, [], flag ? "true" : "false", nameof(Boolean)),
        _ => new ScriptResult(
            true,
            [],
            Convert.ToString(value, CultureInfo.InvariantCulture) ?? value.ToString() ?? "?",
            value.GetType().Name),
    };

    private static string Describe(Exception exception) => $"{exception.GetType().Name}: {exception.Message}";
}

/// <summary>
/// A single stepping session over a compiled snippet. Owns the
/// <see cref="VmDebugger"/>; at most one operation may be in flight. The loop cap
/// is applied to the debugger's own state, so a runaway snippet under
/// <see cref="ContinueAsync"/> still terminates. <see cref="Dispose"/> cancels and
/// awaits an in-flight step before tearing the debugger down.
/// </summary>
public sealed class ScriptDebugSession : IDisposable {
    private readonly VmDebugger _debugger;
    private readonly CancellationTokenSource _cts = new();
    private Task<DebugResult>? _inFlight;
    private bool _disposed;

    private ScriptDebugSession(VmDebugger debugger) => _debugger = debugger;

    /// <summary>Current AST node rendered as C# (falls back to the node's type name if it cannot be printed).</summary>
    public string CurrentNodeText { get; private set; } = string.Empty;

    /// <summary>Named locals at the last statement boundary. Numeric values only.</summary>
    public IReadOnlyList<(string Name, long Value)> Locals { get; private set; } = [];

    /// <summary>True once the program has run to completion (or faulted).</summary>
    public bool IsCompleted => _debugger.IsCompleted;

    /// <summary>Exception thrown by the snippet, if any.</summary>
    public Exception? Fault => _debugger.ExecutionException;

    /// <summary>True while a step or continue is running.</summary>
    public bool IsBusy => _inFlight is { IsCompleted: false };

    /// <summary>
    /// Starts debugging <paramref name="snippet"/>, pausing at the first statement
    /// boundary. On failure returns null and fills <paramref name="diagnostics"/>.
    /// </summary>
    public static ScriptDebugSession? TryStart(
        string snippet,
        out IReadOnlyList<string> diagnostics,
        long maxLoopIterations = CSharpScript.DefaultMaxLoopIterations) {
        diagnostics = [];
        try {
            var unit = CSharpScript.ReadUnit(snippet);
            var node = CSharpScript.ProgramBlock(unit);
            var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
            var errors = CSharpScript.Errors(analysis);
            if (errors.Count > 0) {
                diagnostics = errors;
                return null;
            }

            var program = Interpreter.Compile(node, analysis, CompilationMode.Normal);
            var debugger = new VmDebugger(program);
            // The debugger owns its VmState; the cap must be set before Start, or a
            // runaway snippet under Continue can never be stopped.
            debugger.State.MaxLoopIterations = maxLoopIterations;
            var session = new ScriptDebugSession(debugger);
            session.Apply(debugger.Start(session._cts.Token));
            return session;
        }
        catch (Exception ex) {
            diagnostics = [$"{ex.GetType().Name}: {ex.Message}"];
            return null;
        }
    }

    /// <summary>Advances one statement boundary.</summary>
    public Task StepAsync() => AdvanceAsync(step: true);

    /// <summary>Runs to completion or until a suspension.</summary>
    public Task ContinueAsync() => AdvanceAsync(step: false);

    private async Task AdvanceAsync(bool step) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsBusy)
            throw new InvalidOperationException("A step is already in flight.");

        var token = _cts.Token;
        var task = Task.Run(() => step ? _debugger.StepOver(token) : _debugger.Continue(token), token);
        _inFlight = task;
        Apply(await task);
    }

    private void Apply(DebugResult result) {
        Locals = result.Locals;
        try {
            CurrentNodeText = CSharpLanguage.Write(result.Node);
        }
        catch {
            CurrentNodeText = result.Node.GetType().Name;
        }
    }

    public void Dispose() {
        if (_disposed)
            return;
        _disposed = true;
        _cts.Cancel();
        if (_inFlight is { } pending) {
            try {
                pending.GetAwaiter().GetResult();
            }
            catch {
                // Cancelled or faulted step: the session is going away either way.
            }
        }
        // VmDebugger.Dispose cannot stop a program that is not blocked in the
        // hook, so a stopped session would otherwise keep running on a pool
        // thread to the cap. Pull the sandbox limit down to the ticks already
        // spent so the delegate self-terminates at its next loop check.
        _debugger.State.MaxLoopIterations = _debugger.State.LoopTicks;
        _debugger.Dispose();
        _cts.Dispose();
    }
}