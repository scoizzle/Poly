using Poly.Analysis;
using Poly.Ast;
using Poly.Ast.Nodes;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Extensions.CSharp;

/// <summary>Host-facing convenience over <see cref="Interpreter"/> with C#'s type system as the explicit target.</summary>
public static class CSharpInterpreter {
    /// <summary>The standard pipeline exposed with C#'s target as the default for callers of this facade.</summary>
    public static CSharpAnalyzerFacade Analyzer { get; } = new();

    public static AnalysisResult Analyze(Node node) => Interpreter.Analyze(node, CSharpTypeSystem.Shared);

    public static AnalysisResult Analyze(Node node, ITypeSource source, Action<AnalysisContext>? setup = null) =>
        Interpreter.Analyze(node, source, CSharpTypeSystem.Shared, setup);

    public static AnalysisResult Analyze(Node node, IReadOnlyList<ITypeSource> sources, Action<AnalysisContext>? setup = null) =>
        Interpreter.Analyze(node, sources, CSharpTypeSystem.Shared, setup);

    public static VmProgram Compile(Node node, CompilationMode mode = CompilationMode.Normal) =>
        Interpreter.Compile(node, CSharpTypeSystem.Shared, mode);

    public static VmProgram Compile(Node node, ITypeSource source, CompilationMode mode = CompilationMode.Normal) =>
        Interpreter.Compile(node, source, CSharpTypeSystem.Shared, mode);

    public static VmProgram Compile(Node node, IReadOnlyList<ITypeSource> sources, CompilationMode mode = CompilationMode.Normal) =>
        Interpreter.Compile(node, sources, CSharpTypeSystem.Shared, mode);

    public static VmProgram CompileChecked(Node node, ITypeSource source, CompilationMode mode = CompilationMode.Normal) =>
        Interpreter.CompileChecked(node, source, CSharpTypeSystem.Shared, mode);

    public static VmProgram Compile(Node node, AnalysisResult analysis, CompilationMode mode = CompilationMode.Normal) =>
        Interpreter.Compile(node, analysis, mode);

    public static VmProgram Compile(Node node, AnalysisResult analysis, IReadOnlyList<Parameter> rootParameters, CompilationMode mode = CompilationMode.Normal) =>
        Interpreter.Compile(node, analysis, rootParameters, mode);

    public static long Execute(Node node) => Interpreter.Execute(node, CSharpTypeSystem.Shared);

    /// <summary>Run an already-created state through the VM entry point.</summary>
    public static void Execute(VmState state) => Interpreter.Execute(state);

    public static ExecutionResult Execute(VmProgram program, params IEnumerable<object?> args) =>
        Interpreter.Execute(program, args);

    public static ExecutionResult Execute(VmProgram program, Action<VmState> configure) =>
        Interpreter.Execute(program, configure);

    public static ExecutionResult Execute(VmProgram program, Action<VmState> configure, int valueStackSlots) =>
        Interpreter.Execute(program, configure, valueStackSlots);
}

/// <summary>The standard pipeline named by <see cref="CSharpInterpreter.Analyzer"/>, defaulting its analyses to C#.</summary>
public sealed class CSharpAnalyzerFacade {
    public IReadOnlyList<string> PassNames => Interpreter.Analyzer.PassNames;

    public AnalysisResult Analyze(Node root, Action<AnalysisContext>? setup = null, AnalysisSettings? settings = null) {
        var effective = settings?.Get<ITypeSystem>() is not null
            ? settings
            : (settings ?? AnalysisSettings.Default).With<ITypeSystem>(CSharpTypeSystem.Shared);
        return Interpreter.Analyzer.Analyze(root, setup, effective);
    }
}
