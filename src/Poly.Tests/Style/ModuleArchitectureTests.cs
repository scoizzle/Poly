using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

using Poly.Tests.TestHelpers;

using static Poly.Tests.TestHelpers.ProjectExecutables;

namespace Poly.Tests.Style;

/// <summary>
/// The module layering guard (module split plan, slice 1). A project or source file may
/// reference only the modules to its left in the target layering, with today's
/// wrong-way files allow-listed one by one with the slice that removes them.
///
/// Two levels because a project reference check alone cannot see every source edge:
/// <list type="bullet">
/// <item>every ProjectReference points leftward;</item>
/// <item>every explicit <c>using</c>/<c>using static</c>/<c>using Alias =</c> directive,
/// namespace declaration, qualified <c>Poly.*</c> reference and partially qualified module-root
/// chain (<c>Root.X</c>, resolved through the enclosing <c>Poly</c> namespace) points leftward;
/// the allow-list must match the scan exactly, so an entry that is gone fails and must be deleted
/// with its removing slice;</item>
/// <item>no <c>global using</c> in a source file or <c>&lt;Using&gt;</c> item in a project file
/// imports a namespace from a module above the lowest module compiled in that assembly;</item>
/// <item>no module file uses the root <c>namespace Poly;</c> to reach sibling or higher modules
/// without a <c>Poly.</c> reference;</item>
/// <item>an InternalsVisibleTo grant points only to tests or to a module to the left;</item>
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

    /// <summary>Explicit allowed module edges; a module key may reference only its listed targets (self included).</summary>
    private static readonly Dictionary<string, HashSet<string>> AllowedEdges = BuildAllowedEdges();

    private static Dictionary<string, HashSet<string>> BuildAllowedEdges() {
        string[] core = ["Grammar", "Introspection", "AbstractSyntax", "Interpretation", "DomainModeling"];
        string[] extensions = [
            "CSharp", "Dsl", "Storage", "Storage.Sqlite", "Storage.SqlServer", "Storage.MySql",
            "TestGeneration", "Product", "Http", "Posix", "Ingestion", "PlSql",
        ];
        static HashSet<string> Edges(params string[] targets) => new(targets, StringComparer.Ordinal);
        HashSet<string> AllBelow(params string[] extra) => Edges([.. core, .. extensions, .. extra]);

        return new Dictionary<string, HashSet<string>>(StringComparer.Ordinal) {
            ["Grammar"] = Edges("Grammar"),
            ["Introspection"] = Edges("Introspection"),
            ["AbstractSyntax"] = Edges("Introspection", "AbstractSyntax"),
            ["Interpretation"] = Edges("Introspection", "AbstractSyntax", "Interpretation"),
            ["DomainModeling"] = Edges("Introspection", "AbstractSyntax", "Interpretation", "DomainModeling"),
            // Reserved verification row (not built): independently checks proposed rules and returns
            // typed verified/unverified evidence; promotion writes only through DomainModeling.Evolution.
            ["Verification"] = Edges("Grammar", "Introspection", "AbstractSyntax", "Interpretation", "DomainModeling", "Verification"),
            ["CSharp"] = Edges("DomainModeling", "Grammar", "Interpretation", "Introspection", "AbstractSyntax", "CSharp"),
            ["Dsl"] = Edges("DomainModeling", "Grammar", "Introspection", "AbstractSyntax", "Dsl"),
            ["Storage"] = Edges("DomainModeling", "Interpretation", "Introspection", "AbstractSyntax", "Storage"),
            ["Storage.Sqlite"] = Edges("DomainModeling", "Storage", "Storage.Sqlite"),
            ["Storage.SqlServer"] = Edges("DomainModeling", "Storage", "Storage.SqlServer"),
            ["Storage.MySql"] = Edges("DomainModeling", "Storage", "Storage.MySql"),
            ["TestGeneration"] = Edges("DomainModeling", "CSharp", "AbstractSyntax", "TestGeneration"),
            ["Product"] = Edges(
                "DomainModeling", "CSharp", "Storage", "Storage.Sqlite", "Storage.SqlServer", "Http", "Posix",
                "TestGeneration", "Interpretation", "Introspection", "AbstractSyntax", "Product"),
            ["Http"] = Edges("DomainModeling", "AbstractSyntax", "Http"),
            ["Posix"] = Edges("DomainModeling", "Posix"),
            // The language-neutral contracts every source front end plugs behind: no language, storage or host module.
            ["Ingestion"] = Edges("Introspection", "AbstractSyntax", "Interpretation", "Ingestion"),
            // The one module that may use the C# compiler; only a composition root or a test reaches it.
            ["CSharp.Roslyn"] = Edges("Introspection", "AbstractSyntax", "Interpretation", "CSharp", "Ingestion", "CSharp.Roslyn"),
            // The PL/SQL front end: Oracle's types and conversions, and the reader over the grammar engine and the ledger contracts.
            ["PlSql"] = Edges("Grammar", "Introspection", "AbstractSyntax", "Interpretation", "Ingestion", "PlSql"),
            // The x86_64 front end: ELF/image reading and Iced behind an internal adapter; only the root host and tests reference it.
            ["X86_64"] = Edges("Introspection", "AbstractSyntax", "Interpretation", "Ingestion", "X86_64"),
            ["Compile"] = AllBelow("Verification", "Compile"),
            ["Mcp"] = AllBelow("Verification", "Compile", "Mcp"),
            ["Root"] = AllBelow("CSharp.Roslyn", "X86_64", "Verification", "Compile", "Mcp", "Root"),
            ["Benchmarks"] = AllBelow("Verification", "Compile", "Mcp", "Root", "Benchmarks"),
            ["Demo"] = AllBelow("Verification", "Compile", "Mcp", "Root", "Demo"),
            ["Tests"] = AllBelow("CSharp.Roslyn", "X86_64", "Verification", "Compile", "Mcp", "Root", "Benchmarks", "Demo", "Tests"),
        };
    }

    private static readonly HashSet<string> TestProjects = new(StringComparer.Ordinal) {
        "Poly.Tests",
        "Poly.IntegrationTests",
    };

    /// <summary>Today's wrong-way source files; each names the slice that removes it.</summary>
    private static readonly Dictionary<string, string> WrongWayAllowList = new(StringComparer.Ordinal) {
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
            if (project.Name == "Poly.Runtime") {
                offenders.Add($"{project.RelativePath}: Poly.Runtime is deleted");
                continue;
            }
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
                if (target.Name == "Poly.Runtime") {
                    offenders.Add($"{project.RelativePath} -> {target.RelativePath}: Poly.Runtime is deleted");
                    continue;
                }
                if (ExecutableHostViolation(project, target, IsExecutableProject(target.FullPath)) is { } executableViolation) {
                    offenders.Add(executableViolation);
                    continue;
                }
                if (ProjectReferenceModuleViolation(project, target) is { } moduleViolation)
                    offenders.Add(moduleViolation);
            }
        }

        await Assert.That(string.Join("\n", offenders)).IsEmpty();
    }

    private static string? ProjectReferenceModuleViolation(SolutionProject source, SolutionProject target) =>
        IsForbidden(source.Module, target.Module)
            ? $"{source.RelativePath} -> {target.RelativePath}: references a forbidden module"
            : null;

    private static readonly HashSet<string> ClrRuntimeTypes = new(StringComparer.Ordinal) {
        "ActionScope", "ActionScopeToken", "AsyncDomainResult",
        "DomainFailure", "DomainFailureKind", "DomainFailureStatus", "DomainResult",
        "IActionScoped", "IDomainResult", "InMemoryStoragePort", "IPolicyEvaluator",
        "IStorageJournal", "IStoragePort", "IVersioned", "KeyCodec", "PolicyRequest", "Principal",
    };

    private static readonly Regex RuntimeTypeofPattern = new(
        @"\btypeof\s*\(\s*(?:Poly\.Runtime\.)?([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled);

    private static readonly Regex RuntimeToPattern = new(
        @"\.To\s*<\s*(?:Poly\.Runtime\.)?([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled);

    private static readonly Regex RuntimeRegistryLookupPattern = new(
        @"\b(?:GetTypeDefinition|ByQualifiedName|Lookup|Resolve|TypeIn)\s*(?:<[^>]*>)?\s*\(\s*""Poly\.Runtime\.",
        RegexOptions.Compiled);

    private static readonly Regex RuntimeGetTypeLookupPattern = new(
        @"\.GetType\s*\(\s*""Poly\.Runtime\.", RegexOptions.Compiled);

    private static List<string> RuntimeReferenceOffenders(string logical, string text) {
        var offenders = new List<string>();
        var code = CSharpSourceScanner.StripCommentsAndStrings(text);
        var commentsRemoved = CSharpSourceScanner.StripCommentsPreservingStrings(text);
        foreach (Match match in RuntimeTypeofPattern.Matches(code)) {
            if (ClrRuntimeTypes.Contains(match.Groups[1].Value))
                offenders.Add($"{logical}: {match.Value}");
        }
        foreach (Match match in RuntimeToPattern.Matches(code)) {
            if (ClrRuntimeTypes.Contains(match.Groups[1].Value))
                offenders.Add($"{logical}: {match.Value}");
        }
        if (RuntimeRegistryLookupPattern.IsMatch(commentsRemoved))
            offenders.Add($"{logical}: Poly.Runtime registry string lookup");
        if (RuntimeGetTypeLookupPattern.IsMatch(commentsRemoved))
            offenders.Add($"{logical}: Poly.Runtime GetType lookup");
        return offenders;
    }

    [Test]
    public async Task Guard_RuntimeReferencePatterns_CatchEachShapeAndIgnoreComments() {
        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["typeof-qualified"] = "class P { object M() => typeof(Poly.Runtime.DomainResult); }",
            ["typeof-bare"] = "class P { object M() => typeof(DomainResult); }",
            ["to-generic"] = "class P { object M() => TypeReference.To<Poly.Runtime.ActionScope>(); }",
            ["registry-string"] = "class P { object? M() => registry.GetTypeDefinition(\"Poly.Runtime.DomainResult\"); }",
            ["type-gettype"] = "class P { object? M() => Type.GetType(\"Poly.Runtime.DomainResult\"); }",
            ["assembly-gettype"] = "class P { object? M() => typeof(P).Assembly.GetType(\"Poly.Runtime.ActionScope\"); }",
        };
        foreach (var (name, source) in probes) {
            var caught = RuntimeReferenceOffenders(name, source);
            await Assert.That(caught.Count).IsGreaterThan(0).Because(name);
        }
        const string commentsOnly = """
            // typeof(Poly.Runtime.DomainResult) and TypeReference.To<DomainResult>()
            /* Type.GetType("Poly.Runtime.ActionScope")
               registry.GetTypeDefinition("Poly.Runtime.DomainResult") */
            class P { }
            """;
        await Assert.That(RuntimeReferenceOffenders("comments", commentsOnly)).IsEmpty();
    }

    [Test]
    public async Task Guard_NonTestProjectsUseNoClrPolyRuntimeType() {
        var offenders = new List<string>();
        foreach (var project in SolutionProjects().Where(project => project.Module != "Tests")) {
            foreach (var file in SourceFiles(project.Directory)) {
                var text = await File.ReadAllTextAsync(file);
                offenders.AddRange(RuntimeReferenceOffenders(LogicalPath(file), text));
            }
        }
        await Assert.That(string.Join("\n", offenders)).IsEmpty()
            .Because("every consumer binds RuntimeSupport Syntax or refers to poly types by generated name strings only");
    }

    [Test]
    public async Task Guard_RejectsReintroducedPolyRuntimeProjectOrReference() {
        var offenders = new List<string>();
        // Ignored bin/obj left behind by an earlier build are not a reintroduction.
        var runtimeDirectory = Path.Combine(Repo, "src", "Poly.Runtime");
        if (Directory.Exists(runtimeDirectory)
            && Directory.EnumerateFiles(runtimeDirectory, "*", SearchOption.AllDirectories).Any(file => !IsBuildOutput(file)))
            offenders.Add("src" + "/Poly.Runtime exists");
        foreach (var project in SolutionProjects().Where(project => project.Name == "Poly.Runtime"))
            offenders.Add($"{project.RelativePath}: Poly.Runtime is in Poly.slnx");
        var projectFiles = Directory.EnumerateFiles(Repo, "*.csproj", SearchOption.AllDirectories)
            .Where(file => !IsBuildOutput(file))
            .OrderBy(file => file, StringComparer.Ordinal);
        foreach (var file in projectFiles) {
            var relative = Path.GetRelativePath(Repo, file).Replace('\\', '/');
            if (string.Equals(Path.GetFileNameWithoutExtension(file), "Poly.Runtime", StringComparison.Ordinal))
                offenders.Add($"{relative}: Poly.Runtime project exists");
            foreach (var reference in XDocument.Load(file).Descendants("ProjectReference")) {
                var include = (string?)reference.Attribute("Include");
                if (include?.Contains("Poly.Runtime", StringComparison.Ordinal) == true)
                    offenders.Add($"{relative}: references Poly.Runtime");
            }
        }
        await Assert.That(AllowedEdges.ContainsKey("Runtime")).IsFalse();
        await Assert.That(string.Join("\n", offenders)).IsEmpty()
            .Because("Poly.Runtime is deleted; no project or reference may reintroduce it");
    }

    [Test]
    public async Task Guard_RejectsNonTestReferencesToExecutableHosts() {
        var demo = SolutionProjects().Single(project => project.Name == "Poly.Demo.Shared");
        var demoWeb = SolutionProjects().Single(project => project.Name == "Poly.Demo.Web");
        var restApi = SolutionProjects().Single(project => project.Name == "Poly.RestApi");
        var root = SolutionProjects().Single(project => project.Name == "Poly");
        var tests = SolutionProjects().Single(project => project.Name == "Poly.Tests");

        await Assert.That(IsExecutableProject(root.FullPath)).IsTrue();
        await Assert.That(IsExecutableProject(demo.FullPath)).IsFalse();
        await Assert.That(IsExecutableProject(restApi.FullPath)).IsTrue()
            .Because("Microsoft.NET.Sdk.Web defaults OutputType to Exe without an explicit OutputType element");
        await Assert.That(IsExecutableProject(demoWeb.FullPath)).IsTrue()
            .Because("Microsoft.NET.Sdk.Web defaults OutputType to Exe without an explicit OutputType element");
        await Assert.That(ExecutableHostViolation(demo, root, targetIsExecutable: true)).IsNotNull()
            .Because("a demo or library project may not reference the executable host");
        await Assert.That(ExecutableHostViolation(demo, root, targetIsExecutable: false)).IsNull();
        await Assert.That(ExecutableHostViolation(demo, restApi, IsExecutableProject(restApi.FullPath))).IsNotNull()
            .Because("a non-test project may not reference the web executable host");
        await Assert.That(ExecutableHostViolation(demo, demoWeb, IsExecutableProject(demoWeb.FullPath))).IsNotNull()
            .Because("a non-test project may not reference the web executable host");
        await Assert.That(ExecutableHostViolation(tests, root, targetIsExecutable: true)).IsNull()
            .Because("test projects may reference the executable host they test");

        var offenders = SolutionProjects()
            .Where(project => project.Module != "Tests")
            .SelectMany(project => {
                var directory = Path.GetDirectoryName(project.FullPath)!;
                return XDocument.Load(project.FullPath).Descendants("ProjectReference")
                    .Select(reference => (string?)reference.Attribute("Include"))
                    .Where(include => !string.IsNullOrWhiteSpace(include))
                    .Select(include => Path.GetFullPath(Path.Combine(directory, include!.Replace('\\', Path.DirectorySeparatorChar))))
                    .Select(targetPath => SolutionProjects().FirstOrDefault(candidate =>
                        string.Equals(candidate.FullPath, targetPath, StringComparison.OrdinalIgnoreCase)))
                    .Where(target => target is not null)
                    .Select(target => ExecutableHostViolation(project, target!, IsExecutableProject(target!.FullPath)))
                    .Where(message => message is not null)
                    .Select(message => message!);
            })
            .ToList();
        await Assert.That(string.Join("\n", offenders)).IsEmpty();
    }

    private static string? ExecutableHostViolation(
        SolutionProject source, SolutionProject target, bool targetIsExecutable) =>
        source.Module != "Tests" && targetIsExecutable
            ? $"{source.RelativePath} -> {target.RelativePath}: a non-test project cannot reference executable host '{target.Name}'"
            : null;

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
        var domainModeling = SolutionProjects().Single(project => project.Name == "Poly.DomainModeling");
        var sourceProbes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly.DomainModeling/LowerGlobalProbe.cs"] = "global using Poly.AbstractSyntax;\n",
            ["Poly.DomainModeling/GlobalProbe.cs"] = "global using Poly.Extensions.TestGeneration;\n",
            ["Poly.AbstractSyntax/Analysis/TestGenerationProbe.cs"] = "using Poly.Extensions.TestGeneration;\n",
        };
        var sourceViolations = ScanProject(domainModeling, sourceProbes);
        await Assert.That(sourceViolations.ContainsKey("Poly.DomainModeling/LowerGlobalProbe.cs")).IsFalse()
            .Because("Poly.AbstractSyntax is to the left of DomainModeling, its lowest compiled module");
        await Assert.That(sourceViolations.ContainsKey("Poly.DomainModeling/GlobalProbe.cs")).IsTrue()
            .Because("a global using of Poly.Extensions.TestGeneration in DomainModeling is above its lowest compiled module");
        await Assert.That(sourceViolations.ContainsKey("Poly.AbstractSyntax/Analysis/TestGenerationProbe.cs")).IsTrue()
            .Because("Poly.Extensions.TestGeneration is a rightward extension module and is mapped to its rank");

        var projectViolations = ScanProject(domainModeling, extraProjectUsings: ["Poly.Extensions.TestGeneration"]);
        await Assert.That(projectViolations.ContainsKey("Poly.DomainModeling/Poly.DomainModeling.csproj")).IsTrue()
            .Because("a .csproj <Using Include=\"Poly.Extensions.TestGeneration\"> in DomainModeling is upward");
    }

    [Test]
    public async Task Guard_RejectsUnqualifiedReferencesFromHigherModules() {
        var domainModeling = SolutionProjects().Single(project => project.Name == "Poly.DomainModeling");
        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            // Higher-module declarations the probes would resolve unqualified.
            ["Poly.DomainModeling/Compile/GuardProbeDecl.cs"] =
                "namespace Poly.DomainModeling.Compile;\npublic union ProbeOutcome { int A; string B; }\ninternal closed record ProbeBase(string Name);\n",
            // (ii) Interpretation -> unqualified DomainSession (enabled by the explicit import).
            ["Poly.Interpretation/GuardProbe.cs"] =
                "using Poly.DomainModeling.Compile;\nnamespace Poly.Interpretation;\ninternal sealed class GuardProbe { private DomainSession? _session; }\n",
            // (iii) Ast -> unqualified AnalysisResult through the analysis namespace.
            ["Poly.AbstractSyntax/GuardProbeAst.cs"] =
                "using Poly.AbstractSyntax.Analysis;\nnamespace Poly.AbstractSyntax;\ninternal sealed class GuardProbeAst { private AnalysisResult? _result; }\n",
            // (iv) Introspection -> Node via global using Poly.AbstractSyntax.
            ["Poly.Introspection/GuardProbeNode.cs"] =
                "global using Poly.AbstractSyntax;\nnamespace Poly.Introspection;\ninternal static class GuardProbeNode { private static Node? n; }\n",
            // (v) Interpretation -> a union type in a higher module.
            ["Poly.Interpretation/GuardProbeUnion.cs"] =
                "using Poly.DomainModeling.Compile;\nnamespace Poly.Interpretation;\ninternal sealed class GuardProbeUnion { private ProbeOutcome? _outcome; }\n",
            // (vi) Interpretation -> a closed record in a higher module.
            ["Poly.Interpretation/GuardProbeClosed.cs"] =
                "using Poly.DomainModeling.Compile;\nnamespace Poly.Interpretation;\ninternal sealed class GuardProbeClosed { private ProbeBase? _base; }\n",
            // The namespace-declaration loophole: a lower-module file declaring the higher namespace.
            ["Poly.Interpretation/GuardProbeNamespace.cs"] =
                "namespace Poly.DomainModeling.Compile;\ninternal sealed class GuardProbeNamespace { private DomainSession? _session; }\n",
            // Partial qualification through the enclosing Poly namespace (reviewer probes A, B, C).
            ["Poly.Interpretation/ProbeA.cs"] =
                "namespace Poly.Interpretation;\ninternal sealed class ProbeA { private DomainModeling.Compile.DomainSession? _session; }\n",
            ["Poly.AbstractSyntax/ProbeB.cs"] =
                "namespace Poly.AbstractSyntax;\ninternal sealed class ProbeB { private Analysis.AnalysisResult? _result; }\n",
            ["Poly.AbstractSyntax/Analysis/ProbeC.cs"] =
                "namespace Poly.AbstractSyntax.Analysis;\ninternal sealed class ProbeC { private string Value => $\"{Interpretation.CSharp.CSharpTypeSystem.Shared}\"; }\n",
            // A same-named property, local or anonymous-type field must not disable the chain check (probes D, E, F).
            ["Poly.AbstractSyntax/ProbeD.cs"] =
                "namespace Poly.AbstractSyntax;\ninternal sealed class ProbeD { internal Analysis.AnalysisResult? Analysis { get; init; } }\n",
            ["Poly.Introspection/ProbeE.cs"] =
                "namespace Poly.Introspection;\ninternal sealed class ProbeE { internal AbstractSyntax.Node? AbstractSyntax { get; init; } }\n",
            ["Poly.Interpretation/ProbeF.cs"] =
                "namespace Poly.Interpretation;\ninternal sealed class ProbeF { private DomainModeling.Compile.DomainSession? S { get; init; } private object Anonymous => new { DomainModeling = S }; }\n",
            ["Poly.Interpretation/ProbeG.cs"] =
                "namespace Poly.Interpretation;\ninternal sealed class ProbeG { internal const string N = nameof(DomainModeling.Compile.DomainSession); }\n",
        };
        var violations = ScanProject(domainModeling, probes);

        foreach (var probe in new[] {
            "Poly.Interpretation/GuardProbe.cs",
            "Poly.AbstractSyntax/GuardProbeAst.cs",
            "Poly.Introspection/GuardProbeNode.cs",
            "Poly.Interpretation/GuardProbeUnion.cs",
            "Poly.Interpretation/GuardProbeClosed.cs",
            "Poly.Interpretation/GuardProbeNamespace.cs",
            "Poly.Interpretation/ProbeA.cs",
            "Poly.AbstractSyntax/ProbeB.cs",
            "Poly.AbstractSyntax/Analysis/ProbeC.cs",
            "Poly.AbstractSyntax/ProbeD.cs",
            "Poly.Introspection/ProbeE.cs",
            "Poly.Interpretation/ProbeF.cs",
            "Poly.Interpretation/ProbeG.cs",
        }) {
            await Assert.That(violations.ContainsKey(probe)).IsTrue()
                .Because($"{probe} reaches a higher module without a Poly.-qualified reference");
        }
        await Assert.That(violations.ContainsKey("Poly.DomainModeling/Compile/GuardProbeDecl.cs")).IsFalse()
            .Because("union/closed declarations in their own module are not parsed and are not violations");
    }

    [Test]
    public async Task Guard_RejectsDomainModelingReferencingDsl() {
        var domainModeling = SolutionProjects().Single(project => project.Name == "Poly.DomainModeling");
        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            // (i) explicit using of the DSL front end in a DomainModeling file.
            ["Poly.DomainModeling/GuardDslUsingProbe.cs"] =
                "using Poly.Extensions.Dsl;\nnamespace Poly.DomainModeling;\ninternal sealed class GuardDslUsingProbe { private DslToken? _token; }\n",
            // (ii) fully qualified reference to the DSL front end.
            ["Poly.DomainModeling/GuardDslQualifiedProbe.cs"] =
                "namespace Poly.DomainModeling;\ninternal sealed class GuardDslQualifiedProbe { private Poly.Extensions.Dsl.DslSyntaxTree? _tree; }\n",
        };
        var violations = ScanProject(domainModeling, probes);
        await Assert.That(violations.ContainsKey("Poly.DomainModeling/GuardDslUsingProbe.cs")).IsTrue()
            .Because("DomainModeling never references Poly.Extensions.Dsl; the DSL front end is an extension above it");
        await Assert.That(violations.ContainsKey("Poly.DomainModeling/GuardDslQualifiedProbe.cs")).IsTrue()
            .Because("a fully qualified Poly.Extensions.Dsl reference from DomainModeling is upward too");

        var projectViolations = ScanProject(domainModeling, extraProjectUsings: ["Poly.Extensions.Dsl"]);
        await Assert.That(projectViolations.ContainsKey("Poly.DomainModeling/Poly.DomainModeling.csproj")).IsTrue()
            .Because("a project-wide <Using Include=\"Poly.Extensions.Dsl\"> is upward from DomainModeling");
    }

    [Test]
    public async Task Guard_ReservesVerificationRowWithoutCreatingAProject() {
        await Assert.That(SolutionProjects().Any(project => project.Name == "Poly.Verification")).IsFalse()
            .Because("Poly.Verification is a reserved placement row, not a built project");
        await Assert.That(AllowedEdges.ContainsKey("Verification")).IsTrue();
        await Assert.That(IsForbidden("DomainModeling", "Verification")).IsTrue();
        await Assert.That(IsForbidden("Interpretation", "Verification")).IsTrue();
        await Assert.That(IsForbidden("Compile", "Verification")).IsFalse();
        await Assert.That(IsForbidden("Mcp", "Verification")).IsFalse();
        await Assert.That(IsForbidden("Root", "Verification")).IsFalse();
        await Assert.That(IsForbidden("Benchmarks", "Verification")).IsFalse();
        await Assert.That(IsForbidden("Demo", "Verification")).IsFalse();

        var lower = SolutionProjects().Single(project => project.Name == "Poly.DomainModeling");
        var lowerProbes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly.DomainModeling/GuardVerificationProbe.cs"] =
                "using Poly.Verification;\nnamespace Poly.DomainModeling;\ninternal sealed class GuardVerificationProbe { private object? _check; }\n",
        };
        var lowerViolations = ScanProject(lower, lowerProbes);
        await Assert.That(lowerViolations.ContainsKey("Poly.DomainModeling/GuardVerificationProbe.cs")).IsTrue()
            .Because("DomainModeling cannot reference the reserved higher verification module");

        var host = SolutionProjects().Single(project => project.Name == "Poly.Compilation");
        var hostProbes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly.Compilation/GuardVerificationProbe.cs"] =
                "using Poly.Verification;\nnamespace Poly.Compilation;\ninternal sealed class GuardVerificationProbe { private object? _check; }\n",
        };
        var hostViolations = ScanProject(host, hostProbes);
        await Assert.That(hostViolations.ContainsKey("Poly.Compilation/GuardVerificationProbe.cs")).IsFalse()
            .Because("hosts sit above the reserved verification row and may reference it later");
    }

    [Test]
    public async Task Guard_AllowedEdges_ExplicitTableAcceptsAndRejectsEdges() {
        (string Owner, string Target)[] denied = [
            ("Dsl", "Storage"), ("CSharp", "Dsl"), ("Storage", "Storage.Sqlite"),
        ];
        foreach (var (owner, target) in denied)
            await Assert.That(IsForbidden(owner, target)).IsTrue().Because($"{owner} -> {target} is forbidden");

        (string Owner, string Target)[] allowed = [
            ("Dsl", "DomainModeling"), ("Storage.Sqlite", "Storage"), ("Http", "AbstractSyntax"),
        ];
        foreach (var (owner, target) in allowed)
            await Assert.That(IsForbidden(owner, target)).IsFalse().Because($"{owner} -> {target} is allowed");

        foreach (var module in AllowedEdges.Keys)
            await Assert.That(IsForbidden(module, module)).IsFalse().Because($"{module} -> {module} is a self reference");
        _ = Assert.Throws<InvalidOperationException>(() => IsForbidden("Unknown", "Grammar"));
        _ = Assert.Throws<InvalidOperationException>(() => IsForbidden("Grammar", "Unknown"));

        var dsl = new SolutionProject("Poly.Extensions.Dsl", "src/Poly.Extensions.Dsl/Poly.Extensions.Dsl.csproj", "", "", "Dsl");
        var storage = new SolutionProject("Poly.Extensions.Storage", "src/Poly.Extensions.Storage/Poly.Extensions.Storage.csproj", "", "", "Storage");
        var domainModeling = new SolutionProject("Poly.DomainModeling", "src/Poly.DomainModeling/Poly.DomainModeling.csproj", "", "", "DomainModeling");
        await Assert.That(ProjectReferenceModuleViolation(dsl, storage)).IsNotNull()
            .Because("a forbidden sibling project reference is an offender");
        await Assert.That(ProjectReferenceModuleViolation(dsl, domainModeling)).IsNull();
        await Assert.That(InternalsVisibleToModuleViolation("Poly.Extensions.Dsl", "Dsl", "Poly.Extensions.Storage", "Storage")).IsNotNull()
            .Because("a forbidden sibling InternalsVisibleTo grant is an offender");
        await Assert.That(InternalsVisibleToModuleViolation("Poly.Extensions.Dsl", "Dsl", "Poly.DomainModeling", "DomainModeling")).IsNull();

        await Assert.That(ProjectModule("Poly.Extensions.Storage.Sqlite")).IsEqualTo("Storage.Sqlite");
        await Assert.That(ProjectModule("Poly.Extensions.Storage.SqlServer")).IsEqualTo("Storage.SqlServer");
        await Assert.That(ProjectModule("Poly.Extensions.Storage.MySql")).IsEqualTo("Storage.MySql");
        await Assert.That(ModuleOfFile("Poly.Extensions.Storage.Sqlite/SqlitePack.cs")).IsEqualTo("Storage.Sqlite");
        await Assert.That(ModuleOfFile("Poly.Extensions.Storage.SqlServer/SqlServerPack.cs")).IsEqualTo("Storage.SqlServer");
        await Assert.That(ModuleOfFile("Poly.Extensions.Storage.MySql/MySqlPack.cs")).IsEqualTo("Storage.MySql");
        await Assert.That(ModuleOfFile("Poly.Extensions.Storage/StorageModel.cs")).IsEqualTo("Storage");
        await Assert.That(TargetModule("Poly.Extensions.Storage.Sqlite")).IsEqualTo("Storage.Sqlite");
        await Assert.That(TargetModule("Poly.Extensions.Storage.SqlServer")).IsEqualTo("Storage.SqlServer");
        await Assert.That(TargetModule("Poly.Extensions.Storage.MySql")).IsEqualTo("Storage.MySql");
        await Assert.That(TargetModule("Poly.Extensions.Storage")).IsEqualTo("Storage");
    }

    [Test]
    public async Task Guard_RejectsAstNamespacesReferencingAnalysis() {
        var syntax = SolutionProjects().Single(project => project.Name == "Poly.AbstractSyntax");
        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly.AbstractSyntax/UsingProbe.cs"] =
                "using Poly.AbstractSyntax.Analysis;\nnamespace Poly.AbstractSyntax;\ninternal sealed class UsingProbe { private AnalysisResult? _result; }\n",
            ["Poly.AbstractSyntax/Nodes/QualifiedProbe.cs"] =
                "namespace Poly.AbstractSyntax.Nodes;\ninternal sealed class QualifiedProbe { private Poly.AbstractSyntax.Analysis.AnalysisResult? _result; }\n",
            ["Poly.AbstractSyntax/Nodes/PartialProbe.cs"] =
                "namespace Poly.AbstractSyntax.Nodes;\ninternal sealed class PartialProbe { private Analysis.AnalysisResult? _result; }\n",
            ["Poly.AbstractSyntax/GlobalProbe.cs"] =
                "global using Poly.AbstractSyntax.Analysis;\n",
            ["Poly.AbstractSyntax/Analysis/AllowedProbe.cs"] =
                "using Poly.AbstractSyntax;\nusing Poly.AbstractSyntax.Nodes;\nnamespace Poly.AbstractSyntax.Analysis;\ninternal sealed class AllowedProbe { private Node? _node; }\n",
        };
        var violations = ScanProject(syntax, probes);

        foreach (var probe in new[] {
            "Poly.AbstractSyntax/UsingProbe.cs",
            "Poly.AbstractSyntax/Nodes/QualifiedProbe.cs",
            "Poly.AbstractSyntax/Nodes/PartialProbe.cs",
            "Poly.AbstractSyntax/GlobalProbe.cs",
        }) {
            await Assert.That(violations.ContainsKey(probe)).IsTrue()
                .Because($"{probe}: AST namespaces never reference Poly.AbstractSyntax.Analysis");
        }
        await Assert.That(violations.ContainsKey("Poly.AbstractSyntax/Analysis/AllowedProbe.cs")).IsFalse()
            .Because("analysis depends on AST; the reverse is forbidden");

        var projectViolations = ScanProject(syntax, extraProjectUsings: ["Poly.AbstractSyntax.Analysis"]);
        await Assert.That(projectViolations.ContainsKey("Poly.AbstractSyntax/Poly.AbstractSyntax.csproj")).IsTrue()
            .Because("a project-wide <Using Include=\"Poly.AbstractSyntax.Analysis\"> would reach AST namespaces");
    }

    [Test]
    public async Task Guard_RejectsAbstractSyntaxReferencingHigherModules() {
        var syntax = SolutionProjects().Single(project => project.Name == "Poly.AbstractSyntax");
        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly.AbstractSyntax/HigherProbe.cs"] =
                "using Poly.Extensions.CSharp;\nnamespace Poly.AbstractSyntax;\ninternal sealed class HigherProbe { private CSharpWriter? _writer; }\n",
            ["Poly.AbstractSyntax/Analysis/HigherAnalysisProbe.cs"] =
                "using Poly.Interpretation;\nnamespace Poly.AbstractSyntax.Analysis;\ninternal sealed class HigherAnalysisProbe { private Interpreter? _interpreter; }\n",
        };
        var violations = ScanProject(syntax, probes);

        await Assert.That(violations.ContainsKey("Poly.AbstractSyntax/HigherProbe.cs")).IsTrue()
            .Because("Poly.AbstractSyntax references Introspection only; C# is a higher extension module");
        await Assert.That(violations.ContainsKey("Poly.AbstractSyntax/Analysis/HigherAnalysisProbe.cs")).IsTrue()
            .Because("Poly.AbstractSyntax references Introspection only; Interpretation is higher");
    }

    [Test]
    public async Task Guard_ScansInterpolationHoles_AndIgnoresEscapedBraces() {
        var domainModeling = SolutionProjects().Single(project => project.Name == "Poly.DomainModeling");
        const string reference = "Poly.Extensions.CSharp.CSharpTypeSystem.Shared";
        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly.AbstractSyntax/Analysis/GuardProbeFormat.cs"] =
                "namespace Poly.AbstractSyntax.Analysis;\ninternal sealed class GuardProbeFormat { private string Value => $\"{" + reference + ":N2}\"; }\n",
            ["Poly.AbstractSyntax/Analysis/GuardProbeVerbatim.cs"] =
                "namespace Poly.AbstractSyntax.Analysis;\ninternal sealed class GuardProbeVerbatim { private string Value => $@\"{" + reference + "}\"; }\n",
            ["Poly.AbstractSyntax/Analysis/GuardProbeAtDollar.cs"] =
                "namespace Poly.AbstractSyntax.Analysis;\ninternal sealed class GuardProbeAtDollar { private string Value => @$\"{" + reference + "}\"; }\n",
            ["Poly.AbstractSyntax/Analysis/GuardProbeRaw.cs"] =
                "namespace Poly.AbstractSyntax.Analysis;\ninternal sealed class GuardProbeRaw { private string Value => $\"\"\"{" + reference + "}\"\"\"; }\n",
            ["Poly.AbstractSyntax/Analysis/GuardProbeRaw2.cs"] =
                "namespace Poly.AbstractSyntax.Analysis;\ninternal sealed class GuardProbeRaw2 { private string Value => $$\"\"\"{{" + reference + "}}\"\"\"; }\n",
            ["Poly.AbstractSyntax/Analysis/GuardProbeNested.cs"] =
                "namespace Poly.AbstractSyntax.Analysis;\ninternal sealed class GuardProbeNested { private string Value => $\"{$\"x{" + reference + "}\"}\"; }\n",
            ["Poly.AbstractSyntax/Analysis/GuardProbeEscaped.cs"] =
                "namespace Poly.AbstractSyntax.Analysis;\ninternal sealed class GuardProbeEscaped { private string Value => $\"{{" + reference + "}}\"; }\n",
            ["Poly.AbstractSyntax/Analysis/GuardProbeStringified.cs"] =
                "namespace Poly.AbstractSyntax.Analysis;\ninternal sealed class GuardProbeStringified { private const string Value = \"" + reference + "\"; }\n",
        };
        var violations = ScanProject(domainModeling, probes);

        foreach (var probe in new[] {
            "Poly.AbstractSyntax/Analysis/GuardProbeFormat.cs",
            "Poly.AbstractSyntax/Analysis/GuardProbeVerbatim.cs",
            "Poly.AbstractSyntax/Analysis/GuardProbeAtDollar.cs",
            "Poly.AbstractSyntax/Analysis/GuardProbeRaw.cs",
            "Poly.AbstractSyntax/Analysis/GuardProbeRaw2.cs",
            "Poly.AbstractSyntax/Analysis/GuardProbeNested.cs",
        }) {
            await Assert.That(violations.ContainsKey(probe)).IsTrue()
                .Because($"{probe} contains a rightward reference inside an interpolation hole");
        }
        await Assert.That(violations.ContainsKey("Poly.AbstractSyntax/Analysis/GuardProbeEscaped.cs")).IsFalse()
            .Because("escaped {{...}} braces are literal text, not an interpolation hole");
        await Assert.That(violations.ContainsKey("Poly.AbstractSyntax/Analysis/GuardProbeStringified.cs")).IsFalse()
            .Because("an ordinary string literal is stripped");
    }

    [Test]
    public async Task Guard_ScansDirectiveForms_AndIgnoresCommentsAndStrings() {
        var domainModeling = SolutionProjects().Single(project => project.Name == "Poly.DomainModeling");
        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            // (vii) namespace-scoped using.
            ["Poly.Interpretation/GuardProbeScoped.cs"] =
                "namespace Poly.Interpretation {\n    using Poly.DomainModeling.Compile;\n    internal sealed class GuardProbeScoped { }\n}\n",
            // (vii) using static.
            ["Poly.Interpretation/GuardProbeStatic.cs"] =
                "using static Poly.DomainModeling.Ontology.Constraints.ConstraintMerge;\nnamespace Poly.Interpretation;\ninternal sealed class GuardProbeStatic { }\n",
            // (vii) alias using.
            ["Poly.Interpretation/GuardProbeAlias.cs"] =
                "using Hint = Poly.DomainModeling.Compile.DomainSession;\nnamespace Poly.Interpretation;\ninternal sealed class GuardProbeAlias { }\n",
            // A comment and a string literal name higher namespaces but are not references.
            ["Poly.AbstractSyntax/GuardProbeText.cs"] =
                "namespace Poly.AbstractSyntax;\ninternal sealed class GuardProbeText {\n    // using Poly.DomainModeling.Compile;\n    private const string Note = \"Poly.Extensions.CSharp\";\n}\n",
        };
        var violations = ScanProject(domainModeling, probes);

        await Assert.That(violations.ContainsKey("Poly.Interpretation/GuardProbeScoped.cs")).IsTrue();
        await Assert.That(violations.ContainsKey("Poly.Interpretation/GuardProbeStatic.cs")).IsTrue();
        await Assert.That(violations.ContainsKey("Poly.Interpretation/GuardProbeAlias.cs")).IsTrue();
        await Assert.That(violations.ContainsKey("Poly.AbstractSyntax/GuardProbeText.cs")).IsFalse()
            .Because("comments and string literals are stripped before the scan");
    }

    [Test]
    public async Task Guard_HttpAndPosixReferenceOnlyDomainModelingAndBelow() {
        var http = SolutionProjects().Single(project => project.Name == "Poly.Extensions.Http");
        var posix = SolutionProjects().Single(project => project.Name == "Poly.Extensions.Posix");
        var httpProbes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly.Extensions.Http/ProductProbe.cs"] =
                "using Poly.Extensions.Product;\nnamespace Poly.Extensions.Http;\ninternal sealed class ProductProbe { private ProductCatalog? _catalog; }\n",
            ["Poly.Extensions.Http/StorageProbe.cs"] =
                "using Poly.Extensions.Storage;\nnamespace Poly.Extensions.Http;\ninternal sealed class StorageProbe { private StorageFacetLibrary? _facets; }\n",
            ["Poly.Extensions.Http/CSharpProbe.cs"] =
                "using Poly.Extensions.CSharp;\nnamespace Poly.Extensions.Http;\ninternal sealed class CSharpProbe { private CSharpTypeSystem? _types; }\n",
            ["Poly.Extensions.Http/AllowedProbe.cs"] =
                "using Poly.DomainModeling.Compile;\nnamespace Poly.Extensions.Http;\ninternal sealed class AllowedProbe { private SessionOptions? _options; }\n",
        };
        var posixProbes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly.Extensions.Posix/DslProbe.cs"] =
                "using Poly.Extensions.Dsl;\nnamespace Poly.Extensions.Posix;\ninternal sealed class DslProbe { private DslSyntaxTree? _tree; }\n",
            ["Poly.Extensions.Posix/ProductProbe.cs"] =
                "namespace Poly.Extensions.Posix;\ninternal sealed class ProductProbe { private Poly.Extensions.Product.ProductCatalog? _catalog; }\n",
            ["Poly.Extensions.Posix/AllowedProbe.cs"] =
                "using Poly.DomainModeling.Ontology;\nnamespace Poly.Extensions.Posix;\ninternal sealed class AllowedProbe { private Domain? _domain; }\n",
        };
        foreach (var (project, probes, forbidden, allowed) in new[] {
            (http, httpProbes, new[] { "Poly.Extensions.Http/ProductProbe.cs", "Poly.Extensions.Http/StorageProbe.cs", "Poly.Extensions.Http/CSharpProbe.cs" }, "Poly.Extensions.Http/AllowedProbe.cs"),
            (posix, posixProbes, new[] { "Poly.Extensions.Posix/DslProbe.cs", "Poly.Extensions.Posix/ProductProbe.cs" }, "Poly.Extensions.Posix/AllowedProbe.cs"),
        }) {
            var violations = ScanProject(project, probes);
            foreach (var probe in forbidden)
                await Assert.That(violations.ContainsKey(probe)).IsTrue()
                    .Because($"{probe}: Http and Posix reference only DomainModeling and modules below it");
            await Assert.That(violations.ContainsKey(allowed)).IsFalse()
                .Because($"{allowed} references DomainModeling, which is allowed");
        }

        var domainModeling = SolutionProjects().Single(project => project.Name == "Poly.DomainModeling");
        var lowerProbes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly.DomainModeling/HttpProbe.cs"] =
                "using Poly.Extensions.Http;\nnamespace Poly.DomainModeling;\ninternal sealed class HttpProbe { private HttpLibrary? _library; }\n",
            ["Poly.AbstractSyntax/PosixProbe.cs"] =
                "using Poly.Extensions.Posix;\nnamespace Poly.AbstractSyntax;\ninternal sealed class PosixProbe { private PosixLibrary? _library; }\n",
        };
        var lowerViolations = ScanProject(domainModeling, lowerProbes);
        foreach (var probe in lowerProbes.Keys)
            await Assert.That(lowerViolations.ContainsKey(probe)).IsTrue()
                .Because($"{probe}: DomainModeling and every module below it never reference Http or Posix");
    }

    [Test]
    public async Task Guard_IngestionReferencesOnlyCoreModules_NoRoslynNoSqlite() =>
        await AssertReferencesOnlyCoreModules(typeof(Poly.Extensions.Ingestion.IngestResult).Assembly);

    [Test]
    public async Task Guard_PlSqlReferencesOnlyCoreModules_NoRoslynNoSqlite() =>
        await AssertReferencesOnlyCoreModules(typeof(Poly.Extensions.PlSql.OracleTypeSystem).Assembly, "Poly.Grammar", "Poly.Extensions.Ingestion");

    [Test]
    public async Task Guard_PlSqlIsALeaf_NoCoreModuleOrExtensionReferencesIt() {
        string[] above = ["PlSql", "Compile", "Mcp", "Root", "Benchmarks", "Demo", "Tests"];
        await Assert.That(AllowedEdges.Where(static edge => edge.Value.Contains("PlSql")).Select(static edge => edge.Key))
            .IsEquivalentTo(above);
        foreach (var name in new[] { "Poly.Introspection", "Poly.Interpretation", "Poly.DomainModeling", "Poly.Extensions.Ingestion", "Poly.Extensions.CSharp" }) {
            var probe = $"{name}/PlSqlProbe.cs";
            var violations = ScanProject(SolutionProjects().Single(project => project.Name == name), new Dictionary<string, string>(StringComparer.Ordinal) {
                [probe] = $"using Poly.Extensions.PlSql;\nnamespace {name};\ninternal sealed class PlSqlProbe {{ private OracleTypeSystem? _types; }}\n",
            });
            await Assert.That(violations.ContainsKey(probe)).IsTrue().Because($"{probe}: only a host may reference PlSql");
        }
    }

    [Test]
    public async Task Guard_X86_64IsALeaf_NoCoreModuleOrExtensionReferencesIt() {
        string[] above = ["X86_64", "Root", "Tests"];
        await Assert.That(AllowedEdges.Where(static edge => edge.Value.Contains("X86_64")).Select(static edge => edge.Key))
            .IsEquivalentTo(above);
        foreach (var name in new[] { "Poly.Introspection", "Poly.Interpretation", "Poly.DomainModeling", "Poly.Extensions.Ingestion", "Poly.Extensions.CSharp", "Poly.Extensions.PlSql" }) {
            var probe = $"{name}/X86Probe.cs";
            var violations = ScanProject(SolutionProjects().Single(project => project.Name == name), new Dictionary<string, string>(StringComparer.Ordinal) {
                [probe] = $"using Poly.Extensions.X86_64;\nnamespace {name};\ninternal sealed class X86Probe {{ private X86_64PackageFrontEnd? _types; }}\n",
            });
            await Assert.That(violations.ContainsKey(probe)).IsTrue().Because($"{probe}: only the root host may reference X86_64");
        }
    }

    [Test]
    public async Task Guard_OnlyTheX86FrontEndUsesIced() {
        var projects = SolutionProjects();
        var owners = projects.Where(static project => project.Module != "Tests")
            .Where(static project => XDocument.Load(project.FullPath).Descendants("PackageReference").Any(static reference =>
                string.Equals((string?)reference.Attribute("Include"), "Iced", StringComparison.Ordinal)))
            .Select(static project => project.Name);
        await Assert.That(string.Join(", ", owners)).IsEqualTo("Poly.Extensions.X86_64");

        var users = Directory.EnumerateFiles(AppContext.BaseDirectory, "Poly*.dll")
            .Where(static path => Path.GetFileNameWithoutExtension(path) is not ("Poly.Tests" or "Poly.IntegrationTests"))
            .Where(ReferencesIced).Select(Path.GetFileNameWithoutExtension);
        await Assert.That(string.Join(", ", users)).IsEqualTo("Poly.Extensions.X86_64");

        static bool ReferencesIced(string path) {
            using var image = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(path));
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(image);
            return metadata.AssemblyReferences.Any(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)
                .Equals("Iced", StringComparison.Ordinal));
        }
    }

    private static async Task AssertReferencesOnlyCoreModules(Assembly assembly, params string[] alsoAllowed) {
        var name = assembly.GetName().Name!;
        var leaf = SolutionProjects().Single(project => project.Name == name);
        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            [$"{name}/CSharpProbe.cs"] =
                $"using Poly.Extensions.CSharp;\nnamespace {name};\ninternal sealed class CSharpProbe {{ private CSharpTypeSystem? _types; }}\n",
            [$"{name}/SqliteProbe.cs"] =
                $"using Poly.Extensions.Storage.Sqlite;\nnamespace {name};\ninternal sealed class SqliteProbe {{ private SqliteLibrary? _library; }}\n",
            [$"{name}/DomainProbe.cs"] =
                $"using Poly.DomainModeling.Ontology;\nnamespace {name};\ninternal sealed class DomainProbe {{ private Domain? _domain; }}\n",
            [$"{name}/HostProbe.cs"] =
                $"namespace {name};\ninternal sealed class HostProbe {{ private Poly.Compilation.HostCompilation? _host; }}\n",
        };
        var violations = ScanProject(leaf, probes);
        foreach (var probe in probes.Keys)
            await Assert.That(violations.ContainsKey(probe)).IsTrue().Because($"{probe}: {name} references only core modules");

        // The project's own packages: build-time analyzers only, so nothing flows to a consumer.
        var packages = XDocument.Load(leaf.FullPath).Descendants("PackageReference")
            .Where(reference => (string?)reference.Attribute("PrivateAssets") != "all"
                || ((string?)reference.Attribute("Include"))?.EndsWith("Analyzers", StringComparison.Ordinal) != true)
            .Select(reference => (string?)reference.Attribute("Include"));
        await Assert.That(string.Join(", ", packages)).IsEmpty();

        // The compiled closure: Poly core assemblies and the BCL, never a compiler or a database driver.
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        var pending = new Queue<System.Reflection.Assembly>([assembly]);
        while (pending.TryDequeue(out var next)) {
            foreach (var reference in next.GetReferencedAssemblies()) {
                if (seen.Add(reference.Name!) && reference.Name!.StartsWith("Poly.", StringComparison.Ordinal))
                    pending.Enqueue(System.Reflection.Assembly.Load(reference));
            }
        }
        var offenders = seen.Where(name =>
            name is not ("Poly.Introspection" or "Poly.AbstractSyntax" or "Poly.Interpretation") && !alsoAllowed.Contains(name)
            && (!name.StartsWith("System.", StringComparison.Ordinal) || name.Contains("sqlite", StringComparison.OrdinalIgnoreCase)));
        await Assert.That(seen.Contains("Poly.Interpretation")).IsTrue().Because("the walk must see the real closure");
        await Assert.That(string.Join(", ", offenders)).IsEmpty();
    }

    [Test]
    public async Task Guard_OnlyTheRoslynFrontEndUsesTheCSharpCompiler() {
        foreach (var owner in AllowedEdges.Keys.Where(static module => module is not ("CSharp.Roslyn" or "Root" or "Tests")))
            await Assert.That(IsForbidden(owner, "CSharp.Roslyn")).IsTrue().Because($"{owner} -> CSharp.Roslyn is forbidden");
        await Assert.That(IsForbidden("Root", "CSharp.Roslyn")).IsFalse();

        var projects = SolutionProjects();
        foreach (var name in new[] { "Poly.AbstractSyntax", "Poly.Interpretation", "Poly.Compilation", "Poly.Extensions.Ingestion", "Poly.Extensions.CSharp" }) {
            var probe = $"{name}/RoslynProbe.cs";
            var violations = ScanProject(projects.Single(project => project.Name == name), new Dictionary<string, string>(StringComparer.Ordinal) {
                [probe] = $"using Poly.Extensions.CSharp.Roslyn;\nnamespace {name};\ninternal sealed class RoslynProbe {{ private RoslynCSharpFrontEnd? _frontEnd; }}\n",
            });
            await Assert.That(violations.ContainsKey(probe)).IsTrue().Because($"{name} never references the Roslyn front end");
        }

        // The package, except the build-time analyzers, which nothing compiles against.
        var owners = projects.Where(static project => project.Module != "Tests")
            .Where(static project => XDocument.Load(project.FullPath).Descendants("PackageReference").Any(static reference =>
                ((string?)reference.Attribute("Include"))?.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) == true
                && !(((string)reference.Attribute("Include")!).EndsWith("Analyzers", StringComparison.Ordinal)
                    && (string?)reference.Attribute("PrivateAssets") == "all")))
            .Select(static project => project.Name);
        await Assert.That(string.Join(", ", owners)).IsEqualTo("Poly.Extensions.CSharp.Roslyn");

        // The compiled assemblies: a package can also arrive through another project's.
        var users = Directory.EnumerateFiles(AppContext.BaseDirectory, "Poly*.dll")
            .Where(static path => Path.GetFileNameWithoutExtension(path) is not ("Poly.Tests" or "Poly.IntegrationTests"))
            .Where(ReferencesTheCompiler).Select(Path.GetFileNameWithoutExtension);
        await Assert.That(string.Join(", ", users)).IsEqualTo("Poly.Extensions.CSharp.Roslyn");

        static bool ReferencesTheCompiler(string path) {
            using var image = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(path));
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(image);
            return metadata.AssemblyReferences.Any(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)
                .StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal));
        }
    }

    [Test]
    public async Task Guard_RejectsDomainModelingStorageTypesAndEdges() {
        var domainModeling = SolutionProjects().Single(project => project.Name == "Poly.DomainModeling");
        var projectRefs = XDocument.Load(domainModeling.FullPath).Descendants("ProjectReference")
            .Select(reference => (string?)reference.Attribute("Include"))
            .Where(include => include is not null)
            .ToList();
        var storageProjectRefs = projectRefs
            .Where(include => include!.Contains("Poly.Extensions.Storage", StringComparison.Ordinal))
            .ToList();
        await Assert.That(string.Join("\n", storageProjectRefs)).IsEmpty()
            .Because("DomainModeling never references a Poly.Extensions.Storage* project; storage sits above it");

        var probes = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["Poly.DomainModeling/GuardStorageUsingProbe.cs"] =
                "using Poly.Extensions.Storage;\nnamespace Poly.DomainModeling;\ninternal sealed class GuardStorageUsingProbe { private StorageModel? _model; }\n",
            ["Poly.DomainModeling/GuardStorageQualifiedProbe.cs"] =
                "namespace Poly.DomainModeling;\ninternal sealed class GuardStorageQualifiedProbe { private Poly.Extensions.Storage.StorageEntity? _entity; }\n",
            ["Poly.DomainModeling/GuardStorageVendorProbe.cs"] =
                "using Poly.Extensions.Storage.Sqlite;\nnamespace Poly.DomainModeling;\ninternal sealed class GuardStorageVendorProbe { private SqliteLibrary? _library; }\n",
        };
        var violations = ScanProject(domainModeling, probes);
        foreach (var probe in probes.Keys) {
            await Assert.That(violations.ContainsKey(probe)).IsTrue()
                .Because($"{probe}: DomainModeling never references a storage type or Poly.Extensions.Storage* namespace");
        }
        var projectUsingViolations = ScanProject(domainModeling, extraProjectUsings: ["Poly.Extensions.Storage"]);
        await Assert.That(projectUsingViolations.ContainsKey("Poly.DomainModeling/Poly.DomainModeling.csproj")).IsTrue()
            .Because("a project-wide <Using Include=\"Poly.Extensions.Storage\"> in DomainModeling is upward");

        // Type-level: the compiled DomainModeling module names no storage type, slot or edge.
        var assembly = typeof(Poly.DomainModeling.Ontology.Domain).Assembly;
        var storageTypes = new[] {
            "StorageAnalyzer", "StoragePass", "StorageModel", "StorageEntity", "StorageColumn",
            "StorageNavigation", "StorageDeleteBehavior", "StorageMappingMetadata", "PersistenceSurfaceMetadata",
            "PersistenceSurfacePass", "IStorageConvention", "StorageFacetLibrary", "PersistenceEmitLibrary",
            "StorageLibrarySelectionRule", "UniqueConstraintCompiler", "TypeMappingRegistry",
        };
        var forbiddenSlots = new[] {
            "ToSqlColumnType", "ToClrTypeName", "OverrideSqlColumnType", "OverrideClrTypeName",
            "IsNonNullableClrValueType", "TryClrType", "TryDefaultMember",
            "StorageVendor", "HandlesHostVendor", "StorageFacetsId",
        };
        var offenders = new List<string>();
        foreach (var referencedAssembly in assembly.GetReferencedAssemblies()) {
            if (referencedAssembly.Name?.StartsWith("Poly.Extensions.", StringComparison.Ordinal) == true)
                offenders.Add($"assembly reference: {referencedAssembly.Name}");
        }
        foreach (var type in assembly.GetTypes()) {
            if (type.Namespace is not null && type.Namespace.StartsWith("Poly.Extensions.", StringComparison.Ordinal))
                offenders.Add($"{type.FullName}: extension namespace in DomainModeling");
            if (storageTypes.Contains(type.Name, StringComparer.Ordinal))
                offenders.Add($"{type.FullName}: storage type name in DomainModeling");
            if (StartsWithStorageOrPersistence(type.Name)
                || type.Name.EndsWith("SessionExtensions", StringComparison.Ordinal) && type.Name.StartsWith("Storage", StringComparison.Ordinal)
                || type.Name == "StorageConstraintCompileRequestExtensions")
                offenders.Add($"{type.FullName}: storage/persistence type name in DomainModeling");
            foreach (var attribute in type.GetCustomAttributesData()) {
                if (IsExtensionType(attribute.AttributeType))
                    offenders.Add($"{type.FullName}: carries extension attribute {attribute.AttributeType.FullName}");
            }
            if (type.BaseType is { } baseType && IsExtensionType(baseType))
                offenders.Add($"{type.FullName}: derives from extension type {baseType.FullName}");
            foreach (var implemented in type.GetInterfaces()) {
                if (IsExtensionType(implemented))
                    offenders.Add($"{type.FullName}: implements extension type {implemented.FullName}");
            }
            foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)) {
                if (forbiddenSlots.Contains(member.Name, StringComparer.Ordinal))
                    offenders.Add($"{type.FullName}.{member.Name}: storage/CLR mapping slot in DomainModeling");
                if (member is not ConstructorInfo && StartsWithStorageOrPersistence(member.Name))
                    offenders.Add($"{type.FullName}.{member.Name}: storage/persistence member name in DomainModeling");
                if (member.Name.StartsWith("Storage", StringComparison.Ordinal)
                    && (member.Name.EndsWith("SessionExtensions", StringComparison.Ordinal)
                        || member.Name == "StorageConstraintCompileRequestExtensions"))
                    offenders.Add($"{type.FullName}.{member.Name}: storage extension member in DomainModeling");
                foreach (var attribute in member.GetCustomAttributesData()) {
                    if (IsExtensionType(attribute.AttributeType))
                        offenders.Add($"{type.FullName}.{member.Name}: carries extension attribute {attribute.AttributeType.FullName}");
                }
                foreach (var referenced in ReferencedTypes(member)) {
                    if (IsExtensionType(referenced))
                        offenders.Add($"{type.FullName}.{member.Name}: references extension type {referenced.FullName}");
                }
            }
        }
        await Assert.That(string.Join("\n", offenders)).IsEmpty()
            .Because("DomainModeling is storage-agnostic: no storage types, slots or references remain");
        await Assert.That(WrongWayAllowList).IsEmpty().Because("the wrong-way allow-list stays at 0 entries");
    }

    [Test]
    public async Task Guard_DomainTypeMapIsNeutral() {
        // DomainTypeMap is the neutral domain-word map: no System.Type in its public surface,
        // and every canonical word/alias resolves to a canonical neutral word.
        var mapType = typeof(Poly.DomainModeling.Meaning.DomainTypeMap);
        var typeOffenders = new List<string>();
        foreach (var member in mapType.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)) {
            switch (member) {
                case MethodInfo method:
                    if (UsesSystemType(method.ReturnType) || method.GetParameters().Any(parameter => UsesSystemType(parameter.ParameterType)))
                        typeOffenders.Add(method.Name);
                    break;
                case ConstructorInfo constructor:
                    if (constructor.GetParameters().Any(parameter => UsesSystemType(parameter.ParameterType)))
                        typeOffenders.Add(constructor.Name);
                    break;
                case PropertyInfo property:
                    if (UsesSystemType(property.PropertyType))
                        typeOffenders.Add(property.Name);
                    break;
                case FieldInfo field:
                    if (UsesSystemType(field.FieldType))
                        typeOffenders.Add(field.Name);
                    break;
                case EventInfo @event when @event.EventHandlerType is not null && UsesSystemType(@event.EventHandlerType):
                    typeOffenders.Add(@event.Name);
                    break;
            }
        }
        await Assert.That(string.Join(",", typeOffenders)).IsEmpty()
            .Because("DomainTypeMap exposes no System.Type-returning/taking type-mapping member");

        string[] canonical = ["Number", "Int32", "Float32", "Float", "Decimal", "Text", "Boolean", "Date", "DateTime", "Time", "Duration", "Uuid", "Binary"];
        var neutral = canonical.ToHashSet(StringComparer.Ordinal);
        var map = new Poly.DomainModeling.Meaning.DomainTypeMap();
        foreach (var word in canonical) {
            var resolved = map.Resolve(word);
            await Assert.That(neutral.Contains(resolved)).IsTrue()
                .Because($"canonical word '{word}' resolves to a neutral word, got '{resolved}'");
            await Assert.That(resolved).IsEqualTo(word)
                .Because($"canonical word '{word}' resolves to itself");
        }
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["String"] = "Text",
            ["Int"] = "Number",
            ["Int64"] = "Number",
            ["Bool"] = "Boolean",
            ["Double"] = "Float",
            ["Guid"] = "Uuid",
        };
        foreach (var (alias, word) in aliases)
            await Assert.That(map.Resolve(alias)).IsEqualTo(word).Because($"alias '{alias}' resolves to '{word}'");
        await Assert.That(map.Resolve("Unknown")).IsEqualTo("Unknown").Because("an unknown word resolves to itself");

        var source = File.ReadAllText(Path.Combine(Repo, "src", "Poly.DomainModeling", "Meaning", "DomainTypeMap.cs"))
            .Split('\n')
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal))
            .Aggregate(new StringBuilder(), (builder, line) => builder.AppendLine(line))
            .ToString();
        var csharpSpelling = Regex.Match(source, "\"(?:string|long|int|bool|decimal|double|float|byte\\[\\])\"");
        await Assert.That(csharpSpelling.Success).IsFalse()
            .Because($"DomainTypeMap defaults carry no C# keyword type spelling, found {csharpSpelling.Value}");
    }

    private static bool UsesSystemType(Type type) {
        if (type == typeof(Type))
            return true;
        if (type.HasElementType && UsesSystemType(type.GetElementType()!))
            return true;
        return type.IsGenericType && type.GetGenericArguments().Any(UsesSystemType);
    }

    private static bool StartsWithStorageOrPersistence(string name) =>
        name.StartsWith("Storage", StringComparison.Ordinal)
        || name.StartsWith("Persistence", StringComparison.Ordinal);

    private static bool IsExtensionType(Type type) =>
        type.Namespace?.StartsWith("Poly.Extensions.", StringComparison.Ordinal) == true
        || type.Assembly.GetName().Name?.StartsWith("Poly.Extensions.", StringComparison.Ordinal) == true;

    private static IEnumerable<Type> ReferencedTypes(MemberInfo member) {
        switch (member) {
            case ConstructorInfo constructor:
                foreach (var type in constructor.GetParameters().SelectMany(parameter => Unwrap(parameter.ParameterType)))
                    yield return type;
                break;
            case MethodInfo method:
                foreach (var type in Unwrap(method.ReturnType))
                    yield return type;
                foreach (var type in method.GetParameters().SelectMany(parameter => Unwrap(parameter.ParameterType)))
                    yield return type;
                break;
            case PropertyInfo property:
                foreach (var type in Unwrap(property.PropertyType))
                    yield return type;
                break;
            case FieldInfo field:
                foreach (var type in Unwrap(field.FieldType))
                    yield return type;
                break;
            case EventInfo @event when @event.EventHandlerType is not null:
                foreach (var type in Unwrap(@event.EventHandlerType))
                    yield return type;
                break;
        }
    }

    private static IEnumerable<Type> Unwrap(Type type) {
        if (type.IsGenericParameter)
            yield break;
        if (type.HasElementType) {
            foreach (var inner in Unwrap(type.GetElementType()!))
                yield return inner;
            yield break;
        }
        if (type.IsGenericType) {
            foreach (var argument in type.GetGenericArguments().SelectMany(Unwrap))
                yield return argument;
            yield break;
        }
        yield return type;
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
            if (!projectsByName.TryGetValue(sourceName, out var source))
                offenders.Add($"{sourceName} -> {targetName}: source project not found");
            else if (!projectsByName.TryGetValue(targetName, out var target))
                offenders.Add($"{sourceName} -> {targetName}: target is not a solution project");
            else if (InternalsVisibleToModuleViolation(sourceName, source.Module, targetName, target.Module) is { } violation)
                offenders.Add(violation);
        }

        await Assert.That(string.Join("\n", offenders)).IsEmpty();
    }

    private static string? InternalsVisibleToModuleViolation(
        string sourceName, string? sourceModule, string targetName, string? targetModule) =>
        IsForbidden(sourceModule, targetModule)
            ? $"{sourceName} -> {targetName}: InternalsVisibleTo grants a forbidden module"
            : null;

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
        // Grammar's own project must stay BCL-only (its references are checked by the project-reference test).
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
        @"(?<![\w.:@])(?<root>AbstractSyntax|Analysis|Introspection|Interpretation|CSharp|DomainModeling|Verification|Runtime|Grammar|Mcp|Compilation|Compile|DslCompiler|Packs|Extensions)(?<rest>(?:\.[A-Za-z_]\w*)+)",
        RegexOptions.Compiled);

    private static readonly Regex TypeDeclarationPattern = new(
        @"\b(?:class|struct|interface|enum|union)\s+([A-Za-z_]\w*)|\brecord(?:\s+(?:class|struct))?\s+([A-Za-z_]\w*)",
        RegexOptions.Compiled);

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
            var code = CSharpSourceScanner.StripCommentsAndStrings(text);
            var namespaceMatches = DeclaredNamespace.Matches(code);
            var astSource = namespaceMatches.Cast<Match>().Any(match => IsAstNamespace(match.Groups[1].Value));

            foreach (Match match in GlobalUsingDirective.Matches(code)) {
                var imported = match.Groups[1].Value;
                var target = TargetModule(imported);
                if (target is null)
                    continue;
                if (IsAnalysisNamespace(imported) && (astSource || project.Module == "AbstractSyntax")) {
                    Record(logicalPath, $"global using {imported} -> AbstractSyntax.Analysis (AST namespaces never reference .Analysis)");
                    continue;
                }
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
                Record(logicalPath, $"namespace {declared} -> {target}");
            }

            if (owner is null)
                continue;
            var withoutNamespaceLines = Regex.Replace(code, @"(?m)^\s*namespace\s+[\w.]+\s*[;{]", string.Empty);
            foreach (Match match in NamespaceReferencePattern.Matches(withoutNamespaceLines)) {
                var reference = match.Value;
                var target = TargetModule(reference);
                if (target is null)
                    continue;
                if (owner == "AbstractSyntax" && astSource && IsAnalysisNamespace(reference)) {
                    Record(logicalPath, $"{reference} -> AbstractSyntax.Analysis (AST namespaces never reference .Analysis)");
                    continue;
                }
                if (!IsForbidden(owner, target))
                    continue;
                Record(logicalPath, $"{reference} -> {target}");
            }

            ScanPartialQualifications(owner, logicalPath, astSource, code, namespaceMatches, declarations, Record);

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
                if (target is null)
                    continue;
                var csprojPath = LogicalPath(project.FullPath);
                if (project.Module == "AbstractSyntax" && IsAnalysisNamespace(part)) {
                    if (!violations.TryGetValue(csprojPath, out var syntaxSet))
                        violations[csprojPath] = syntaxSet = new SortedSet<string>(StringComparer.Ordinal);
                    syntaxSet.Add($"<Using Include=\"{part}\"> -> AbstractSyntax.Analysis (AST namespaces never reference .Analysis)");
                    continue;
                }
                if (!projectModules.Any(module => IsForbidden(module!, target)))
                    continue;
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
            }
            else {
                foreach (var file in SourceFiles(member.Directory))
                    files.Add((LogicalPath(file), File.ReadAllText(file)));
            }
        }
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        var types = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (_, text) in files) {
            var code = CSharpSourceScanner.StripCommentsAndStrings(text);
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
                }
                else if (currentNamespace.Length > 0) {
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
        bool astSource,
        string code,
        MatchCollection namespaceMatches,
        Declarations declarations,
        Action<string, string> record) {
        var namespaceSpans = namespaceMatches
            .Cast<Match>()
            .Select(match => (Start: match.Groups[1].Index, End: match.Groups[1].Index + match.Groups[1].Length))
            .ToList();
        var usingNamespaces = UsingNamespacePattern.Matches(code).Cast<Match>()
            .Select(match => match.Groups[1].Value)
            .ToList();

        foreach (Match match in PartialModuleRootPattern.Matches(code)) {
            var start = match.Index;
            if (namespaceSpans.Any(span => start >= span.Start && start < span.End))
                continue;
            var root = match.Groups["root"].Value;
            var currentNamespace = CurrentNamespaceAt(code, namespaceMatches, start);
            var resolved = ResolveNamespaceRoot(root, currentNamespace, usingNamespaces, declarations);
            if (resolved is null)
                continue;
            var chain = resolved + match.Groups["rest"].Value;
            var target = TargetModule(chain) ?? TargetModule(resolved);
            if (target is null)
                continue;
            if (owner == "AbstractSyntax" && astSource && (IsAnalysisNamespace(chain) || IsAnalysisNamespace(resolved))) {
                record(logicalPath, $"{root}{match.Groups["rest"].Value} -> AbstractSyntax.Analysis (AST namespaces never reference .Analysis)");
                continue;
            }
            if (!IsForbidden(owner, target))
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

    private static bool IsAstNamespace(string namespaceName) =>
        NamespaceIs(namespaceName, "Poly.AbstractSyntax") && !IsAnalysisNamespace(namespaceName);

    private static bool IsAnalysisNamespace(string namespaceName) =>
        NamespaceIs(namespaceName, "Poly.AbstractSyntax.Analysis");

    private static bool IsForbidden(string? owner, string? target) {
        if (owner is null || !AllowedEdges.TryGetValue(owner, out var allowed))
            throw new InvalidOperationException($"Unmapped module '{owner ?? "<null>"}'");
        if (target is null || !AllowedEdges.ContainsKey(target))
            throw new InvalidOperationException($"Unmapped module '{target ?? "<null>"}'");
        return !allowed.Contains(target);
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
        "Poly.DomainModeling" => "DomainModeling",
        "Poly.Grammar" => "Grammar",
        "Poly.Introspection" => "Introspection",
        "Poly.AbstractSyntax" => "AbstractSyntax",
        "Poly.Interpretation" => "Interpretation",
        "Poly.Extensions.CSharp" => "CSharp",
        "Poly.Extensions.CSharp.Roslyn" => "CSharp.Roslyn",
        "Poly.Extensions.Dsl" => "Dsl",
        "Poly.Extensions.TestGeneration" => "TestGeneration",
        "Poly.Extensions.Storage" => "Storage",
        "Poly.Extensions.Storage.Sqlite" => "Storage.Sqlite",
        "Poly.Extensions.Storage.SqlServer" => "Storage.SqlServer",
        "Poly.Extensions.Storage.MySql" => "Storage.MySql",
        "Poly.Extensions.Product" => "Product",
        "Poly.Extensions.Http" => "Http",
        "Poly.Extensions.Posix" => "Posix",
        "Poly.Extensions.Ingestion" => "Ingestion",
        "Poly.Extensions.PlSql" => "PlSql",
        "Poly.Extensions.X86_64" => "X86_64",
        "Poly.Verification" => "Verification",
        "Poly.Mcp" => "Mcp",
        "Poly.Compilation" => "Compile",
        "Poly" => "Root",
        "Poly.Tests" or "Poly.IntegrationTests" => "Tests",
        "Poly.Benchmarks" => "Benchmarks",
        "Poly.Demo" or "Poly.Demo.Shared" or "Poly.Demo.Web" or "Poly.RestApi"
            or "Fulfillment" or "Poly.Samples.Fulfillment.Cli" => "Demo",
        _ => null,
    };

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
        if (logicalPath.StartsWith("Poly.Extensions.CSharp/", StringComparison.Ordinal)) return "CSharp";
        if (logicalPath.StartsWith("Poly.Extensions.CSharp.Roslyn/", StringComparison.Ordinal)) return "CSharp.Roslyn";
        if (logicalPath.StartsWith("Poly.Extensions.Dsl/", StringComparison.Ordinal)) return "Dsl";
        if (logicalPath.StartsWith("Poly.Extensions.TestGeneration/", StringComparison.Ordinal)) return "TestGeneration";
        if (logicalPath.StartsWith("Poly.Extensions.Storage.Sqlite/", StringComparison.Ordinal)) return "Storage.Sqlite";
        if (logicalPath.StartsWith("Poly.Extensions.Storage.SqlServer/", StringComparison.Ordinal)) return "Storage.SqlServer";
        if (logicalPath.StartsWith("Poly.Extensions.Storage.MySql/", StringComparison.Ordinal)) return "Storage.MySql";
        if (logicalPath.StartsWith("Poly.Extensions.Storage/", StringComparison.Ordinal)) return "Storage";
        if (logicalPath.StartsWith("Poly.Extensions.Product/", StringComparison.Ordinal)) return "Product";
        if (logicalPath.StartsWith("Poly.Extensions.Http/", StringComparison.Ordinal)) return "Http";
        if (logicalPath.StartsWith("Poly.Extensions.Posix/", StringComparison.Ordinal)) return "Posix";
        if (logicalPath.StartsWith("Poly.Extensions.Ingestion/", StringComparison.Ordinal)) return "Ingestion";
        if (logicalPath.StartsWith("Poly.Extensions.PlSql/", StringComparison.Ordinal)) return "PlSql";
        if (logicalPath.StartsWith("Poly.Extensions.X86_64/", StringComparison.Ordinal)) return "X86_64";
        if (logicalPath.StartsWith("Poly.Verification/", StringComparison.Ordinal)) return "Verification";
        if (logicalPath.StartsWith("Poly.Interpretation/", StringComparison.Ordinal)) return "Interpretation";
        if (logicalPath.StartsWith("Poly.DomainModeling/", StringComparison.Ordinal)) return "DomainModeling";
        if (logicalPath.StartsWith("Poly.Grammar/", StringComparison.Ordinal)) return "Grammar";
        if (logicalPath.StartsWith("Poly.Introspection/", StringComparison.Ordinal)) return "Introspection";
        if (logicalPath.StartsWith("Poly.AbstractSyntax/", StringComparison.Ordinal)) return "AbstractSyntax";
        if (logicalPath.StartsWith("Poly.Mcp/", StringComparison.Ordinal)) return "Mcp";
        if (logicalPath.StartsWith("Poly.Compilation/", StringComparison.Ordinal)) return "Compile";
        if (logicalPath.StartsWith("Poly/", StringComparison.Ordinal)) return "Root";
        if (logicalPath.StartsWith("Poly.Benchmarks/", StringComparison.Ordinal)) return "Benchmarks";
        if (logicalPath.StartsWith("Poly.Demo/", StringComparison.Ordinal)
            || logicalPath.StartsWith("Poly.RestApi/", StringComparison.Ordinal)
            || logicalPath.StartsWith("Poly.Samples.Fulfillment/", StringComparison.Ordinal)
            || logicalPath.StartsWith("Poly.Samples.Fulfillment.Cli/", StringComparison.Ordinal)) return "Demo";
        if (logicalPath.StartsWith("Poly.Tests/", StringComparison.Ordinal)
            || logicalPath.StartsWith("Poly.IntegrationTests/", StringComparison.Ordinal)) return "Tests";
        return null;
    }

    private static string? TargetModule(string namespaceName) {
        if (NamespaceIs(namespaceName, "Poly.Extensions.CSharp.Roslyn")) return "CSharp.Roslyn";
        if (NamespaceIs(namespaceName, "Poly.Extensions.CSharp")) return "CSharp";
        if (NamespaceIs(namespaceName, "Poly.Extensions.Dsl")) return "Dsl";
        if (NamespaceIs(namespaceName, "Poly.Extensions.TestGeneration")) return "TestGeneration";
        if (NamespaceIs(namespaceName, "Poly.Extensions.Storage.Sqlite")) return "Storage.Sqlite";
        if (NamespaceIs(namespaceName, "Poly.Extensions.Storage.SqlServer")) return "Storage.SqlServer";
        if (NamespaceIs(namespaceName, "Poly.Extensions.Storage.MySql")) return "Storage.MySql";
        if (NamespaceIs(namespaceName, "Poly.Extensions.Storage")) return "Storage";
        if (NamespaceIs(namespaceName, "Poly.Extensions.Product")) return "Product";
        if (NamespaceIs(namespaceName, "Poly.Extensions.Http")) return "Http";
        if (NamespaceIs(namespaceName, "Poly.Extensions.Posix")) return "Posix";
        if (NamespaceIs(namespaceName, "Poly.Extensions.Ingestion")) return "Ingestion";
        if (NamespaceIs(namespaceName, "Poly.Extensions.PlSql")) return "PlSql";
        if (NamespaceIs(namespaceName, "Poly.Extensions.X86_64")) return "X86_64";
        if (NamespaceIs(namespaceName, "Poly.Verification")) return "Verification";
        if (NamespaceIs(namespaceName, "Poly.Grammar")) return "Grammar";
        if (NamespaceIs(namespaceName, "Poly.Introspection")) return "Introspection";
        if (NamespaceIs(namespaceName, "Poly.AbstractSyntax")) return "AbstractSyntax";
        if (NamespaceIs(namespaceName, "Poly.Interpretation")) return "Interpretation";
        if (NamespaceIs(namespaceName, "Poly.DomainModeling")) return "DomainModeling";
        if (NamespaceIs(namespaceName, "Poly.Mcp")) return "Mcp";
        if (NamespaceIs(namespaceName, "Poly.Compilation")) return "Compile";
        if (NamespaceIs(namespaceName, "Poly.Hosting")) return "Root";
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