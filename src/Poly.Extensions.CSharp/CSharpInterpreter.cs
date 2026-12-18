using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Extensions.CSharp;

/// <summary>Host-facing convenience over <see cref="Interpreter"/> with C#'s type system as the explicit target.</summary>
public static class CSharpInterpreter {
    /// <summary>The standard pipeline exposed with C#'s target as the default for callers of this facade.</summary>
    public static CSharpAnalyzerFacade Analyzer { get; } = new();

    public static AnalysisResult Analyze(Node node) => Interpreter.Analyze(node, CSharpTypeSystem.Shared);

    public static AnalysisResult Analyze(Node node, ITypeSource source) =>
        Analyze(node, source, setup: null);

    public static AnalysisResult Analyze(Node node, ITypeSource source, Action<AnalysisContext>? setup) =>
        Interpreter.Analyze(node, source, CSharpTypeSystem.Shared, setup);

    public static AnalysisResult Analyze(Node node, IReadOnlyList<ITypeSource> sources) =>
        Analyze(node, sources, setup: null);

    public static AnalysisResult Analyze(Node node, IReadOnlyList<ITypeSource> sources, Action<AnalysisContext>? setup) =>
        Interpreter.Analyze(node, sources, CSharpTypeSystem.Shared, setup);

    public static VmProgram Compile(Node node) =>
        Compile(node, CompilationMode.Normal);

    public static VmProgram Compile(Node node, CompilationMode mode) =>
        Interpreter.Compile(node, CSharpTypeSystem.Shared, mode);

    public static VmProgram Compile(Node node, ITypeSource source) =>
        Compile(node, source, CompilationMode.Normal);

    public static VmProgram Compile(Node node, ITypeSource source, CompilationMode mode) =>
        Interpreter.Compile(node, source, CSharpTypeSystem.Shared, mode);

    public static VmProgram Compile(Node node, IReadOnlyList<ITypeSource> sources) =>
        Compile(node, sources, CompilationMode.Normal);

    public static VmProgram Compile(Node node, IReadOnlyList<ITypeSource> sources, CompilationMode mode) =>
        Interpreter.Compile(node, sources, CSharpTypeSystem.Shared, mode);

    public static VmProgram CompileChecked(Node node, ITypeSource source) =>
        CompileChecked(node, source, CompilationMode.Normal);

    public static VmProgram CompileChecked(Node node, ITypeSource source, CompilationMode mode) =>
        Interpreter.CompileChecked(node, source, CSharpTypeSystem.Shared, mode);

    public static VmProgram Compile(Node node, AnalysisResult analysis) =>
        Compile(node, analysis, CompilationMode.Normal);

    public static VmProgram Compile(Node node, AnalysisResult analysis, CompilationMode mode) =>
        Interpreter.Compile(node, analysis, mode);

    public static VmProgram Compile(Node node, AnalysisResult analysis, IReadOnlyList<Parameter> rootParameters) =>
        Compile(node, analysis, rootParameters, CompilationMode.Normal);

    public static VmProgram Compile(Node node, AnalysisResult analysis, IReadOnlyList<Parameter> rootParameters, CompilationMode mode) =>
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
