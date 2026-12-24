using System.Collections.Immutable;
using System.Reflection;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

using Poly.Extensions.Ingestion;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>Runs the project's Roslyn source generators over the compilation, as the C# compiler does.</summary>
internal static class RoslynSourceGenerators {
    internal sealed record Result(CSharpCompilation Compilation, IReadOnlyList<CoverageLedgerEntry> Ledger);

    public static Result Run(
        CSharpCompilation compilation, CompilationSettings settings, CancellationToken cancellationToken) {
        var ledger = new List<CoverageLedgerEntry>();
        var generators = new List<ISourceGenerator>();
        foreach (var path in settings.SourceGeneratorAssemblies) {
            cancellationToken.ThrowIfCancellationRequested();
            Assembly assembly;
            try {
                assembly = Assembly.LoadFrom(path);
            }
            catch (Exception exception) when (exception is not OperationCanceledException) {
                if (LooksLikeGenerator(Path.GetFileName(path)))
                    ledger.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "source-generator", "load-failed"));
                continue;
            }
            foreach (var type in TypesOf(assembly)) {
                cancellationToken.ThrowIfCancellationRequested();
                if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters)
                    continue;
                if (typeof(ISourceGenerator).IsAssignableFrom(type)) {
                    try {
                        if (Activator.CreateInstance(type) is ISourceGenerator generator)
                            generators.Add(generator);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException) {
                        ledger.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "source-generator", "create-failed"));
                    }
                }
                else if (typeof(IIncrementalGenerator).IsAssignableFrom(type)) {
                    try {
                        if (Activator.CreateInstance(type) is IIncrementalGenerator generator)
                            generators.Add(generator.AsSourceGenerator());
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException) {
                        ledger.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "source-generator", "create-failed"));
                    }
                }
            }
        }
        if (generators.Count == 0)
            return new(compilation, ledger);
        var additionalTexts = ImmutableArray.CreateBuilder<AdditionalText>();
        foreach (var path in settings.AdditionalFiles) {
            if (File.Exists(path))
                additionalTexts.Add(new FileAdditionalText(path));
        }
        var optionsProvider = new GeneratorOptionsProvider(settings.RootNamespace, settings.AssemblyName);
        var driver = CSharpGeneratorDriver.Create(
            generators, additionalTexts.ToImmutable(), settings.Parse, optionsProvider,
            new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: false));
        driver = (CSharpGeneratorDriver)driver.RunGeneratorsAndUpdateCompilation(
            compilation, out var updated, out var diagnostics, cancellationToken);
        foreach (var diagnostic in diagnostics.Where(static diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning)) {
            ledger.Add(new CoverageLedgerEntry(
                CoverageEntryKind.ConstructNotWalked, "source-generator", diagnostic.Id));
        }
        return new((CSharpCompilation)updated, ledger);

        static IEnumerable<Type> TypesOf(Assembly assembly) {
            try {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException partial) {
                return [.. partial.Types.OfType<Type>()];
            }
            catch (Exception exception) when (exception is not OperationCanceledException) {
                return [];
            }
        }

        static bool LooksLikeGenerator(string? name) =>
            name is not null && (name.Contains("Generator", StringComparison.OrdinalIgnoreCase)
                || name.Contains("SourceGeneration", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class FileAdditionalText(string path) : AdditionalText {
        public override string Path => path;

        public override SourceText? GetText(CancellationToken cancellationToken = default) {
            try {
                return SourceText.From(File.ReadAllText(path), System.Text.Encoding.UTF8);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
                return null;
            }
        }
    }

    private sealed class GeneratorOptionsProvider(string rootNamespace, string assemblyName) : AnalyzerConfigOptionsProvider {
        private readonly GeneratorOptions _global = new(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                ["build_property.RootNamespace"] = rootNamespace,
                ["build_property.AssemblyName"] = assemblyName,
            });
        private readonly GeneratorOptions _empty = new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        public override AnalyzerConfigOptions GlobalOptions => _global;
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _empty;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _empty;
    }

    private sealed class GeneratorOptions(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptions {
        public override bool TryGetValue(string key, out string value) =>
            values.TryGetValue(key, out value!);
    }
}
