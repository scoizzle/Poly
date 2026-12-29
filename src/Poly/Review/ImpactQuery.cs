using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Hosting.Conversions;

namespace Poly.Hosting.Review;

internal sealed record ImpactQueryRequest(
    string Symbol,
    string Path,
    string? Framework,
    IReadOnlyList<string> References,
    string? LangVersion,
    IReadOnlyList<string> Defines,
    bool Callers = false);

internal sealed record ImpactReference(
    string? Project,
    string File,
    string? SolutionFile,
    int Line,
    int Column,
    int EndLine,
    int EndColumn,
    string Kind,
    string Text,
    string? Member,
    bool IsTest);

internal sealed record ImpactMemberGroup(string Member, IReadOnlyList<ImpactReference> References);
internal sealed record ImpactFileGroup(string File, IReadOnlyList<ImpactMemberGroup> Members);
internal sealed record ImpactProjectGroup(string Project, bool IsTest, IReadOnlyList<ImpactFileGroup> Files);

internal sealed record ImpactDeclaration(
    string? Project, string File, string? SolutionFile, int Line, int Column, int EndLine, int EndColumn, string Kind, string? Member);

internal sealed record ImpactResult(
    string Query,
    string Symbol,
    string SymbolKind,
    string Status,
    string Mode,
    string? Root,
    string? DeclaringProject,
    IReadOnlyList<string> DependentProjects,
    IReadOnlyList<string> Candidates,
    ImpactDeclaration? Declaration,
    IReadOnlyList<ImpactReference> References,
    IReadOnlyList<ImpactProjectGroup> Projects,
    IReadOnlyList<ImpactReference> Callers,
    IReadOnlyList<ImpactReference> Tests,
    IReadOnlyList<CoverageLedgerEntry> Coverage);

/// <summary>
/// The impact query behind <c>poly refs</c> and <c>poly_impact</c>: a package (file or loose directory) uses the
/// existing Roslyn package request; a solution, project or directory of projects loads the shared project graph and a
/// cached per-project workspace index, searches only projects that can depend on the declaring project, and reports
/// declarations, grouped references, callers, tests, dependent projects and coverage.
/// </summary>
internal sealed class ImpactQueries {
    private readonly bool _allowProjectEvaluation;
    private readonly CodeRoot? _root;
    private readonly object _gate = new();
    private readonly Dictionary<string, CachedWorkspace> _cache = new(StringComparer.Ordinal);
    private IReadOnlyList<string>? _defaultAssemblies;

    private sealed record CachedWorkspace(string Fingerprint, CSharpWorkspaceIndex Index);

    internal ImpactQueries(bool allowProjectEvaluation = false, CodeRoot? root = null) {
        _allowProjectEvaluation = allowProjectEvaluation;
        _root = root;
    }

    internal async Task<ImpactResult> RunAsync(ImpactQueryRequest request, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Path);
        var path = _root is null ? request.Path : _root.Resolve(request.Path);
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new PackageInputException($"no such file or directory: {request.Path}");
        var full = Path.GetFullPath(path);
        var isSolution = File.Exists(full) && full.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);
        var isProject = File.Exists(full) && full.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
        var hasProjects = isSolution || isProject
            || (Directory.Exists(full) && EnumerateProjects(full).Any());
        return hasProjects
            ? await RunWorkspaceAsync(request, full, cancellationToken)
            : await RunPackageAsync(request, full, cancellationToken);
    }

    private async Task<ImpactResult> RunPackageAsync(ImpactQueryRequest request, string full, CancellationToken cancellationToken) {
        var input = new PackageInput(full) {
            Language = PackageInput.CSharp,
            Framework = request.Framework,
            References = [.. request.References.Select(reference => _root is null ? reference : _root.Resolve(reference))],
            LangVersion = request.LangVersion,
            Defines = request.Defines,
            Within = _root,
        };
        var package = await ReviewCommandSupport.CSharpRequestAsync(input, cancellationToken);
        CSharpReferenceAnswer answer;
        try {
            answer = CSharpReviewQueries.References(package, request.Symbol, cancellationToken);
        }
        catch (SymbolNotFoundException missing) {
            return Empty(request, "package", full, "notFound", missing.Candidates, []);
        }
        catch (AmbiguousSymbolException ambiguous) {
            return Empty(request, "package", full, "ambiguous", ambiguous.Candidates, []);
        }
        var hits = answer.References;
        var mapped = hits.Select(hit => new ImpactReference(
            null, hit.File, hit.File, hit.Line, hit.Column, hit.EndLine, hit.EndColumn,
            hit.Kind, hit.Text, hit.Member, LooksLikeTest(hit.File, hit.Member, false))).ToList();
        return BuildPackageResult(request, answer, "package", full, mapped);
    }

    private async Task<ImpactResult> RunWorkspaceAsync(ImpactQueryRequest request, string full, CancellationToken cancellationToken) {
        var graph = await ProjectGraphLoader.LoadAsync(full, cancellationToken,
            allowProjectEvaluation: _allowProjectEvaluation,
            allowedPath: _root is null ? null : path => {
                try {
                    _root.Resolve(path);
                    return true;
                }
                catch (PackageInputException) {
                    return false;
                }
            });
        var hostCoverage = new List<CoverageLedgerEntry>();
        var nodes = new Dictionary<string, ProjectGraphNode>(StringComparer.Ordinal);
        foreach (var node in graph.Nodes) {
            nodes[node.RelativePath] = node;
            if (!node.Exists) {
                var outside = _root is not null && !Allowed(node.FullPath);
                hostCoverage.Add(new CoverageLedgerEntry(CoverageEntryKind.ReferenceUnresolved, node.RelativePath,
                    outside ? "outside-root" : "not-found"));
            }
            else if (node.NeedsEvaluation && !_allowProjectEvaluation && _root is not null) {
                hostCoverage.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "project-evaluation",
                    "not-allowed", node.RelativePath));
            }
        }
        foreach (var edge in graph.Missing) {
            if (!nodes.TryGetValue(edge.To, out var missingNode) || missingNode.Exists)
                hostCoverage.Add(new CoverageLedgerEntry(CoverageEntryKind.ReferenceUnresolved, edge.To, "not-found"));
        }

        var resolvedReferences = request.References.Select(reference => _root is null ? reference : _root.Resolve(reference)).ToList();
        var userReferencePaths = new List<string>();
        foreach (var reference in resolvedReferences) {
            if (!Directory.Exists(reference)) {
                userReferencePaths.Add(reference);
                continue;
            }
            foreach (var file in Directory.EnumerateFiles(reference, "*.dll", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal)) {
                if (!IsManaged(file))
                    continue;
                if (_root is null) {
                    userReferencePaths.Add(file);
                    continue;
                }
                try {
                    userReferencePaths.Add(_root.Resolve(file));
                }
                catch (PackageInputException) {
                    hostCoverage.Add(new CoverageLedgerEntry(CoverageEntryKind.ReferenceUnresolved, Path.GetFileName(file), "outside-root"));
                }
            }
        }
        var referencePaths = RuntimeAssemblies().Concat(userReferencePaths).ToList();
        if (request.Framework is not null)
            hostCoverage.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "framework", "not-evaluated"));
        var projects = new List<CSharpWorkspaceProject>();
        foreach (var node in graph.Nodes) {
            if (!node.Exists || (_root is not null && !Allowed(node.FullPath)))
                continue;
            var external = referencePaths.ToList();
            foreach (var rawReference in node.ExternalReferences) {
                if (_root is null) {
                    external.Add(rawReference);
                    continue;
                }
                try {
                    external.Add(_root.Resolve(rawReference));
                }
                catch (PackageInputException) {
                    hostCoverage.Add(new CoverageLedgerEntry(CoverageEntryKind.ReferenceUnresolved,
                        Path.GetFileName(rawReference), "outside-root"));
                }
            }
            external = external.Distinct(StringComparer.Ordinal).ToList();
            var documents = new List<CSharpWorkspaceDocument>();
            foreach (var document in node.CompileDocuments) {
                var relative = Path.GetRelativePath(graph.Root, document).Replace('\\', '/');
                if (_root is not null && !Allowed(document)) {
                    hostCoverage.Add(new CoverageLedgerEntry(CoverageEntryKind.Excluded, "document", "outside-root", relative));
                    continue;
                }
                documents.Add(new(relative, document));
            }
            var options = new Dictionary<string, string>(node.Options, StringComparer.Ordinal);
            if (request.LangVersion is not null)
                options["LangVersion"] = request.LangVersion;
            if (request.Defines.Count > 0) {
                var existing = options.TryGetValue("DefineConstants", out var value) && !string.IsNullOrWhiteSpace(value)
                    ? value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
                options["DefineConstants"] = string.Join(';', existing.Concat(request.Defines).Distinct(StringComparer.Ordinal));
            }
            projects.Add(new(
                node.RelativePath,
                node.FullPath,
                documents,
                external,
                node.ReferencePaths
                    .Select(reference => Path.GetRelativePath(graph.Root, reference).Replace('\\', '/'))
                    .Where(nodes.ContainsKey)
                    .ToList(),
                options));
        }
        var scopeKey = string.Join('\u001f', full, request.Framework ?? "", request.LangVersion ?? "",
            string.Join(';', request.Defines), string.Join(';', resolvedReferences));
        var fingerprint = Fingerprint(graph, projects, referencePaths);
        CSharpWorkspaceIndex index;
        lock (_gate) {
            if (_cache.TryGetValue(scopeKey, out var cached) && cached.Fingerprint == fingerprint) {
                index = cached.Index;
            }
            else {
                if (cached is not null)
                    cached.Index.Dispose();
                while (_cache.Count >= 4) {
                    var oldest = _cache.Keys.First();
                    _cache[oldest].Index.Dispose();
                    _cache.Remove(oldest);
                }
                index = new CSharpWorkspaceIndex(projects, cancellationToken);
                _cache[scopeKey] = new(fingerprint, index);
            }
        }
        CSharpReferenceAnswer answer;
        lock (_gate) {
            answer = index.Search(request.Symbol, cancellationToken);
        }
        var coverage = hostCoverage.Concat(answer.Coverage).ToList();
        if (answer.Status != "resolved") {
            var emptyAnswer = answer with { Coverage = new CoverageLedger(coverage).Entries };
            return Build(request, emptyAnswer, "workspace", graph.Root, graph, [], nodes, coverage);
        }
        var mapped = answer.References.Select(hit => MapHit(hit, graph, nodes)).ToList();
        return Build(request, answer, "workspace", graph.Root, graph, mapped, nodes, coverage);
    }

    private ImpactResult Build(
        ImpactQueryRequest request, CSharpReferenceAnswer answer, string mode, string root,
        ProjectGraph graph, IReadOnlyList<ImpactReference> mapped, Dictionary<string, ProjectGraphNode> nodes,
        IReadOnlyList<CoverageLedgerEntry> coverage) {
        var display = request.Callers ? mapped.Where(static hit => hit.Kind == "call").ToList() : mapped;
        var callers = mapped.Where(static hit => hit.Kind == "call").ToList();
        var tests = mapped.Where(static hit => hit.IsTest).ToList();
        var declarationHit = mapped.FirstOrDefault(static hit => hit.Kind is "declaration" or "declaration (metadata)");
        var declaration = declarationHit is null ? null : new ImpactDeclaration(
            declarationHit.Project, declarationHit.File, declarationHit.SolutionFile, declarationHit.Line, declarationHit.Column,
            declarationHit.EndLine, declarationHit.EndColumn, declarationHit.Kind, declarationHit.Member);
        var groups = Group(display);
        return new ImpactResult(
            request.Symbol,
            answer.Symbol,
            answer.SymbolKind,
            answer.Status,
            mode,
            root,
            answer.DeclaringProject,
            answer.DependentProjects,
            answer.Candidates,
            declaration,
            display,
            groups,
            callers,
            tests,
            new CoverageLedger(coverage).Entries);
    }

    private static ImpactResult BuildPackageResult(
        ImpactQueryRequest request, CSharpReferenceAnswer answer, string mode, string root, IReadOnlyList<ImpactReference> mapped) {
        var display = request.Callers ? mapped.Where(static hit => hit.Kind == "call").ToList() : mapped;
        var callers = mapped.Where(static hit => hit.Kind == "call").ToList();
        var tests = mapped.Where(static hit => hit.IsTest).ToList();
        var declarationHit = mapped.FirstOrDefault(static hit => hit.Kind is "declaration" or "declaration (metadata)");
        var declaration = declarationHit is null ? null : new ImpactDeclaration(
            null, declarationHit.File, declarationHit.SolutionFile, declarationHit.Line, declarationHit.Column,
            declarationHit.EndLine, declarationHit.EndColumn, declarationHit.Kind, declarationHit.Member);
        return new ImpactResult(
            request.Symbol, answer.Symbol, answer.SymbolKind, "resolved", mode, root, null, [], [], declaration,
            display, Group(display), callers, tests, []);
    }

    private static ImpactResult Empty(
        ImpactQueryRequest request, string mode, string root, string status, IReadOnlyList<string> candidates,
        IReadOnlyList<CoverageLedgerEntry> coverage) =>
        new(request.Symbol, request.Symbol, "", status, mode, root, null, [], candidates, null, [], [], [], [], coverage);

    private static IReadOnlyList<ImpactProjectGroup> Group(IReadOnlyList<ImpactReference> hits) =>
        [.. hits.GroupBy(hit => hit.Project ?? "", StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(project => new ImpactProjectGroup(
                project.Key,
                project.Any(static hit => hit.IsTest),
                [.. project.GroupBy(hit => hit.File, StringComparer.Ordinal)
                    .OrderBy(group => group.Key, StringComparer.Ordinal)
                    .Select(file => new ImpactFileGroup(
                        file.Key,
                        [.. file.GroupBy(hit => hit.Member ?? "", StringComparer.Ordinal)
                            .OrderBy(group => group.Key, StringComparer.Ordinal)
                            .Select(member => new ImpactMemberGroup(member.Key, [.. member.OrderBy(h => h.Line).ThenBy(h => h.Column).ThenBy(h => h.Kind, StringComparer.Ordinal)]))]))]))];

    private static ImpactReference MapHit(
        CSharpReferenceHit hit, ProjectGraph graph, Dictionary<string, ProjectGraphNode> nodes) {
        string? project = null;
        string? solutionFile = null;
        string file = hit.File;
        var isTest = LooksLikeTest(hit.File, hit.Member, false);
        if (hit.Project is { } projectName && nodes.TryGetValue(projectName, out var node)) {
            project = projectName;
            solutionFile = hit.File;
            var full = Path.GetFullPath(Path.Combine(graph.Root, hit.File.Replace('/', Path.DirectorySeparatorChar)));
            var directory = Path.GetDirectoryName(node.FullPath)!;
            file = Path.GetRelativePath(directory, full).Replace('\\', '/');
            isTest = LooksLikeTest(file, hit.Member, node.IsTest);
        }
        return new ImpactReference(project, file, solutionFile ?? hit.File, hit.Line, hit.Column, hit.EndLine, hit.EndColumn,
            hit.Kind, hit.Text, hit.Member, isTest);
    }

    private static bool LooksLikeTest(string file, string? member, bool testProject) {
        if (testProject)
            return true;
        var unified = file.Replace('\\', '/');
        var segments = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(static segment => segment.Equals("Tests", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("Test", StringComparison.OrdinalIgnoreCase)))
            return true;
        var name = segments.Length == 0 ? "" : segments[^1];
        if (name.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Test.cs", StringComparison.OrdinalIgnoreCase))
            return true;
        return member is not null && (member.Contains(".Tests.", StringComparison.Ordinal)
            || member.EndsWith("Tests", StringComparison.Ordinal));
    }

    private bool Allowed(string path) {
        if (_root is null)
            return true;
        try {
            _root.Resolve(path);
            return true;
        }
        catch (PackageInputException) {
            return false;
        }
    }

    private IReadOnlyList<string> RuntimeAssemblies() => _defaultAssemblies ??= PackageInput.DefaultAssemblies();

    private static bool IsManaged(string file) {
        try {
            using var stream = File.OpenRead(file);
            using var reader = new PEReader(stream);
            return reader.HasMetadata;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BadImageFormatException) {
            return false;
        }
    }

    private static string Fingerprint(ProjectGraph graph, IReadOnlyList<CSharpWorkspaceProject> projects, IReadOnlyList<string> references) {
        var text = new StringBuilder();
        text.Append(graph.Root).Append('\n');
        foreach (var project in projects.OrderBy(static project => project.Name, StringComparer.Ordinal)) {
            text.Append("project ").Append(project.Name).Append('\n');
            Stat(text, project.File);
            foreach (var key in project.Options.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                text.Append("  option ").Append(key.Key).Append('=').Append(key.Value).Append('\n');
            foreach (var reference in project.ProjectReferences.Order(StringComparer.Ordinal))
                text.Append("  ref ").Append(reference).Append('\n');
            foreach (var document in project.Documents.OrderBy(static document => document.File, StringComparer.Ordinal)) {
                text.Append("  doc ").Append(document.File).Append(' ');
                Stat(text, document.FullPath);
            }
        }
        foreach (var reference in references.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) {
            text.Append("ext ").Append(reference).Append(' ');
            Stat(text, reference);
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static void Stat(StringBuilder text, string path) {
        var info = new FileInfo(path);
        text.Append(info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "missing").Append('\n');
    }

    private static IEnumerable<string> EnumerateProjects(string directory) {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var current)) {
            IEnumerable<string> entries;
            try {
                entries = Directory.EnumerateFileSystemEntries(current);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                continue;
            }
            foreach (var entry in entries) {
                if (Directory.Exists(entry)) {
                    var name = Path.GetFileName(entry);
                    if (name is "bin" or "obj" or "node_modules" || name.StartsWith('.'))
                        continue;
                    pending.Push(entry);
                }
                else if (entry.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) {
                    yield return entry;
                }
            }
        }
    }
}
