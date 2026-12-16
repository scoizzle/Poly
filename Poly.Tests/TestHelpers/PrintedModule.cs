using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Language;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation.CSharp;

using Diagnostic = Microsoft.CodeAnalysis.Diagnostic;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// One analyzed, lowered and printed module per DSL text and session seed, with one Roslyn compilation per printed
/// text. A printed module keeps only <c>static const</c> enum fields, every run creates fresh instances, the storage
/// port is passed per side, and <c>ActionScope</c> state is async-local, so the loaded assembly can be shared;
/// nothing here unloads it.
/// </summary>
static class PrintedModule {
    sealed class CompiledText {
        readonly string _cs;
        readonly Lazy<CSharpCompilation> _compilation;
        readonly Lazy<IReadOnlyList<Diagnostic>> _errors;
        readonly Lazy<Assembly> _assembly;

        public CompiledText(string cs) {
            _cs = cs;
            _compilation = new Lazy<CSharpCompilation>(CreateCompilation);
            _errors = new Lazy<IReadOnlyList<Diagnostic>>(() =>
                [.. _compilation.Value.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)]);
            _assembly = new Lazy<Assembly>(Load);
        }

        public IReadOnlyList<Diagnostic> Errors => _errors.Value;

        public Lazy<Assembly> Assembly => _assembly;

        CSharpCompilation CreateCompilation() {
            var tree = CSharpSyntaxTree.ParseText(
                "#nullable enable\n" + ExportedCSharp.MissingPolyRuntimeUsings(_cs) + _cs);
            return CSharpCompilation.Create(
                "PrintedModule",
                [tree],
                RoslynReferences.Platform,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        }

        Assembly Load() {
            var diagnostics = Errors;
            if (diagnostics.Count != 0)
                throw new InvalidOperationException(
                    string.Join("\n", diagnostics) + "\n" + _cs);
            using var pe = new MemoryStream();
            var emit = _compilation.Value.Emit(pe);
            if (!emit.Success)
                throw new InvalidOperationException(string.Join("\n", emit.Diagnostics
                    .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)) + "\n" + _cs);
            pe.Position = 0;
            return new AssemblyLoadContext("PrintedModule", isCollectible: true).LoadFromStream(pe);
        }
    }

    internal sealed record Module(
        Domain Domain,
        AnalysisResult Analysis,
        string Cs,
        Lazy<Assembly> Assembly,
        IReadOnlyList<Diagnostic> Errors);

    static readonly ConcurrentDictionary<(string Dsl, string Seed), Module> Modules = new();
    static readonly ConcurrentDictionary<string, CompiledText> Compiled = new(StringComparer.Ordinal);

    static CompiledText Text(string cs) => Compiled.GetOrAdd(cs, static text => new CompiledText(text));

    public static Assembly CompileForTest(string cs) => Text(cs).Assembly.Value;

    public static (string Cs, Lazy<Assembly> Assembly) For(string dsl, string[]? seed = null) {
        var ids = seed is { Length: > 0 } ? seed : SessionIds(dsl);
        var module = Get(dsl, ids);
        return (module.Cs, module.Assembly);
    }

    public static string Source(string dsl, string[]? seed = null) => For(dsl, seed).Cs;

    public static Module Get(string dsl, IReadOnlyList<string>? extensionIds = null) {
        var ids = extensionIds is { Count: > 0 } ? extensionIds : SessionIds(dsl);
        var key = (dsl, string.Join("\u001f", ids));
        return Modules.GetOrAdd(key, _ => Build(dsl, ids));
    }

    static string[] SessionIds(string dsl) {
        var uses = DslSyntaxTree.Parse(dsl).Uses;
        return uses.Count > 0 ? [.. uses] : [.. ExtensionCatalog.ProductAuthoring];
    }

    static Module Build(string dsl, IReadOnlyList<string> ids) {
        var session = ParitySessions.Create(ids);
        var changes = new PolyDslParser(dsl, session).Parse();
        var result = new DomainEvolution(DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes, session: session);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ", result.Analysis.Diagnostics
                .Where(d => d.Severity == Poly.Analysis.DiagnosticSeverity.Error)
                .Select(d => d.Message)));
        var cs = new CSharpGenerator().Generate(session.Lower(result.Root!, result.Analysis.RequireClean()));
        var compiled = Text(cs);
        return new(result.Root!, result.Analysis, cs, compiled.Assembly, compiled.Errors);
    }
}
