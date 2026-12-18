using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Poly.Tests.Style;

/// <summary>
/// The module layering guard (module split plan, slice 1). A project or source file may
/// reference only the modules to its left in the target layering, with the monolith's
/// current wrong-way files allow-listed one by one with the slice that removes them.
///
/// Two levels because a project reference check cannot see inside the monolith:
/// <list type="bullet">
/// <item>every ProjectReference points leftward (or at the monolith until slice 8);</item>
/// <item>every explicit <c>using</c>/<c>using static</c>/<c>using Alias =</c> directive,
/// namespace declaration and qualified <c>Poly.*</c> reference points leftward; the allow-list
/// must match the scan exactly, so an entry that is gone fails and must be deleted with its
/// removing slice;</item>
/// <item>no <c>global using</c> in a source file or <c>&lt;Using&gt;</c> item in a project file
/// imports a namespace from a module above the lowest module compiled in that assembly;</item>
/// <item>no module file uses the root <c>namespace Poly;</c> to reach sibling or higher modules
/// without a <c>Poly.</c> reference;</item>
/// <item>an InternalsVisibleTo grant points only to tests or to a module to the left (the
/// monolith's existing grants are the exception slice 8 removes);</item>
/// <item>Poly.Grammar, including its read ports and write/print ports and adapters, references
/// only Grammar and the BCL.</item>
/// </list>
/// Comments and string/char literals are stripped before scanning, so documentation and generated
/// text do not count. The scan is lexical, never a syntax parse: preview <c>union</c>/<c>closed</c>
/// syntax cannot cause a fail-open parse error. Source positions are logical paths (the optional
/// leading <c>src/</c> is stripped), so the guard keeps the same keys across the slice 1 relocation.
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

    [Test]
    public async Task Guard_RejectsUpwardGlobalAndProjectUsings() {
        var monolith = SolutionProjects().Single(project => project.Name == "Poly");
        var sourceProbes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly/GlobalProbe.cs"] = "global using Poly.Analysis;\n",
        };
        var sourceViolations = ScanProject(monolith, sourceProbes);
        await Assert.That(sourceViolations.ContainsKey("Poly/GlobalProbe.cs")).IsTrue()
            .Because("a global using of Poly.Analysis in the monolith is above its lowest compiled module (Introspection)");

        var projectViolations = ScanProject(monolith, extraProjectUsings: ["Poly.Analysis"]);
        await Assert.That(projectViolations.ContainsKey("Poly/Poly.csproj")).IsTrue()
            .Because("a .csproj <Using Include=\"Poly.Analysis\"> in the monolith is upward");
    }

    [Test]
    public async Task Guard_RejectsUnqualifiedReferencesFromHigherModules() {
        var monolith = SolutionProjects().Single(project => project.Name == "Poly");
        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            // Higher-module declarations the probes would resolve unqualified.
            ["Poly/DomainModeling/Compile/GuardProbeDecl.cs"] =
                "namespace Poly.DomainModeling.Compile;\npublic union ProbeOutcome { int A; string B; }\ninternal closed record ProbeBase(string Name);\n",
            // (ii) Interpretation -> unqualified DomainSession (enabled by the explicit import).
            ["Poly/Interpretation/GuardProbe.cs"] =
                "using Poly.DomainModeling.Compile;\nnamespace Poly.Interpretation;\ninternal sealed class GuardProbe { private DomainSession? _session; }\n",
            // (iii) Ast -> unqualified AnalysisResult.
            ["Poly/Ast/GuardProbeAst.cs"] =
                "using Poly.Analysis;\nnamespace Poly.Ast;\ninternal sealed class GuardProbeAst { private AnalysisResult? _result; }\n",
            // (iv) Introspection -> Node via global using Poly.Ast.
            ["Poly/Introspection/GuardProbeNode.cs"] =
                "global using Poly.Ast;\nnamespace Poly.Introspection;\ninternal static class GuardProbeNode { private static Node? n; }\n",
            // (v) Interpretation -> a union type in a higher module.
            ["Poly/Interpretation/GuardProbeUnion.cs"] =
                "using Poly.DomainModeling.Compile;\nnamespace Poly.Interpretation;\ninternal sealed class GuardProbeUnion { private ProbeOutcome? _outcome; }\n",
            // (vi) Interpretation -> a closed record in a higher module.
            ["Poly/Interpretation/GuardProbeClosed.cs"] =
                "using Poly.DomainModeling.Compile;\nnamespace Poly.Interpretation;\ninternal sealed class GuardProbeClosed { private ProbeBase? _base; }\n",
            // The namespace-declaration loophole: a lower-module file declaring the higher namespace.
            ["Poly/Interpretation/GuardProbeNamespace.cs"] =
                "namespace Poly.DomainModeling.Compile;\ninternal sealed class GuardProbeNamespace { private DomainSession? _session; }\n",
            // Partial qualification through the enclosing Poly namespace (reviewer probes A, B, C).
            ["Poly/Interpretation/ProbeA.cs"] =
                "namespace Poly.Interpretation;\ninternal sealed class ProbeA { private DomainModeling.Compile.DomainSession? _session; }\n",
            ["Poly/Ast/ProbeB.cs"] =
                "namespace Poly.Ast;\ninternal sealed class ProbeB { private Analysis.AnalysisResult? _result; }\n",
            ["Poly/Analysis/ProbeC.cs"] =
                "namespace Poly.Analysis;\ninternal sealed class ProbeC { private string Value => $\"{Interpretation.CSharp.CSharpTypeSystem.Shared}\"; }\n",
        };
        var violations = ScanProject(monolith, probes);

        foreach (var probe in new[] {
            "Poly/Interpretation/GuardProbe.cs",
            "Poly/Ast/GuardProbeAst.cs",
            "Poly/Introspection/GuardProbeNode.cs",
            "Poly/Interpretation/GuardProbeUnion.cs",
            "Poly/Interpretation/GuardProbeClosed.cs",
            "Poly/Interpretation/GuardProbeNamespace.cs",
            "Poly/Interpretation/ProbeA.cs",
            "Poly/Ast/ProbeB.cs",
            "Poly/Analysis/ProbeC.cs",
        }) {
            await Assert.That(violations.ContainsKey(probe)).IsTrue()
                .Because($"{probe} reaches a higher module without a Poly.-qualified reference");
        }
        await Assert.That(violations.ContainsKey("Poly/DomainModeling/Compile/GuardProbeDecl.cs")).IsFalse()
            .Because("union/closed declarations in their own module are not parsed and are not violations");
    }

    [Test]
    public async Task Guard_ScansInterpolationHoles_AndIgnoresEscapedBraces() {
        var monolith = SolutionProjects().Single(project => project.Name == "Poly");
        const string reference = "Interpretation.CSharp.CSharpTypeSystem.Shared";
        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly/Analysis/GuardProbeFormat.cs"] =
                "namespace Poly.Analysis;\ninternal sealed class GuardProbeFormat { private string Value => $\"{" + reference + ":N2}\"; }\n",
            ["Poly/Analysis/GuardProbeVerbatim.cs"] =
                "namespace Poly.Analysis;\ninternal sealed class GuardProbeVerbatim { private string Value => $@\"{" + reference + "}\"; }\n",
            ["Poly/Analysis/GuardProbeAtDollar.cs"] =
                "namespace Poly.Analysis;\ninternal sealed class GuardProbeAtDollar { private string Value => @$\"{" + reference + "}\"; }\n",
            ["Poly/Analysis/GuardProbeRaw.cs"] =
                "namespace Poly.Analysis;\ninternal sealed class GuardProbeRaw { private string Value => $\"\"\"{" + reference + "}\"\"\"; }\n",
            ["Poly/Analysis/GuardProbeRaw2.cs"] =
                "namespace Poly.Analysis;\ninternal sealed class GuardProbeRaw2 { private string Value => $$\"\"\"{{" + reference + "}}\"\"\"; }\n",
            ["Poly/Analysis/GuardProbeNested.cs"] =
                "namespace Poly.Analysis;\ninternal sealed class GuardProbeNested { private string Value => $\"{$\"x{" + reference + "}\"}\"; }\n",
            ["Poly/Analysis/GuardProbeEscaped.cs"] =
                "namespace Poly.Analysis;\ninternal sealed class GuardProbeEscaped { private string Value => $\"{{" + reference + "}}\"; }\n",
            ["Poly/Analysis/GuardProbeStringified.cs"] =
                "namespace Poly.Analysis;\ninternal sealed class GuardProbeStringified { private const string Value = \"" + reference + "\"; }\n",
        };
        var violations = ScanProject(monolith, probes);

        foreach (var probe in new[] {
            "Poly/Analysis/GuardProbeFormat.cs",
            "Poly/Analysis/GuardProbeVerbatim.cs",
            "Poly/Analysis/GuardProbeAtDollar.cs",
            "Poly/Analysis/GuardProbeRaw.cs",
            "Poly/Analysis/GuardProbeRaw2.cs",
            "Poly/Analysis/GuardProbeNested.cs",
        }) {
            await Assert.That(violations.ContainsKey(probe)).IsTrue()
                .Because($"{probe} contains a rightward reference inside an interpolation hole");
        }
        await Assert.That(violations.ContainsKey("Poly/Analysis/GuardProbeEscaped.cs")).IsFalse()
            .Because("escaped {{...}} braces are literal text, not an interpolation hole");
        await Assert.That(violations.ContainsKey("Poly/Analysis/GuardProbeStringified.cs")).IsFalse()
            .Because("an ordinary string literal is stripped");
    }

    [Test]
    public async Task Guard_ScansDirectiveForms_AndIgnoresCommentsAndStrings() {
        var monolith = SolutionProjects().Single(project => project.Name == "Poly");
        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            // (vii) namespace-scoped using.
            ["Poly/Interpretation/GuardProbeScoped.cs"] =
                "namespace Poly.Interpretation {\n    using Poly.DomainModeling.Compile;\n    internal sealed class GuardProbeScoped { }\n}\n",
            // (vii) using static.
            ["Poly/Interpretation/GuardProbeStatic.cs"] =
                "using static Poly.DomainModeling.Ontology.Constraints.ConstraintMerge;\nnamespace Poly.Interpretation;\ninternal sealed class GuardProbeStatic { }\n",
            // (vii) alias using.
            ["Poly/Interpretation/GuardProbeAlias.cs"] =
                "using Hint = Poly.DomainModeling.Compile.DomainSession;\nnamespace Poly.Interpretation;\ninternal sealed class GuardProbeAlias { }\n",
            // A comment and a string literal name higher namespaces but are not references.
            ["Poly/Ast/GuardProbeText.cs"] =
                "namespace Poly.Ast;\ninternal sealed class GuardProbeText {\n    // using Poly.DomainModeling.Compile;\n    private const string Note = \"Poly.Interpretation.CSharp\";\n}\n",
        };
        var violations = ScanProject(monolith, probes);

        await Assert.That(violations.ContainsKey("Poly/Interpretation/GuardProbeScoped.cs")).IsTrue();
        await Assert.That(violations.ContainsKey("Poly/Interpretation/GuardProbeStatic.cs")).IsTrue();
        await Assert.That(violations.ContainsKey("Poly/Interpretation/GuardProbeAlias.cs")).IsTrue();
        await Assert.That(violations.ContainsKey("Poly/Ast/GuardProbeText.cs")).IsFalse()
            .Because("comments and string literals are stripped before the scan");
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

    private static readonly Regex GlobalUsingDirective = new(
        @"(?m)^\s*global\s+using\s+(?:static\s+)?(?:[A-Za-z_]\w*\s*=\s*)?(?:global::)?([A-Za-z_][\w.]*)",
        RegexOptions.Compiled);

    private static readonly Regex DeclaredNamespace = new(@"\bnamespace\s+([A-Za-z_][\w.]*)", RegexOptions.Compiled);

    private static readonly Regex NamespaceReferencePattern = new(@"\bPoly(?:\.[A-Za-z_][A-Za-z0-9_]*)+", RegexOptions.Compiled);

    private static readonly Regex PartialModuleRootPattern = new(
        @"(?<![\w.:@])(?<root>Ast|Analysis|Introspection|Interpretation|CSharp|DomainModeling|Runtime|Grammar|Mcp|Compile|DslCompiler|Packs)(?<rest>(?:\.[A-Za-z_]\w*)+)",
        RegexOptions.Compiled);

    private static readonly Regex TypeDeclarationPattern = new(
        @"\b(?:class|struct|interface|enum|union)\s+([A-Za-z_]\w*)|\brecord(?:\s+(?:class|struct))?\s+([A-Za-z_]\w*)",
        RegexOptions.Compiled);

    private static readonly Regex UsingAliasPattern = new(@"^\s*using\s+([A-Za-z_]\w*)\s*=", RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex UsingNamespacePattern = new(
        @"^\s*(?:global\s+)?using\s+(?!static\b)(?!\w+\s*=)([A-Za-z_][\w.]*)\s*;",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static Dictionary<string, SortedSet<string>> ScanAllSourceReferences() {
        var violations = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var project in SolutionProjects()) {
            if (project.Module == "Tests")
                continue;
            foreach (var (path, references) in ScanProject(project)) {
                if (!violations.TryGetValue(path, out var set))
                    violations[path] = set = new SortedSet<string>(StringComparer.Ordinal);
                set.UnionWith(references);
            }
        }
        return violations;
    }

    /// <summary>
    /// Lexical layer scan of one project (plus optional in-memory probes): explicit using
    /// directives, qualified Poly.* names, declared namespaces, global usings and csproj Using.
    /// </summary>
    private static Dictionary<string, SortedSet<string>> ScanProject(
        SolutionProject project,
        IReadOnlyDictionary<string, string>? extraSources = null,
        IReadOnlyList<string>? extraProjectUsings = null) {
        var violations = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in SourceFiles(project.Directory))
            sources[LogicalPath(file)] = File.ReadAllText(file);
        if (extraSources is not null) {
            foreach (var (logicalPath, text) in extraSources)
                sources[logicalPath] = text;
        }
        var projectModules = sources.Keys
            .Select(ModuleOfFile)
            .Where(module => module is not null)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var declarations = CollectDeclarations(project, sources);

        foreach (var (logicalPath, text) in sources) {
            var owner = ModuleOfFile(logicalPath);
            var code = StripCommentsAndStrings(text);
            var namespaceMatches = DeclaredNamespace.Matches(code);

            foreach (Match match in GlobalUsingDirective.Matches(code)) {
                var imported = match.Groups[1].Value;
                var target = TargetModule(imported);
                if (target is null)
                    continue;
                if (projectModules.Any(module => IsForbidden(module!, target)))
                    Record(logicalPath, $"global using {imported} -> {target}");
            }

            foreach (Match match in namespaceMatches) {
                var declared = match.Groups[1].Value;
                if (owner is null)
                    continue;
                if (declared == "Poly") {
                    Record(logicalPath, $"namespace Poly (root namespace used in a module file)");
                    continue;
                }
                var target = TargetModule(declared);
                if (target is null || !IsForbidden(owner, target))
                    continue;
                // Poly.Runtime's one namespace outlier (the Edge 7 namespace renamed in slice 3).
                if (owner == "Runtime" && declared == "Poly.DomainModeling.Runtime")
                    continue;
                Record(logicalPath, $"namespace {declared} -> {target}");
            }

            if (owner is null)
                continue;
            var withoutNamespaceLines = Regex.Replace(code, @"(?m)^\s*namespace\s+[\w.]+\s*[;{]", string.Empty);
            foreach (Match match in NamespaceReferencePattern.Matches(withoutNamespaceLines)) {
                var reference = match.Value;
                var target = TargetModule(reference);
                if (target is null || !IsForbidden(owner, target))
                    continue;
                Record(logicalPath, $"{reference} -> {target}");
            }

            ScanPartialQualifications(owner, logicalPath, code, namespaceMatches, declarations, Record);

            void Record(string path, string reference) {
                if (!violations.TryGetValue(path, out var set))
                    violations[path] = set = new SortedSet<string>(StringComparer.Ordinal);
                set.Add(reference);
            }
        }

        foreach (var usingElement in XDocument.Load(project.FullPath).Descendants("Using")) {
            var include = ((string?)usingElement.Attribute("Include"))?.Trim();
            if (!string.IsNullOrWhiteSpace(include))
                CheckProjectUsing(include);
        }
        if (extraProjectUsings is not null) {
            foreach (var include in extraProjectUsings)
                CheckProjectUsing(include);
        }
        return violations;

        void CheckProjectUsing(string include) {
            foreach (var part in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                var target = TargetModule(part);
                if (target is null || !projectModules.Any(module => IsForbidden(module!, target)))
                    continue;
                var csprojPath = LogicalPath(project.FullPath);
                if (!violations.TryGetValue(csprojPath, out var set))
                    violations[csprojPath] = set = new SortedSet<string>(StringComparer.Ordinal);
                set.Add($"<Using Include=\"{part}\"> -> {target}");
            }
        }
    }

    private sealed record Declarations(HashSet<string> Namespaces, Dictionary<string, HashSet<string>> Types);

    private static Declarations CollectDeclarations(
        SolutionProject project,
        IReadOnlyDictionary<string, string> ownSources) {
        var allProjects = SolutionProjects();
        var closure = ProjectClosure(project, allProjects);
        var files = new List<(string LogicalPath, string Text)>();
        foreach (var member in closure) {
            if (member.FullPath == project.FullPath) {
                foreach (var (logicalPath, text) in ownSources)
                    files.Add((logicalPath, text));
            } else {
                foreach (var file in SourceFiles(member.Directory))
                    files.Add((LogicalPath(file), File.ReadAllText(file)));
            }
        }
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        var types = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (_, text) in files) {
            var code = StripCommentsAndStrings(text);
            var events = new List<(int Position, bool IsNamespace, string Name)>();
            foreach (Match match in DeclaredNamespace.Matches(code))
                events.Add((match.Index, true, match.Groups[1].Value));
            foreach (Match match in TypeDeclarationPattern.Matches(code)) {
                var name = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                events.Add((match.Index, false, name));
            }
            events.Sort((left, right) => left.Position.CompareTo(right.Position));
            var currentNamespace = string.Empty;
            foreach (var (_, isNamespace, name) in events) {
                if (isNamespace) {
                    currentNamespace = name;
                    var prefix = string.Empty;
                    foreach (var segment in name.Split('.')) {
                        prefix = prefix.Length == 0 ? segment : prefix + "." + segment;
                        namespaces.Add(prefix);
                    }
                } else if (currentNamespace.Length > 0) {
                    if (!types.TryGetValue(currentNamespace, out var names))
                        types[currentNamespace] = names = new HashSet<string>(StringComparer.Ordinal);
                    names.Add(name);
                }
            }
        }
        return new Declarations(namespaces, types);
    }

    private static List<SolutionProject> ProjectClosure(SolutionProject project, IReadOnlyList<SolutionProject> all) {
        var byPath = all.ToDictionary(candidate => candidate.FullPath, StringComparer.OrdinalIgnoreCase);
        var result = new List<SolutionProject>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<SolutionProject>();
        pending.Enqueue(project);
        while (pending.Count > 0) {
            var current = pending.Dequeue();
            if (!seen.Add(current.FullPath))
                continue;
            result.Add(current);
            var directory = Path.GetDirectoryName(current.FullPath)!;
            foreach (var reference in XDocument.Load(current.FullPath).Descendants("ProjectReference")) {
                var include = (string?)reference.Attribute("Include");
                if (string.IsNullOrWhiteSpace(include))
                    continue;
                var targetPath = Path.GetFullPath(Path.Combine(directory, include.Replace('\\', Path.DirectorySeparatorChar)));
                if (byPath.TryGetValue(targetPath, out var target))
                    pending.Enqueue(target);
            }
        }
        return result;
    }

    private static void ScanPartialQualifications(
        string owner,
        string logicalPath,
        string code,
        MatchCollection namespaceMatches,
        Declarations declarations,
        Action<string, string> record) {
        var namespaceSpans = namespaceMatches
            .Cast<Match>()
            .Select(match => (Start: match.Groups[1].Index, End: match.Groups[1].Index + match.Groups[1].Length))
            .ToList();
        var nameofSpans = FindNameofSpans(code);
        var aliases = UsingAliasPattern.Matches(code).Cast<Match>()
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        var usingNamespaces = UsingNamespacePattern.Matches(code).Cast<Match>()
            .Select(match => match.Groups[1].Value)
            .ToList();

        foreach (Match match in PartialModuleRootPattern.Matches(code)) {
            var start = match.Index;
            if (namespaceSpans.Any(span => start >= span.Start && start < span.End))
                continue;
            if (nameofSpans.Any(span => start >= span.Start && start < span.End))
                continue;
            var root = match.Groups["root"].Value;
            if (aliases.Contains(root) || DeclaresName(code, root))
                continue;
            var currentNamespace = CurrentNamespaceAt(code, namespaceMatches, start);
            var resolved = ResolveNamespaceRoot(root, currentNamespace, usingNamespaces, declarations);
            if (resolved is null)
                continue;
            var chain = resolved + match.Groups["rest"].Value;
            var target = TargetModule(chain) ?? TargetModule(resolved);
            if (target is null || !IsForbidden(owner, target))
                continue;
            record(logicalPath, $"{root}{match.Groups["rest"].Value} -> {target}");
        }
    }

    private static string CurrentNamespaceAt(string code, MatchCollection namespaceMatches, int position) {
        var current = string.Empty;
        var currentStart = -1;
        foreach (Match match in namespaceMatches) {
            if (match.Index <= position && match.Index > currentStart) {
                currentStart = match.Index;
                current = match.Groups[1].Value;
            }
        }
        return current;
    }

    private static string? ResolveNamespaceRoot(
        string root,
        string currentNamespace,
        IReadOnlyList<string> usingNamespaces,
        Declarations declarations) {
        var scope = currentNamespace;
        while (true) {
            if (scope.Length > 0
                && declarations.Types.TryGetValue(scope, out var scopeTypes)
                && scopeTypes.Contains(root))
                return null;
            if (usingNamespaces.Any(ns => declarations.Types.TryGetValue(ns, out var importedTypes) && importedTypes.Contains(root)))
                return null;
            if (scope.Length > 0) {
                var candidate = scope + "." + root;
                if (declarations.Namespaces.Contains(candidate))
                    return candidate;
                var dot = scope.LastIndexOf('.');
                scope = dot < 0 ? string.Empty : scope[..dot];
                continue;
            }
            return declarations.Namespaces.Contains(root) ? root : null;
        }
    }

    private static bool DeclaresName(string code, string name) {
        var escaped = Regex.Escape(name);
        if (Regex.IsMatch(code, $@"\b(?:var|bool|byte|sbyte|short|ushort|int|uint|long|ulong|float|double|decimal|string|char|object|dynamic|nint|nuint)\s+@?{escaped}\b"))
            return true;
        if (Regex.IsMatch(code, $@"\b[A-Z][A-Za-z0-9_]*(?:\s*<[^;{{}}()=]*>)?\??\s+@?{escaped}\b"))
            return true;
        if (Regex.IsMatch(code, $@"\b@?{escaped}\s*(?:[+\-*/%&|^]?=(?!=)|\+\+|--)"))
            return true;
        return false;
    }

    private static List<(int Start, int End)> FindNameofSpans(string code) {
        var spans = new List<(int, int)>();
        foreach (Match match in Regex.Matches(code, @"\bnameof\s*\(")) {
            var depth = 1;
            var at = match.Index + match.Length;
            while (at < code.Length && depth > 0) {
                if (code[at] == '(') depth++;
                else if (code[at] == ')') depth--;
                at++;
            }
            spans.Add((match.Index, at));
        }
        return spans;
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

    /// <summary>
    /// Removes comments and non-interpolated string/char literals so only real code references
    /// remain. Code inside <c>{...}</c> interpolation holes of regular, verbatim and raw
    /// interpolated strings is preserved and scanned; escaped <c>{{</c>/<c>}}</c> stay literal.
    /// </summary>
    private static string StripCommentsAndStrings(string text) {
        var output = new StringBuilder(text.Length);
        var at = 0;
        ScanCode(text, ref at, output, stopAtCloseBrace: false, closeBraces: 1);
        return output.ToString();
    }

    private static void ScanCode(string text, ref int at, StringBuilder output, bool stopAtCloseBrace, int closeBraces) {
        var braceDepth = 0;
        while (at < text.Length) {
            var current = text[at];
            if (current == '/' && at + 1 < text.Length && text[at + 1] == '/') {
                while (at < text.Length && text[at] != '\n') at++;
                output.Append('\n');
                continue;
            }
            if (current == '/' && at + 1 < text.Length && text[at + 1] == '*') {
                at += 2;
                while (at + 1 < text.Length && !(text[at] == '*' && text[at + 1] == '/')) at++;
                at = Math.Min(text.Length, at + 2);
                output.Append(' ');
                continue;
            }
            if (TryReadString(text, ref at, output))
                continue;
            if (current == '\'') {
                at++;
                while (at < text.Length && text[at] != '\'') {
                    if (text[at] == '\\') at++;
                    at++;
                }
                if (at < text.Length) at++;
                output.Append("''");
                continue;
            }
            if (stopAtCloseBrace) {
                if (current == '{') {
                    braceDepth++;
                    output.Append(current);
                    at++;
                    continue;
                }
                if (current == '}' && braceDepth == 0) {
                    if (CountRun(text, at, '}') >= closeBraces) {
                        at += closeBraces;
                        return;
                    }
                    output.Append(current);
                    at++;
                    continue;
                }
                if (current == '}' && braceDepth > 0) {
                    braceDepth--;
                    output.Append(current);
                    at++;
                    continue;
                }
            }
            output.Append(current);
            at++;
        }
    }

    private static bool TryReadString(string text, ref int at, StringBuilder output) {
        var i = at;
        var dollars = 0;
        var verbatim = false;
        if (text[i] == '@') {
            verbatim = true;
            i++;
            while (i < text.Length && text[i] == '$') { dollars++; i++; }
        } else {
            while (i < text.Length && text[i] == '$') { dollars++; i++; }
            if (dollars > 0 && i < text.Length && text[i] == '@') { verbatim = true; i++; }
        }
        if (i >= text.Length || text[i] != '"')
            return false;

        var quoteStart = i;
        var quoteRun = 0;
        while (i < text.Length && text[i] == '"') { quoteRun++; i++; }
        if (!verbatim && quoteRun >= 3) {
            if (dollars == 0) {
                var delimiter = new string('"', quoteRun);
                var close = text.IndexOf(delimiter, i, StringComparison.Ordinal);
                at = close < 0 ? text.Length : close + quoteRun;
                output.Append("\"\"");
                return true;
            }
            at = i;
            ScanRawInterpolatedContent(text, ref at, output, quoteRun, dollars);
            return true;
        }

        at = quoteStart + 1;
        if (dollars > 0) {
            ScanInterpolatedContent(text, ref at, output, verbatim);
            return true;
        }
        if (verbatim)
            ScanVerbatimString(text, ref at);
        else
            ScanRegularString(text, ref at);
        output.Append("\"\"");
        return true;
    }

    private static void ScanRegularString(string text, ref int at) {
        while (at < text.Length) {
            if (text[at] == '\\') { at += 2; continue; }
            if (text[at] == '"') { at++; return; }
            if (text[at] == '\n') return;
            at++;
        }
    }

    private static void ScanVerbatimString(string text, ref int at) {
        while (at < text.Length) {
            if (text[at] == '"') {
                if (at + 1 < text.Length && text[at + 1] == '"') { at += 2; continue; }
                at++;
                return;
            }
            at++;
        }
    }

    private static void ScanInterpolatedContent(string text, ref int at, StringBuilder output, bool verbatim) {
        while (at < text.Length) {
            var current = text[at];
            if (current == '{') {
                if (at + 1 < text.Length && text[at + 1] == '{') { at += 2; continue; }
                at++;
                output.Append(' ');
                ScanCode(text, ref at, output, stopAtCloseBrace: true, closeBraces: 1);
                output.Append(' ');
                continue;
            }
            if (current == '}') {
                if (at + 1 < text.Length && text[at + 1] == '}') { at += 2; continue; }
                at++;
                continue;
            }
            if (!verbatim && current == '\\') { at += 2; continue; }
            if (verbatim && current == '"' && at + 1 < text.Length && text[at + 1] == '"') { at += 2; continue; }
            if (current == '"') { at++; return; }
            if (!verbatim && current == '\n') return;
            at++;
        }
    }

    private static void ScanRawInterpolatedContent(string text, ref int at, StringBuilder output, int quoteRun, int dollars) {
        while (at < text.Length) {
            if (text[at] == '"') {
                var run = CountRun(text, at, '"');
                if (run >= quoteRun) {
                    at += quoteRun;
                    return;
                }
                at += run;
                continue;
            }
            if (text[at] == '{') {
                var run = CountRun(text, at, '{');
                if (run == dollars) {
                    at += run;
                    output.Append(' ');
                    ScanCode(text, ref at, output, stopAtCloseBrace: true, closeBraces: dollars);
                    output.Append(' ');
                    continue;
                }
                at += run;
                continue;
            }
            at++;
        }
    }

    private static int CountRun(string text, int at, char value) {
        var length = 0;
        while (at + length < text.Length && text[at + length] == value) length++;
        return length;
    }

    private static string FindRepoRoot() {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Poly.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Poly.slnx not found above the test assembly.");
    }

}
