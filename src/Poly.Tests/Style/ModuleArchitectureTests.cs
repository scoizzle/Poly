using System.Text.RegularExpressions;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Poly.Tests.Style;

/// <summary>
/// The module layering guard (module split plan, slice 1). A project or source file may
/// reference only the modules to its left in the target layering, with the monolith's
/// current wrong-way files allow-listed one by one with the slice that removes them.
///
/// Two levels because a project reference check cannot see inside the monolith:
/// <list type="bullet">
/// <item>every ProjectReference points leftward (or at the monolith until slice 8);</item>
/// <item>every real Poly namespace/type reference in source points leftward; the allow-list
/// must match the scan exactly, so an entry that is gone fails and must be deleted with its
/// removing slice;</item>
/// <item>an InternalsVisibleTo grant points only to tests or to a module to the left (the
/// monolith's existing grants are the exception slice 8 removes);</item>
/// <item>Poly.Grammar, including its read ports and write/print ports and adapters, references
/// only Grammar and the BCL.</item>
/// </list>
/// Comments and string literals are stripped before scanning, so documentation and generated
/// text do not count; source positions are logical paths (the optional leading <c>src/</c> is
/// stripped), so the guard keeps the same keys across the slice 1 relocation.
/// </summary>
public class ModuleArchitectureTests {
    private static readonly string Repo = FindRepoRoot();

    /// <summary>Target layering, lowest first. Equal ranks are sibling extensions/hosts (or an app).</summary>
    private static readonly Dictionary<string, int> Rank = new(StringComparer.Ordinal) {
        ["Runtime"] = 0,
        ["Grammar"] = 1,
        ["Introspection"] = 2,
        ["Ast"] = 3,
        ["Analysis"] = 4,
        ["Interpretation"] = 5,
        ["DomainModeling"] = 6,
        ["CSharp"] = 7,
        ["Extension"] = 7,
        ["Compile"] = 8,
        ["DslCompiler"] = 9,
        ["Mcp"] = 9,
        ["Root"] = 10,
        ["Benchmarks"] = 11,
        ["Demo"] = 11,
    };

    private static readonly HashSet<string> TestProjects = new(StringComparer.Ordinal) {
        "Poly.Tests",
        "Poly.IntegrationTests",
    };

    /// <summary>Today's wrong-way source files; each names the slice that removes it.</summary>
    private static readonly Dictionary<string, string> WrongWayAllowList = new(StringComparer.Ordinal) {
        // Edge 1: Analysis -> Interpretation (AstTypeIdentity and AST-backed definitions move down in slice 6).
        ["Poly/Analysis/AnalysisTypeSystem.cs"] = "slice 6",
        // Edge 2: Analysis -> C# default type system (slice 4 cuts the default and moves C# out).
        ["Poly/Analysis/AnalysisContext.cs"] = "slice 4",
        ["Poly/Analysis/AnalysisResult.cs"] = "slice 4",
        // Edge 3: Introspection -> C# built-ins/shared (slice 4 adds the neutral CLR type system).
        ["Poly/Introspection/CommonLanguageRuntime/ClrTypeDefinition.cs"] = "slice 4",
        // Edge 4: Interpretation.Analysis -> C# rules (slice 4 declares neutral rule interfaces).
        ["Poly/Interpretation/Analysis/ConstantFolding/ConstantFoldingPass.cs"] = "slice 4 (C#), slice 7 (DomainObject)",
        ["Poly/Interpretation/Analysis/Semantics/AwaitPattern.cs"] = "slice 4",
        ["Poly/Interpretation/Analysis/Semantics/DateOffsetRule.cs"] = "slice 4",
        ["Poly/Interpretation/Analysis/Semantics/SyntaxTypeCompatibilityAnalyzer.cs"] = "slice 4",
        ["Poly/Interpretation/Analysis/Semantics/TypeDefinitionNodeAnalyzer.cs"] = "slice 4",
        // Edge 5: Interpretation.Vm.Abi -> C# shared type system (slice 4 passes the caller's ITypeSystem).
        ["Poly/Interpretation/Vm/Abi/LocalType.cs"] = "slice 4",
        // Edge 6: DomainModeling -> C# (slice 4 moves the C# extension and cuts these 23 files).
        ["Poly/DomainModeling/Compile/CatalogIndex.cs"] = "slice 4",
        ["Poly/DomainModeling/Compile/ConstraintCompiler.cs"] = "slice 4",
        ["Poly/DomainModeling/Compile/DomainSession.Emit.cs"] = "slice 4",
        ["Poly/DomainModeling/Compile/DomainSession.cs"] = "slice 4",
        ["Poly/DomainModeling/Libraries/Storage/UniqueConstraintCompiler.cs"] = "slice 4",
        ["Poly/DomainModeling/Libraries/Temporal/TemporalLowering.cs"] = "slice 4",
        ["Poly/DomainModeling/Libraries/Tests/TestsArtifactContributor.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/ConstraintCheckWriter.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/DomainExpressionLoweringPass.Calls.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/DomainExpressionLoweringPass.Match.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/DomainExpressionLoweringPass.Temporal.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/DomainToCSharpExporter.Actions.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/DomainToCSharpExporter.Invariants.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/DomainToCSharpExporter.Notify.Deferral.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/DomainToCSharpExporter.Notify.Dispatch.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/DomainToCSharpExporter.Stages.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/DomainToCSharpExporter.StoreBind.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/DomainToCSharpExporter.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/EffectLoweringPass.cs"] = "slice 4",
        ["Poly/DomainModeling/Lowering/FailureLowering.cs"] = "slice 4",
        ["Poly/DomainModeling/Meaning/DomainTypeDefinitionProvider.cs"] = "slice 4",
        ["Poly/DomainModeling/Meaning/DomainTypeMapping.cs"] = "slice 4",
        ["Poly/DomainModeling/Runtime/ModuleInstanceExecutor.cs"] = "slice 4",
        // Edge 7: Interpretation.Vm.Abi -> the Poly.DomainModeling.Runtime namespace (slice 3 renames it to Poly.Runtime).
        ["Poly/Interpretation/Vm/Abi/AbiEmitter.Expressions.cs"] = "slice 3",
        ["Poly/Interpretation/Vm/Abi/AbiEmitter.Invoke.cs"] = "slice 3",
        // Outside the plan's 35: Interpretation -> DomainModeling.Ontology.DomainObject (slice 7 extracts Interpretation
        // without DomainModeling; discovered while writing the guard).
        ["Poly/Interpretation/NodeFacts.cs"] = "slice 7",
        ["Poly/Interpretation/Vm/Abi/AbiEmitter.cs"] = "slice 7",
    };

    [Test]
    public async Task ProjectReferences_PointOnlyToLowerModules() {
        var projects = SolutionProjects();
        var byFullPath = projects.ToDictionary(project => project.FullPath, StringComparer.OrdinalIgnoreCase);
        var offenders = new List<string>();

        foreach (var project in projects) {
            var source = project.Module;
            if (source == "Tests")
                continue;
            var document = XDocument.Load(project.FullPath);
            var directory = Path.GetDirectoryName(project.FullPath)!;
            foreach (var reference in document.Descendants("ProjectReference")) {
                var include = (string?)reference.Attribute("Include");
                if (string.IsNullOrWhiteSpace(include)) {
                    offenders.Add($"{project.RelativePath}: ProjectReference without Include");
                    continue;
                }
                var targetFullPath = Path.GetFullPath(Path.Combine(directory, include.Replace('\\', Path.DirectorySeparatorChar)));
                if (!byFullPath.TryGetValue(targetFullPath, out var target)) {
                    offenders.Add($"{project.RelativePath} -> {include}: target is not a solution project");
                    continue;
                }
                if (TestProjects.Contains(target.Name)) {
                    offenders.Add($"{project.RelativePath} -> {target.RelativePath}: production module references a test project");
                    continue;
                }
                if (source == "Grammar") {
                    offenders.Add($"{project.RelativePath} -> {target.RelativePath}: Grammar references only Grammar/BCL");
                    continue;
                }
                if (source == "Runtime") {
                    offenders.Add($"{project.RelativePath} -> {target.RelativePath}: Runtime references only Runtime/BCL");
                    continue;
                }
                // The monolith contains the core layers through DomainModeling (and the C#/DSL front ends for now),
                // so every higher module may still reference it until slice 8 dissolves it.
                if (target.Name == "Poly")
                    continue;
                var sourceRank = ModuleRank(source!);
                var targetRank = ModuleRank(target.Module!);
                if (targetRank > sourceRank)
                    offenders.Add($"{project.RelativePath} -> {target.RelativePath}: references a higher module");
            }
        }

        await Assert.That(string.Join("\n", offenders)).IsEmpty();
    }

    [Test]
    public async Task SourceReferences_PointOnlyToLowerModules_AndAllowListIsExact() {
        var violations = ScannedSourceViolations.Value;
        var unexpected = violations.Keys.Except(WrongWayAllowList.Keys).OrderBy(path => path, StringComparer.Ordinal).ToList();
        var stale = WrongWayAllowList.Keys.Except(violations.Keys).OrderBy(path => path, StringComparer.Ordinal).ToList();
        var messages = new List<string>();
        foreach (var path in unexpected)
            messages.Add($"{path}: {string.Join(", ", violations[path])} (not in the allow-list)");
        foreach (var path in stale)
            messages.Add($"{path}: allow-listed for {WrongWayAllowList[path]} but no wrong-way reference remains; delete the entry");

        await Assert.That(string.Join("\n", messages)).IsEmpty()
            .Because($"today's wrong-way files are allow-listed with their removing slice:\n{string.Join("\n", WrongWayAllowList.Select(entry => $"{entry.Key}: {entry.Value}"))}");
    }

    /// <summary>
    /// The semantic scan must not be defeatable by a namespace imported for a whole file or
    /// assembly. The probes are compiled in memory with the monolith's real global usings and
    /// never written to the tree.
    /// </summary>
    [Test]
    public async Task Guard_DetectsReferencesImportedThroughGlobalUsings_AndNamespaceScopes() {
        var monolith = SolutionProjects().Single(project => project.Name == "Poly");
        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly/Interpretation/GuardProbe.cs"] =
                "namespace Poly.Interpretation;\ninternal sealed class GuardProbe { private DomainSession? _session; }\n",
            ["Poly/Ast/GuardProbeAst.cs"] =
                "namespace Poly.Ast;\ninternal sealed class GuardProbeAst { private AnalysisResult? _result; }\n",
            ["Poly/Ast/GuardProbeUsing.cs"] =
                "namespace Poly.Ast {\n    using Poly.Analysis;\n    internal sealed class GuardProbeUsing { }\n}\n",
        };
        var violations = ScanProject(monolith, probes);

        await Assert.That(violations.ContainsKey("Poly/Interpretation/GuardProbe.cs")).IsTrue()
            .Because("DomainSession is imported from Poly.DomainModeling.Compile by DomainModeling/GlobalUsings.cs");
        await Assert.That(violations.ContainsKey("Poly/Ast/GuardProbeAst.cs")).IsTrue()
            .Because("AnalysisResult is imported from Poly.Analysis by Poly/GlobalUsings.cs");
        await Assert.That(violations.ContainsKey("Poly/Ast/GuardProbeUsing.cs")).IsTrue()
            .Because("a namespace-scoped using of Poly.Analysis inside Poly.Ast is rightward");
    }

    [Test]
    public async Task InternalsVisibleTo_GrantsOnlyTestsOrLowerModules() {
        var projects = SolutionProjects();
        var projectsByName = projects.ToDictionary(project => project.Name, StringComparer.Ordinal);
        var csprojGrants = new List<(string Project, string Target)>();
        var sourceGrants = new List<(string Project, string Target)>();

        foreach (var project in projects) {
            var document = XDocument.Load(project.FullPath);
            foreach (var grant in document.Descendants("InternalsVisibleTo")) {
                var target = (string?)grant.Attribute("Include");
                if (!string.IsNullOrWhiteSpace(target))
                    csprojGrants.Add((project.Name, target.Trim()));
            }
            foreach (var file in SourceFiles(project.Directory)) {
                var text = await File.ReadAllTextAsync(file);
                foreach (Match match in AssemblyGrant().Matches(text))
                    sourceGrants.Add((project.Name, match.Groups[1].Value));
            }
        }

        var offenders = new List<string>();
        foreach (var (sourceName, targetName) in csprojGrants.Concat(sourceGrants)) {
            if (TestProjects.Contains(targetName))
                continue;
            if (sourceName == "Poly") {
                // Monolith exception: hosts/packs already consume its internals; slice 8 dissolves the monolith
                // and removes this exception from the guard.
                continue;
            }
            if (!projectsByName.TryGetValue(sourceName, out var source))
                offenders.Add($"{sourceName} -> {targetName}: source project not found");
            else if (!projectsByName.TryGetValue(targetName, out var target))
                offenders.Add($"{sourceName} -> {targetName}: target is not a solution project");
            else if (ModuleRank(target.Module!) > ModuleRank(source.Module!))
                offenders.Add($"{sourceName} -> {targetName}: InternalsVisibleTo grants a higher module");
            else if (source.Module == "Grammar")
                offenders.Add($"{sourceName} -> {targetName}: Grammar references only Grammar/BCL");
        }

        await Assert.That(string.Join("\n", offenders)).IsEmpty();
    }

    private static readonly string[] GrammarRequiredFiles = [
        "IToken.cs",
        "ITokenReader.cs",
        "BufferedTokenReader.cs",
        "Matcher.cs",
        "ITokenWriter.cs",
        "Printer.cs",
        "Language.cs",
        "SourceText.cs",
        "SpanToken.cs",
        "StringTokenWriter.cs",
        "ListTokenReader.cs",
    ];

    [Test]
    public async Task Grammar_PortsAndAdapters_ReferenceOnlyGrammarAndBcl() {
        var projects = SolutionProjects();
        var offenders = new List<string>();
        var found = new HashSet<string>(StringComparer.Ordinal);
        // Before extraction Grammar lives in the monolith; after extraction it is its own project. Either way its
        // own project must stay BCL-only (the monolith's references are checked by the project-reference test).
        foreach (var project in projects.Where(project => project.Module == "Grammar")) {
            var document = XDocument.Load(project.FullPath);
            foreach (var reference in document.Descendants("ProjectReference"))
                offenders.Add($"{project.RelativePath}: Grammar has a ProjectReference {(string?)reference.Attribute("Include")}");
            foreach (var package in document.Descendants("PackageReference")) {
                var privateAssets = (string?)package.Attribute("PrivateAssets");
                if (!string.Equals(privateAssets, "all", StringComparison.OrdinalIgnoreCase))
                    offenders.Add($"{project.RelativePath}: Grammar has a runtime/compile PackageReference {(string?)package.Attribute("Include")}");
            }
        }
        foreach (var project in projects) {
            foreach (var file in SourceFiles(project.Directory)) {
                var relative = LogicalPath(file);
                if (ModuleOfFile(relative) == "Grammar")
                    found.Add(Path.GetFileName(file));
            }
        }
        foreach (var (path, references) in ScannedSourceViolations.Value) {
            if (ModuleOfFile(path) != "Grammar")
                continue;
            foreach (var reference in references)
                offenders.Add($"{path}: {reference}");
        }

        await Assert.That(found).IsNotEmpty()
            .Because("Grammar is the first core module; its files are under Poly/Grammar before extraction and Poly.Grammar after");
        var missing = GrammarRequiredFiles.Where(name => !found.Contains(name)).ToList();
        foreach (var name in missing)
            offenders.Add($"{name}: expected Grammar port/adapter file was not scanned");
        await Assert.That(string.Join("\n", offenders)).IsEmpty();
    }

    private static readonly Lazy<IReadOnlyDictionary<string, SortedSet<string>>> ScannedSourceViolations =
        new(ScanAllSourceReferences);

    private static readonly Lazy<IReadOnlyDictionary<string, MetadataReference>> ReferencePool = new(LoadReferencePool);

    private static Dictionary<string, SortedSet<string>> ScanAllSourceReferences() {
        var violations = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var project in SolutionProjects()) {
            if (project.Module == "Tests")
                continue;
            foreach (var (path, references) in ScanProject(project, extraSources: null)) {
                if (!violations.TryGetValue(path, out var set))
                    violations[path] = set = new SortedSet<string>(StringComparer.Ordinal);
                set.UnionWith(references);
            }
        }
        return violations;
    }

    /// <summary>
    /// Resolves real references with Roslyn so a namespace imported by a global using,
    /// a file/namespace-scoped using, or a project &lt;Using&gt; cannot hide a rightward
    /// type reference. Extra in-memory sources let tests probe the guard without touching disk.
    /// </summary>
    private static Dictionary<string, SortedSet<string>> ScanProject(
        SolutionProject project,
        IReadOnlyDictionary<string, string>? extraSources) {
        var violations = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var trees = new List<SyntaxTree>();
        var logicalPaths = new Dictionary<SyntaxTree, string>();

        foreach (var file in SourceFiles(project.Directory)) {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), parse, path: file);
            trees.Add(tree);
            logicalPaths[tree] = LogicalPath(file);
        }
        if (extraSources is not null) {
            foreach (var (logicalPath, text) in extraSources) {
                var tree = CSharpSyntaxTree.ParseText(text, parse, path: Path.Combine(Repo, logicalPath));
                trees.Add(tree);
                logicalPaths[tree] = logicalPath;
            }
        }

        var document = XDocument.Load(project.FullPath);
        var projectModules = SourceFiles(project.Directory)
            .Select(file => ModuleOfFile(LogicalPath(file)))
            .Where(module => module is not null)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var projectUsings = new List<string>();
        var implicitUsings = document.Descendants("ImplicitUsings")
            .Any(element => string.Equals(element.Value.Trim(), "enable", StringComparison.OrdinalIgnoreCase)
                || string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
        if (implicitUsings) {
            projectUsings.AddRange([
                "System", "System.Collections.Generic", "System.IO", "System.Linq",
                "System.Net.Http", "System.Threading", "System.Threading.Tasks",
            ]);
        }
        foreach (var usingElement in document.Descendants("Using")) {
            var include = ((string?)usingElement.Attribute("Include"))?.Trim();
            if (string.IsNullOrWhiteSpace(include))
                continue;
            foreach (var part in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                projectUsings.Add(part);
            var target = TargetModule(include);
            if (target is not null && projectModules.Any(module => IsForbidden(module!, target))) {
                var csprojPath = LogicalPath(project.FullPath);
                if (!violations.TryGetValue(csprojPath, out var set))
                    violations[csprojPath] = set = new SortedSet<string>(StringComparer.Ordinal);
                set.Add($"<Using Include=\"{include}\"> -> {target}");
            }
        }
        if (projectUsings.Count > 0) {
            var generated = string.Join("\n", projectUsings.Distinct(StringComparer.Ordinal)
                .Select(name => $"global using {name};")) + "\n";
            trees.Add(CSharpSyntaxTree.ParseText(generated, parse, path: project.FullPath + ".GlobalUsings.g.cs"));
        }

        var references = ReferencePool.Value
            .Where(entry => !string.Equals(entry.Key, project.Name + ".dll", StringComparison.OrdinalIgnoreCase))
            .Where(entry => !TestProjects.Any(test => string.Equals(entry.Key, test + ".dll", StringComparison.OrdinalIgnoreCase)))
            .Select(entry => entry.Value)
            .ToList();
        var compilation = CSharpCompilation.Create(
            project.Name,
            trees,
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: true,
                nullableContextOptions: NullableContextOptions.Enable));

        foreach (var tree in trees) {
            if (!logicalPaths.TryGetValue(tree, out var logicalPath)
                || ModuleOfFile(logicalPath) is not { } owner)
                continue;
            var root = tree.GetRoot();
            var model = compilation.GetSemanticModel(tree, ignoreAccessibility: true);

            foreach (var directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>()) {
                var symbol = model.GetSymbolInfo(directive.NamespaceOrType).Symbol;
                var target = ModuleOfSymbol(symbol) ?? TargetModule(directive.NamespaceOrType.ToString());
                Record(logicalPath, owner, target, $"using {directive.NamespaceOrType}");
            }

            foreach (var simple in root.DescendantNodes().OfType<SimpleNameSyntax>()) {
                if (simple.Ancestors().Any(ancestor => ancestor is UsingDirectiveSyntax))
                    continue;
                if (simple.Ancestors().Any(ancestor => ancestor is BaseNamespaceDeclarationSyntax ns && ns.Name.Span.Contains(simple.Span)))
                    continue;
                var info = model.GetSymbolInfo(simple);
                var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                var target = ModuleOfSymbol(symbol);
                if (target is null)
                    continue;
                Record(logicalPath, owner, target, symbol!.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat));
            }
        }
        return violations;

        void Record(string logicalPath, string owner, string? target, string reference) {
            if (target is null || !IsForbidden(owner, target))
                return;
            if (!violations.TryGetValue(logicalPath, out var set))
                violations[logicalPath] = set = new SortedSet<string>(StringComparer.Ordinal);
            set.Add($"{reference} -> {target}");
        }
    }

    private static IReadOnlyDictionary<string, MetadataReference> LoadReferencePool() {
        var pool = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in Poly.Tests.TestHelpers.RoslynReferences.Platform) {
            var display = reference.Display;
            if (!string.IsNullOrEmpty(display))
                pool[Path.GetFileName(display)] = reference;
        }
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")) {
            var name = Path.GetFileName(path);
            if (!pool.ContainsKey(name))
                pool[name] = Poly.Tests.TestHelpers.RoslynReferences.ForPath(path);
        }
        return pool;
    }

    private static string? ModuleOfSymbol(ISymbol? symbol) {
        if (symbol is IAliasSymbol alias)
            symbol = alias.Target;
        if (symbol is null or ILocalSymbol or IParameterSymbol or ITypeParameterSymbol
            or IRangeVariableSymbol or ILabelSymbol or IDiscardSymbol)
            return null;
        if (symbol is INamespaceSymbol namedNamespace)
            return namedNamespace.IsGlobalNamespace ? null : TargetModule(namedNamespace.ToDisplayString());
        // A type or member declared in this compilation belongs to the module of its source folder; this keeps
        // the Poly.Runtime namespace outlier (Poly.DomainModeling.Runtime) on Runtime when it names itself.
        foreach (var location in symbol.Locations) {
            if (location.IsInSource && location.SourceTree is { } tree && ModuleOfFile(LogicalPath(tree.FilePath)) is { } declared)
                return declared;
        }
        var ns = symbol.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace)
            return null;
        return TargetModule(ns.ToDisplayString());
    }

    private static bool IsForbidden(string owner, string target) {
        if (owner == "Grammar")
            return target != "Grammar";
        if (owner == "Runtime")
            return target != "Runtime";
        return ModuleRank(target) > ModuleRank(owner);
    }

    private sealed record SolutionProject(string Name, string RelativePath, string FullPath, string Directory, string? Module);

    private static List<SolutionProject> SolutionProjects() {
        var solution = XDocument.Load(Path.Combine(Repo, "Poly.slnx"));
        var projects = new List<SolutionProject>();
        foreach (var element in solution.Descendants("Project")) {
            var path = ((string?)element.Attribute("Path"))?.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(path))
                continue;
            var fullPath = Path.GetFullPath(Path.Combine(Repo, path));
            var name = Path.GetFileNameWithoutExtension(fullPath);
            projects.Add(new SolutionProject(
                name,
                path,
                fullPath,
                Path.GetDirectoryName(fullPath)!,
                ProjectModule(name)));
        }
        return projects;
    }

    private static string? ProjectModule(string projectName) => projectName switch {
        "Poly" => "DomainModeling",
        "Poly.Runtime" => "Runtime",
        "Poly.Grammar" => "Grammar",
        "Poly.Mcp" => "Mcp",
        "Poly.Compile" => "Compile",
        "Poly.DslCompiler" => "DslCompiler",
        "polyc" => "Root",
        "Poly.Tests" or "Poly.IntegrationTests" => "Tests",
        "Poly.Benchmarks" => "Benchmarks",
        "Poly.Demo" or "Poly.Demo.Shared" or "Poly.Demo.Web" or "Poly.RestApi" => "Demo",
        _ when projectName.StartsWith("Poly.Packs.", StringComparison.Ordinal) => "Extension",
        _ => null,
    };

    private static int ModuleRank(string module) =>
        Rank.TryGetValue(module, out var rank) ? rank : throw new InvalidOperationException($"Unmapped module '{module}'");

    private static IEnumerable<string> SourceFiles(string directory) {
        if (!System.IO.Directory.Exists(directory))
            return [];
        return System.IO.Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(file => !IsBuildOutput(file))
            .OrderBy(file => file, StringComparer.Ordinal);
    }

    private static bool IsBuildOutput(string file) {
        var relative = Path.GetRelativePath(Repo, file);
        return relative.Split(Path.DirectorySeparatorChar)
            .Any(segment => segment is "bin" or "obj" or ".git" or "node_modules" or ".vs");
    }

    private static string LogicalPath(string file) {
        var relative = Path.GetRelativePath(Repo, file).Replace('\\', '/');
        return relative.StartsWith("src/", StringComparison.Ordinal) ? relative[4..] : relative;
    }

    private static string? ModuleOfFile(string logicalPath) {
        if (logicalPath.StartsWith("Poly/Grammar/", StringComparison.Ordinal)) return "Grammar";
        if (logicalPath.StartsWith("Poly/Introspection/", StringComparison.Ordinal)) return "Introspection";
        if (logicalPath.StartsWith("Poly/Ast/", StringComparison.Ordinal)) return "Ast";
        if (logicalPath.StartsWith("Poly/Analysis/", StringComparison.Ordinal)) return "Analysis";
        if (logicalPath.StartsWith("Poly/Interpretation/CSharp/", StringComparison.Ordinal)) return "CSharp";
        if (logicalPath.StartsWith("Poly/Interpretation/", StringComparison.Ordinal)) return "Interpretation";
        if (logicalPath.StartsWith("Poly/DomainModeling/", StringComparison.Ordinal)) return "DomainModeling";
        if (logicalPath.StartsWith("Poly.Grammar/", StringComparison.Ordinal)) return "Grammar";
        if (logicalPath.StartsWith("Poly.Runtime/", StringComparison.Ordinal)) return "Runtime";
        if (logicalPath.StartsWith("Poly.Mcp/", StringComparison.Ordinal)) return "Mcp";
        if (logicalPath.StartsWith("Poly.Compile/", StringComparison.Ordinal)) return "Compile";
        if (logicalPath.StartsWith("Poly.DslCompiler/", StringComparison.Ordinal)) return "DslCompiler";
        if (logicalPath.StartsWith("Poly.Packs.", StringComparison.Ordinal)) return "Extension";
        if (logicalPath.StartsWith("polyc/", StringComparison.Ordinal)) return "Root";
        if (logicalPath.StartsWith("Poly.Benchmarks/", StringComparison.Ordinal)) return "Benchmarks";
        if (logicalPath.StartsWith("Poly.Demo/", StringComparison.Ordinal)
            || logicalPath.StartsWith("Poly.RestApi/", StringComparison.Ordinal)) return "Demo";
        if (logicalPath.StartsWith("Poly.Tests/", StringComparison.Ordinal)
            || logicalPath.StartsWith("Poly.IntegrationTests/", StringComparison.Ordinal)) return "Tests";
        return null;
    }

    private static string? TargetModule(string namespaceName) {
        if (NamespaceIs(namespaceName, "Poly.Interpretation.CSharp")) return "CSharp";
        if (NamespaceIs(namespaceName, "Poly.Grammar")) return "Grammar";
        if (NamespaceIs(namespaceName, "Poly.Introspection")) return "Introspection";
        if (NamespaceIs(namespaceName, "Poly.Ast")) return "Ast";
        if (NamespaceIs(namespaceName, "Poly.Analysis")) return "Analysis";
        if (NamespaceIs(namespaceName, "Poly.Interpretation")) return "Interpretation";
        if (NamespaceIs(namespaceName, "Poly.DomainModeling")) return "DomainModeling";
        if (NamespaceIs(namespaceName, "Poly.Runtime")) return "Runtime";
        if (NamespaceIs(namespaceName, "Poly.Mcp")) return "Mcp";
        if (NamespaceIs(namespaceName, "Poly.Compile")) return "Compile";
        if (NamespaceIs(namespaceName, "Poly.DslCompiler")) return "DslCompiler";
        if (NamespaceIs(namespaceName, "Poly.Packs")) return "Extension";
        if (NamespaceIs(namespaceName, "Polyc")) return "Root";
        // The monolith's Poly.Extensions helper folder is retired intact in slice 2; it is not a project today.
        if (NamespaceIs(namespaceName, "Poly.Extensions")) return null;
        return null;
    }

    private static bool NamespaceIs(string namespaceName, string root) =>
        namespaceName == root || namespaceName.StartsWith(root + ".", StringComparison.Ordinal);

    private static Regex AssemblyGrant() =>
        new(@"\[assembly\s*:\s*InternalsVisibleTo\s*\(\s*""([^""]+)""", RegexOptions.Compiled);

    private static string FindRepoRoot() {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Poly.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Poly.slnx not found above the test assembly.");
    }

}
