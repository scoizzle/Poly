using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Poly.Diagnostics;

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
    string Sites = "all",
    bool IncludeTests = true);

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
    bool IsTest) {
    internal string? SourceLine { get; init; }
}

internal sealed record ImpactMemberGroup(string Member, IReadOnlyList<ImpactReference> References);
internal sealed record ImpactFileGroup(string File, IReadOnlyList<ImpactMemberGroup> Members);
internal sealed record ImpactProjectGroup(string Project, bool IsTest, IReadOnlyList<ImpactFileGroup> Files);

internal sealed record ImpactDeclaration(
    string? Project, string File, string? SolutionFile, int Line, int Column, int EndLine, int EndColumn, string Kind, string? Member) {
    internal string? SourceLine { get; init; }
}

internal sealed record ImpactScope(
    string Mode,
    string? Root,
    string Path,
    string? Framework,
    IReadOnlyList<string> Projects,
    IReadOnlyList<string> SkippedProjects,
    string? DeclaringProject,
    IReadOnlyList<string> SearchProjects);

internal sealed record ImpactResult(
    string Query,
    string Symbol,
    string SymbolKind,
    string Status,
    string? Reason,
    string Mode,
    string? Root,
    string? DeclaringProject,
    IReadOnlyList<string> DependentProjects,
    IReadOnlyList<string> Candidates,
    ImpactDeclaration? Declaration,
    IReadOnlyList<ImpactReference> References,
    IReadOnlyList<ImpactProjectGroup> Projects,
    IReadOnlyList<ImpactReference> Callers,
    IReadOnlyList<ImpactReference> Writes,
    IReadOnlyList<ImpactReference> Tests,
    bool TestsSkipped,
    IReadOnlyList<CoverageLedgerEntry> Coverage,
    ImpactScope Scope);

/// <summary>
/// The impact query behind <c>poly refs</c> and <c>poly_impact</c>: a package (file or loose directory) uses the
/// existing Roslyn package request; a solution, project or directory of projects loads the shared project graph and a
/// cached per-project workspace index, searches the declaring project's full dependent closure, and reports
/// declarations, grouped references, callers, tests, accessibility-filtered dependent projects and coverage.
/// </summary>
internal sealed class ImpactQueries {
    private readonly bool _allowProjectEvaluation;
    private readonly CodeRoot? _root;
    private readonly object _gate = new();
    private readonly Dictionary<string, CachedWorkspace> _cache = new(StringComparer.Ordinal);
    private long _cacheClock;
    private IReadOnlyList<string>? _defaultAssemblies;

    internal ImpactQueries(bool allowProjectEvaluation = false, CodeRoot? root = null) {
        _allowProjectEvaluation = allowProjectEvaluation;
        _root = root;
    }

    internal async Task<ImpactResult> RunAsync(ImpactQueryRequest request, CancellationToken cancellationToken = default) {
        using var span = PolyTracing.Start("query.impact");
        span?.SetTag("symbol", request.Symbol);
        span?.SetTag("path", request.Path);
        span?.SetTag("sites", request.Sites);
        span?.SetTag("includeTests", request.IncludeTests);
        try {
            var result = await RunCoreAsync(request, cancellationToken).ConfigureAwait(false);
            span?.SetTag("query", result.Query);
            span?.SetTag("mode", result.Mode);
            span?.SetTag("status", result.Status);
            span?.SetTag("references", result.References.Count);
            span?.SetTag("projects", result.Projects.Count);
            span?.SetTag("coverage.entries", result.Coverage.Count);
            span?.SetTag("project", result.DeclaringProject);
            if (span is not null && result.Status != "resolved")
                PolyTracing.RecordError(span, $"symbol {result.Status}");
            return result;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private async Task<ImpactResult> RunCoreAsync(ImpactQueryRequest request, CancellationToken cancellationToken) {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Path);
        var sites = string.IsNullOrWhiteSpace(request.Sites) ? "all" : request.Sites.Trim().ToLowerInvariant();
        if (sites is not ("all" or "callers" or "writes"))
            throw new PackageInputException($"unknown sites value '{request.Sites}'; use all, callers or writes.");
        request = request with { Sites = sites };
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
        IReadOnlyList<CoverageLedgerEntry> packageCoverage = request.IncludeTests
            ? []
            : [new CoverageLedgerEntry(CoverageEntryKind.Excluded, "tests", "includeTests=false")];
        CSharpReferenceAnswer answer;
        try {
            answer = CSharpReviewQueries.References(package, request.Symbol, cancellationToken);
        }
        catch (SymbolNotFoundException missing) {
            return Empty(request, "package", full, "notFound", missing.Candidates, packageCoverage);
        }
        catch (AmbiguousSymbolException ambiguous) {
            return Empty(request, "package", full, "ambiguous", ambiguous.Candidates, packageCoverage);
        }
        var hits = answer.References;
        var lineCache = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var mapped = hits.Select(hit => new ImpactReference(
            null, hit.File, hit.File, hit.Line, hit.Column, hit.EndLine, hit.EndColumn,
            hit.Kind, hit.Text, hit.Member, LooksLikeTest(hit.File, hit.Member, false)) {
            SourceLine = SourceLineAt(Path.Combine(package.Root, hit.File), hit.Line, lineCache),
        }).ToList();
        return BuildPackageResult(request, answer, "package", full, mapped, packageCoverage);
    }

    private sealed record WatchedFile(string Path, long Length, long Ticks);
    private sealed record WatchedDirectory(string Path, long Ticks);

    private sealed class CachedWorkspace(
        string fingerprint,
        CSharpWorkspaceIndex index,
        ProjectGraph graph,
        IReadOnlyList<CoverageLedgerEntry> hostCoverage,
        IReadOnlyList<WatchedFile> files,
        IReadOnlyList<WatchedDirectory> directories,
        int projectCount,
        int documentCount) {
        private readonly object _leaseGate = new();
        private int _leases = 1;
        private bool _retired;

        internal string Fingerprint { get; } = fingerprint;
        internal CSharpWorkspaceIndex Index { get; } = index;
        internal ProjectGraph Graph { get; } = graph;
        internal IReadOnlyList<CoverageLedgerEntry> HostCoverage { get; } = hostCoverage;
        internal int ProjectCount { get; } = projectCount;
        internal int DocumentCount { get; } = documentCount;
        internal long LastUsed { get; set; }

        internal bool Unchanged() {
            foreach (var file in files) {
                var info = new FileInfo(file.Path);
                var (length, ticks) = info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : (-1L, -1L);
                if (length != file.Length || ticks != file.Ticks)
                    return false;
            }
            foreach (var directory in directories) {
                var info = new DirectoryInfo(directory.Path);
                if (!info.Exists || info.LastWriteTimeUtc.Ticks != directory.Ticks)
                    return false;
            }
            return true;
        }

        internal bool TryAcquire() {
            lock (_leaseGate) {
                if (_retired || _leases <= 0)
                    return false;
                _leases++;
                return true;
            }
        }

        internal void Retire() {
            lock (_leaseGate) {
                if (_retired)
                    return;
                _retired = true;
                ReleaseCore();
            }
        }

        internal void Release() {
            lock (_leaseGate)
                ReleaseCore();
        }

        private void ReleaseCore() {
            if (--_leases != 0)
                return;
            Index.Dispose();
        }
    }

    private async Task<ImpactResult> RunWorkspaceAsync(ImpactQueryRequest request, string full, CancellationToken cancellationToken) {
        using var span = PolyTracing.Start("query.impact.workspace");
        span?.SetTag("path", full);
        span?.SetTag("symbol", request.Symbol);
        var resolvedReferences = request.References.Select(reference => _root is null ? reference : _root.Resolve(reference)).ToList();
        var scopeKey = string.Join('\u001f', full, request.Framework ?? "", request.LangVersion ?? "",
            string.Join(';', request.Defines), string.Join(';', resolvedReferences),
            request.IncludeTests ? "tests" : "no-tests");
        CachedWorkspace? cached = null;
        lock (_gate) {
            if (_cache.TryGetValue(scopeKey, out var existing)) {
                if (existing.Unchanged() && existing.TryAcquire()) {
                    existing.LastUsed = ++_cacheClock;
                    cached = existing;
                }
                else {
                    _cache.Remove(scopeKey);
                    existing.Retire();
                }
            }
        }
        if (cached is not null) {
            span?.SetTag("cached", true);
            span?.SetTag("projects", cached.ProjectCount);
            span?.SetTag("documents", cached.DocumentCount);
            try {
                return SearchWorkspace(request, cached, cancellationToken);
            }
            finally {
                cached.Release();
            }
        }
        span?.SetTag("cached", false);

        var files = new List<WatchedFile>();
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        void WatchFile(string path) {
            if (!seenFiles.Add(path))
                return;
            var info = new FileInfo(path);
            files.Add(info.Exists ? new(path, info.Length, info.LastWriteTimeUtc.Ticks) : new(path, -1, -1));
        }
        if (File.Exists(full))
            WatchFile(full);

        var directories = new List<WatchedDirectory>();
        var seenDirectories = new HashSet<string>(StringComparer.Ordinal);
        var traversedDirectories = new HashSet<string>(StringComparer.Ordinal);
        void WatchDirectories(string root) {
            var pending = new Stack<string>();
            if (Directory.Exists(root))
                pending.Push(Path.GetFullPath(root));
            while (pending.TryPop(out var current)) {
                if (!traversedDirectories.Add(current))
                    continue;
                DirectoryInfo info;
                try {
                    info = new DirectoryInfo(current);
                    if (!info.Exists)
                        continue;
                    if (seenDirectories.Add(current))
                        directories.Add(new(current, info.LastWriteTimeUtc.Ticks));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                    continue;
                }
                IEnumerable<string> entries;
                try {
                    entries = Directory.EnumerateDirectories(current);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                    continue;
                }
                foreach (var entry in entries) {
                    var name = Path.GetFileName(entry);
                    if (name is "bin" or "obj" or "node_modules" || name.StartsWith('.'))
                        continue;
                    pending.Push(entry);
                }
            }
        }
        void WatchDirectorySnapshot(ProjectGraphDirectory directory) {
            if (seenDirectories.Add(directory.Path))
                directories.Add(new WatchedDirectory(directory.Path, directory.Ticks));
        }
        if (Directory.Exists(full))
            WatchDirectories(full);
        else if (File.Exists(full))
            WatchDirectories(Path.GetDirectoryName(full)!);
        foreach (var reference in resolvedReferences) {
            if (Directory.Exists(reference))
                WatchDirectories(reference);
        }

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
        var watchedExtraFiles = new List<string>();
        var skippedTestProjects = new List<string>();
        foreach (var node in graph.Nodes) {
            if (!node.Exists || (_root is not null && !Allowed(node.FullPath)))
                continue;
            if (!request.IncludeTests && node.IsTest) {
                skippedTestProjects.Add(node.RelativePath);
                continue;
            }
            var external = referencePaths.ToList();
            foreach (var rawReference in node.ExternalReferences) {
                if (_root is null) {
                    external.Add(rawReference);
                    watchedExtraFiles.Add(rawReference);
                    continue;
                }
                try {
                    var resolved = _root.Resolve(rawReference);
                    external.Add(resolved);
                    watchedExtraFiles.Add(resolved);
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
                options) {
                InternalsVisibleTo = node.InternalsVisibleTo,
                AccessibilityUncertain = !node.SettingsComplete,
            });
        }
        if (!request.IncludeTests) {
            if (skippedTestProjects.Count == 0) {
                hostCoverage.Add(new CoverageLedgerEntry(CoverageEntryKind.Excluded, "tests", "includeTests=false"));
            }
            else {
                foreach (var skippedProject in skippedTestProjects)
                    hostCoverage.Add(new CoverageLedgerEntry(CoverageEntryKind.Excluded, "tests", "includeTests=false", skippedProject));
            }
        }

        void WatchSnapshot(ProjectGraphFile file) {
            if (!seenFiles.Add(file.Path))
                return;
            files.Add(new WatchedFile(file.Path, file.Length, file.Ticks));
        }
        foreach (var node in graph.Nodes) {
            foreach (var buildFile in node.BuildFiles)
                WatchSnapshot(buildFile);
            foreach (var buildDirectory in node.BuildDirectories)
                WatchDirectorySnapshot(buildDirectory);
            WatchFile(node.FullPath);
        }
        foreach (var project in projects) {
            WatchFile(project.File);
            foreach (var document in project.Documents)
                WatchFile(document.FullPath);
        }
        foreach (var path in resolvedReferences)
            WatchFile(path);
        foreach (var path in userReferencePaths)
            WatchFile(path);
        foreach (var path in watchedExtraFiles)
            WatchFile(path);
        WatchDirectories(graph.Root);
        foreach (var node in graph.Nodes) {
            if (node.Exists)
                WatchDirectories(Path.GetDirectoryName(node.FullPath)!);
        }
        foreach (var reference in resolvedReferences) {
            if (Directory.Exists(reference))
                WatchDirectories(reference);
        }

        var fingerprint = Fingerprint(graph, projects, referencePaths);
        span?.SetTag("projects", projects.Count);
        span?.SetTag("documents", projects.Sum(static project => project.Documents.Count));
        var index = new CSharpWorkspaceIndex(projects, cancellationToken);
        var candidate = new CachedWorkspace(
            fingerprint, index, graph, hostCoverage, files, directories,
            projects.Count, projects.Sum(static project => project.Documents.Count));
        CachedWorkspace selected;
        lock (_gate) {
            if (_cache.TryGetValue(scopeKey, out var existing)) {
                if (existing.Fingerprint == fingerprint && existing.Unchanged() && existing.TryAcquire()) {
                    existing.LastUsed = ++_cacheClock;
                    candidate.Retire();
                    selected = existing;
                }
                else {
                    _cache.Remove(scopeKey);
                    existing.Retire();
                    selected = StoreWorkspace(scopeKey, candidate);
                }
            }
            else {
                selected = StoreWorkspace(scopeKey, candidate);
            }
        }
        try {
            return SearchWorkspace(request, selected, cancellationToken);
        }
        finally {
            selected.Release();
        }

        CachedWorkspace StoreWorkspace(string key, CachedWorkspace workspace) {
            const int MaxCachedWorkspaces = 4;
            const int MaxCachedDocuments = 8_000;
            while (_cache.Count > 0 && (_cache.Count >= MaxCachedWorkspaces
                || _cache.Values.Sum(static entry => (long)entry.DocumentCount) + workspace.DocumentCount > MaxCachedDocuments)) {
                var oldest = _cache.MinBy(static entry => entry.Value.LastUsed).Key;
                var evicted = _cache[oldest];
                _cache.Remove(oldest);
                evicted.Retire();
            }
            workspace.LastUsed = ++_cacheClock;
            _cache[key] = workspace;
            workspace.TryAcquire();
            return workspace;
        }
    }

    private ImpactResult SearchWorkspace(ImpactQueryRequest request, CachedWorkspace cached, CancellationToken cancellationToken) {
        var activeGraph = cached.Graph;
        var activeNodes = activeGraph.Nodes.ToDictionary(static node => node.RelativePath, StringComparer.Ordinal);
        var activeCoverage = cached.HostCoverage;
        CSharpReferenceAnswer answer;
        lock (_gate) {
            answer = cached.Index.Search(request.Symbol, cancellationToken);
        }
        var coverage = activeCoverage.Concat(answer.Coverage).ToList();
        List<string> skippedProjects = request.IncludeTests
            ? []
            : activeGraph.Nodes.Where(node => node.Exists && node.IsTest && Allowed(node.FullPath))
                .Select(static node => node.RelativePath).Order(StringComparer.Ordinal).ToList();
        var projects = activeGraph.Nodes.Where(node => node.Exists && (request.IncludeTests || !node.IsTest) && Allowed(node.FullPath))
            .Select(static node => node.RelativePath).Order(StringComparer.Ordinal).ToList();
        var searchProjects = SearchProjectsFor(activeGraph, answer.DeclaringProject, projects);
        var scope = new ImpactScope("workspace", activeGraph.Root, request.Path, request.Framework,
            projects, skippedProjects, answer.DeclaringProject, searchProjects);
        if (answer.Status != "resolved") {
            var emptyAnswer = answer with { Coverage = new CoverageLedger(coverage).Entries };
            return Build(request, emptyAnswer, "workspace", activeGraph.Root, activeGraph, [], activeNodes, coverage, scope);
        }
        var lineCache = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var mapped = answer.References.Select(hit => MapHit(hit, activeGraph, activeNodes, lineCache)).ToList();
        return Build(request, answer, "workspace", activeGraph.Root, activeGraph, mapped, activeNodes, coverage, scope);
    }

    private ImpactResult Build(
        ImpactQueryRequest request, CSharpReferenceAnswer answer, string mode, string root,
        ProjectGraph graph, IReadOnlyList<ImpactReference> mapped, Dictionary<string, ProjectGraphNode> nodes,
        IReadOnlyList<CoverageLedgerEntry> coverage, ImpactScope scope) {
        var display = DisplayFor(request, mapped);
        var callers = mapped.Where(static hit => hit.Kind == "call").ToList();
        var writes = mapped.Where(static hit => hit.Kind == "write").ToList();
        var tests = mapped.Where(static hit => hit.IsTest).ToList();
        var declarationHit = mapped.FirstOrDefault(static hit => hit.Kind is "declaration" or "declaration (metadata)");
        var declaration = declarationHit is null ? null : new ImpactDeclaration(
            declarationHit.Project, declarationHit.File, declarationHit.SolutionFile, declarationHit.Line, declarationHit.Column,
            declarationHit.EndLine, declarationHit.EndColumn, declarationHit.Kind, declarationHit.Member) {
            SourceLine = declarationHit.SourceLine,
        };
        var groups = Group(display);
        return new ImpactResult(
            request.Symbol,
            answer.Symbol,
            answer.SymbolKind,
            answer.Status,
            ReasonFor(answer.Status),
            mode,
            root,
            answer.DeclaringProject,
            answer.DependentProjects,
            answer.Candidates,
            declaration,
            display,
            groups,
            callers,
            writes,
            tests,
            !request.IncludeTests,
            new CoverageLedger(coverage).Entries,
            scope);
    }

    private static ImpactResult BuildPackageResult(
        ImpactQueryRequest request, CSharpReferenceAnswer answer, string mode, string root, IReadOnlyList<ImpactReference> mapped,
        IReadOnlyList<CoverageLedgerEntry> coverage) {
        IReadOnlyList<ImpactReference> visible = request.IncludeTests ? mapped : [.. mapped.Where(static hit => !hit.IsTest)];
        var display = DisplayFor(request, visible);
        var callers = visible.Where(static hit => hit.Kind == "call").ToList();
        var writes = visible.Where(static hit => hit.Kind == "write").ToList();
        var tests = visible.Where(static hit => hit.IsTest).ToList();
        var declarationHit = mapped.FirstOrDefault(static hit => hit.Kind is "declaration" or "declaration (metadata)");
        var declaration = declarationHit is null ? null : new ImpactDeclaration(
            null, declarationHit.File, declarationHit.SolutionFile, declarationHit.Line, declarationHit.Column,
            declarationHit.EndLine, declarationHit.EndColumn, declarationHit.Kind, declarationHit.Member) {
            SourceLine = declarationHit.SourceLine,
        };
        var scope = new ImpactScope(mode, root, request.Path, request.Framework, [], [], null, []);
        return new ImpactResult(
            request.Symbol, answer.Symbol, answer.SymbolKind, "resolved", null, mode, root, null, [], [], declaration,
            display, Group(display), callers, writes, tests, !request.IncludeTests,
            new CoverageLedger(coverage).Entries, scope);
    }

    private static ImpactResult Empty(
        ImpactQueryRequest request, string mode, string root, string status, IReadOnlyList<string> candidates,
        IReadOnlyList<CoverageLedgerEntry> coverage) {
        var scope = new ImpactScope(mode, root, request.Path, request.Framework, [], [], null, []);
        return new(request.Symbol, request.Symbol, "", status, ReasonFor(status), mode, root, null, [], candidates, null,
            [], [], [], [], [], !request.IncludeTests, new CoverageLedger(coverage).Entries, scope);
    }

    private static IReadOnlyList<string> SearchProjectsFor(
        ProjectGraph graph, string? declaringProject, IReadOnlyList<string> available) {
        if (declaringProject is null || !available.Contains(declaringProject, StringComparer.Ordinal))
            return available;
        var availableSet = available.ToHashSet(StringComparer.Ordinal);
        var dependents = graph.Edges
            .Where(edge => availableSet.Contains(edge.From) && availableSet.Contains(edge.To))
            .GroupBy(static edge => edge.To, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Select(static edge => edge.From).ToList(), StringComparer.Ordinal);
        var searched = new List<string>();
        var queue = new Queue<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { declaringProject };
        queue.Enqueue(declaringProject);
        while (queue.TryDequeue(out var current)) {
            searched.Add(current);
            if (!dependents.TryGetValue(current, out var next))
                continue;
            foreach (var dependent in next) {
                if (seen.Add(dependent))
                    queue.Enqueue(dependent);
            }
        }
        return searched.Order(StringComparer.Ordinal).ToList();
    }

    private static IReadOnlyList<ImpactReference> DisplayFor(ImpactQueryRequest request, IReadOnlyList<ImpactReference> mapped) =>
        request.Sites switch {
            "callers" => mapped.Where(static hit => hit.Kind == "call").ToList(),
            "writes" => mapped.Where(static hit => hit.Kind == "write").ToList(),
            _ => mapped,
        };

    private static string? ReasonFor(string status) => status switch {
        "notFound" => "noDeclaration",
        "unresolved" => "textMatchUnbound",
        "ambiguous" => "ambiguousName",
        _ => null,
    };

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
        CSharpReferenceHit hit, ProjectGraph graph, Dictionary<string, ProjectGraphNode> nodes,
        Dictionary<string, string[]> lineCache) {
        string? project = null;
        string? solutionFile = null;
        string file = hit.File;
        string? sourceLine = null;
        var isTest = LooksLikeTest(hit.File, hit.Member, false);
        if (hit.Project is { } projectName && nodes.TryGetValue(projectName, out var node)) {
            project = projectName;
            solutionFile = hit.File;
            var full = Path.GetFullPath(Path.Combine(graph.Root, hit.File.Replace('/', Path.DirectorySeparatorChar)));
            var directory = Path.GetDirectoryName(node.FullPath)!;
            file = Path.GetRelativePath(directory, full).Replace('\\', '/');
            isTest = LooksLikeTest(file, hit.Member, node.IsTest);
            sourceLine = SourceLineAt(full, hit.Line, lineCache);
        }
        return new ImpactReference(project, file, solutionFile ?? hit.File, hit.Line, hit.Column, hit.EndLine, hit.EndColumn,
            hit.Kind, hit.Text, hit.Member, isTest) {
            SourceLine = sourceLine,
        };
    }

    private static string? SourceLineAt(string fullPath, int line, Dictionary<string, string[]> cache) {
        if (line <= 0)
            return null;
        if (!cache.TryGetValue(fullPath, out var lines)) {
            try {
                lines = File.ReadAllLines(fullPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                lines = [];
            }
            cache[fullPath] = lines;
        }
        return line <= lines.Length ? lines[line - 1].Trim() : null;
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
            foreach (var friend in project.InternalsVisibleTo.Order(StringComparer.Ordinal))
                text.Append("  friend ").Append(friend).Append('\n');
            if (project.AccessibilityUncertain)
                text.Append("  accessibility-uncertain\n");
            foreach (var document in project.Documents.OrderBy(static document => document.File, StringComparer.Ordinal)) {
                text.Append("  doc ").Append(document.File).Append(' ');
                Stat(text, document.FullPath);
            }
        }
        foreach (var node in graph.Nodes.OrderBy(static node => node.RelativePath, StringComparer.Ordinal)) {
            foreach (var buildFile in node.BuildFiles.OrderBy(static file => file.Path, StringComparer.Ordinal))
                text.Append("  build ").Append(buildFile.Path).Append(' ').Append(buildFile.Length).Append(':').Append(buildFile.Ticks).Append('\n');
            foreach (var buildDirectory in node.BuildDirectories.OrderBy(static directory => directory.Path, StringComparer.Ordinal))
                text.Append("  builddir ").Append(buildDirectory.Path).Append(' ').Append(buildDirectory.Ticks).Append('\n');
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
