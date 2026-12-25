using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;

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
        if (settings.SourceGeneratorAssemblies.Count == 0)
            return new(compilation, ledger);
        var probeDirectories = settings.SourceGeneratorAssemblies
            .Select(path => Path.GetDirectoryName(Path.GetFullPath(path)))
            .Where(static directory => !string.IsNullOrWhiteSpace(directory))
            .Select(static directory => directory!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var context = new GeneratorLoadContext(probeDirectories);
        try {
            var generators = new List<ISourceGenerator>();
            foreach (var path in settings.SourceGeneratorAssemblies) {
                cancellationToken.ThrowIfCancellationRequested();
                Assembly assembly;
                try {
                    assembly = context.LoadFromAssemblyPath(Path.GetFullPath(path));
                }
                catch (Exception exception) when (exception is not OperationCanceledException) {
                    ledger.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "source-generator", "load-failed"));
                    continue;
                }
                var (types, typeLoadFailed) = TypesOf(assembly);
                var foundGenerator = false;
                foreach (var type in types) {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters)
                        continue;
                    if (typeof(ISourceGenerator).IsAssignableFrom(type)) {
                        foundGenerator = true;
                        try {
                            if (Activator.CreateInstance(type) is ISourceGenerator generator)
                                generators.Add(generator);
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException) {
                            ledger.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "source-generator", "create-failed"));
                        }
                    }
                    else if (typeof(IIncrementalGenerator).IsAssignableFrom(type)) {
                        foundGenerator = true;
                        try {
                            if (Activator.CreateInstance(type) is IIncrementalGenerator generator)
                                generators.Add(generator.AsSourceGenerator());
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException) {
                            ledger.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "source-generator", "create-failed"));
                        }
                    }
                }
                if (typeLoadFailed && !foundGenerator && LooksLikeGenerator(Path.GetFileName(path)))
                    ledger.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "source-generator", "type-load-failed"));
            }
            if (generators.Count == 0)
                return new(compilation, ledger);
            var additionalTexts = ImmutableArray.CreateBuilder<AdditionalText>();
            foreach (var path in settings.AdditionalFiles) {
                if (File.Exists(path))
                    additionalTexts.Add(new FileAdditionalText(path));
            }
            var optionsProvider = new GeneratorOptionsProvider(settings);
            var driver = CSharpGeneratorDriver.Create(
                generators, additionalTexts.ToImmutable(), settings.Parse, optionsProvider,
                new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: false));
            driver = (CSharpGeneratorDriver)driver.RunGeneratorsAndUpdateCompilation(
                compilation, out var updated, out var diagnostics, cancellationToken);
            foreach (var diagnostic in diagnostics.Where(static diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Error || diagnostic.Id is "CS8784" or "CS8785")) {
                ledger.Add(new CoverageLedgerEntry(
                    CoverageEntryKind.ConstructNotWalked, "source-generator", diagnostic.Id));
            }
            return new((CSharpCompilation)updated, ledger);
        }
        finally {
            context.Unload();
        }

        static (IEnumerable<Type> Types, bool Failed) TypesOf(Assembly assembly) {
            try {
                return (assembly.GetTypes(), false);
            }
            catch (ReflectionTypeLoadException partial) {
                return ([.. partial.Types.OfType<Type>()], partial.LoaderExceptions.Any(static exception => exception is not null));
            }
            catch (Exception exception) when (exception is not OperationCanceledException) {
                return ([], true);
            }
        }

        static bool LooksLikeGenerator(string? name) =>
            name is not null && (name.Contains("Generator", StringComparison.OrdinalIgnoreCase)
                || name.Contains("SourceGeneration", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class GeneratorLoadContext(IReadOnlyList<string> probeDirectories)
        : AssemblyLoadContext("poly-source-generators", isCollectible: true) {
        protected override Assembly? Load(AssemblyName assemblyName) {
            var name = assemblyName.Name;
            if (string.IsNullOrEmpty(name))
                return null;
            if (IsHostAssembly(name))
                return null;
            foreach (var directory in probeDirectories) {
                var candidate = Path.Combine(directory, name + ".dll");
                if (File.Exists(candidate))
                    return LoadFromAssemblyPath(candidate);
            }
            return null;
        }

        private static bool IsHostAssembly(string name) =>
            name == "Microsoft.CodeAnalysis"
            || name.StartsWith("Microsoft.CodeAnalysis.", StringComparison.Ordinal)
            || name == "System" || name.StartsWith("System.", StringComparison.Ordinal)
            || name is "netstandard" or "mscorlib";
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

    private sealed class GeneratorOptionsProvider(CompilationSettings settings) : AnalyzerConfigOptionsProvider {
        private readonly GeneratorOptions _global = new(BuildGlobalOptions(settings));
        private readonly GeneratorOptions _empty = new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        public override AnalyzerConfigOptions GlobalOptions => _global;
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _empty;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _empty;

        private static Dictionary<string, string> BuildGlobalOptions(CompilationSettings settings) {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in settings.BuildProperties)
                values["build_property." + key] = value;
            if (settings.RootNamespace.Length > 0)
                values["build_property.RootNamespace"] = settings.RootNamespace;
            if (settings.AssemblyName.Length > 0)
                values["build_property.AssemblyName"] = settings.AssemblyName;
            return values;
        }
    }

    private sealed class GeneratorOptions(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptions {
        public override bool TryGetValue(string key, out string value) =>
            values.TryGetValue(key, out value!);
    }
}
