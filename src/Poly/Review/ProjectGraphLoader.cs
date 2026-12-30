using System.IO.Enumeration;
using System.Xml;
using System.Xml.Linq;
using Poly.Diagnostics;

using Poly.Hosting.Conversions;

namespace Poly.Hosting.Review;

internal sealed record ProjectGraphFile(string Path, long Length, long Ticks);

internal sealed record ProjectGraphDirectory(string Path, long Ticks);

internal sealed record ProjectGraphNode(
    string FullPath,
    string RelativePath,
    string Name,
    bool Exists,
    IReadOnlyList<string> ReferencePaths,
    IReadOnlyList<string> CompileDocuments,
    bool IsTest,
    IReadOnlyDictionary<string, string> Options,
    IReadOnlyList<string> ExternalReferences,
    IReadOnlyList<string> InternalsVisibleTo,
    bool NeedsEvaluation,
    bool EvaluationAllowed,
    IReadOnlyList<ProjectGraphFile> BuildFiles,
    IReadOnlyList<ProjectGraphDirectory> BuildDirectories,
    bool SettingsComplete);

internal sealed record ProjectGraphEdge(string From, string To, bool Exists);

internal sealed record ProjectGraph(
    string Root,
    IReadOnlyList<ProjectGraphNode> Nodes,
    IReadOnlyList<ProjectGraphEdge> Edges,
    IReadOnlyList<string> Unreferenced,
    IReadOnlyList<ProjectGraphEdge> Missing);

/// <summary>The one .slnx/.csproj/directory project graph reader shared by <c>poly graph</c> and <c>poly refs</c>.</summary>
internal static class ProjectGraphLoader {
    private static readonly string[] _sdkUsings = [
        "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading",
        "System.Threading.Tasks",
    ];

    internal static async Task<ProjectGraph> LoadAsync(
        string path, CancellationToken cancellationToken, bool allowProjectEvaluation = true, Func<string, bool>? allowedPath = null) {
        using var span = PolyTracing.Start("query.graph");
        span?.SetTag("path", path);
        span?.SetTag("allow_project_eval", allowProjectEvaluation);
        try {
            var graph = await LoadCoreAsync(path, cancellationToken, allowProjectEvaluation, allowedPath).ConfigureAwait(false);
            span?.SetTag("project", graph.Root);
            span?.SetTag("projects", graph.Nodes.Count);
            span?.SetTag("edges", graph.Edges.Count);
            span?.SetTag("unreferenced", graph.Unreferenced.Count);
            span?.SetTag("missing", graph.Missing.Count);
            return graph;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private static async Task<ProjectGraph> LoadCoreAsync(
        string path, CancellationToken cancellationToken, bool allowProjectEvaluation, Func<string, bool>? allowedPath) {
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new PackageInputException($"no such file or directory: {path}");
        var full = Path.GetFullPath(path);
        var root = Directory.Exists(full) ? full : Path.GetDirectoryName(full)!;
        var cache = new Dictionary<string, ProjectGraphNode>(StringComparer.Ordinal);
        var stamps = new Dictionary<string, ProjectGraphFile>(StringComparer.Ordinal);
        ProjectGraphFile Stamp(string file) {
            if (stamps.TryGetValue(file, out var existing))
                return existing;
            var info = new FileInfo(file);
            var stamp = info.Exists ? new ProjectGraphFile(file, info.Length, info.LastWriteTimeUtc.Ticks) : new ProjectGraphFile(file, -1, -1);
            stamps[file] = stamp;
            return stamp;
        }
        var listed = new List<string>();
        var isProject = File.Exists(full) && full.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);

        if (Directory.Exists(full)) {
            listed.AddRange(EnumerateProjects(full));
        }
        else if (full.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)) {
            Stamp(full);
            foreach (var project in ParseSolution(full))
                listed.Add(project);
        }
        else if (isProject) {
            await AddClosureAsync(full, cancellationToken);
        }
        else {
            throw new PackageInputException($"not a .slnx file, a .csproj file or a directory: {path}");
        }

        var ordered = listed.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal)
            .OrderBy(pathValue => Relative(root, pathValue), StringComparer.Ordinal)
            .ToList();
        foreach (var project in ordered) {
            if (cache.ContainsKey(project) || !File.Exists(project))
                continue;
            await AddClosureAsync(project, cancellationToken);
        }
        if (isProject && cache.Count > 0)
            root = CommonDirectory(cache.Keys);
        var nodes = ordered.Concat(cache.Keys).Distinct(StringComparer.Ordinal)
            .Select(project => cache.TryGetValue(project, out var node)
                ? node with { RelativePath = Relative(root, node.FullPath) }
                : new ProjectGraphNode(project, Relative(root, project), Path.GetFileNameWithoutExtension(project), false,
                    [], [], false, new Dictionary<string, string>(), [], [], false, allowProjectEvaluation, [], [], true))
            .OrderBy(node => node.RelativePath, StringComparer.Ordinal)
            .ToList();
        var edges = nodes
            .SelectMany(node => node.ReferencePaths
                .Where(reference => !string.Equals(reference, node.FullPath, StringComparison.Ordinal))
                .Select(reference => new ProjectGraphEdge(node.RelativePath, Relative(root, reference),
                    File.Exists(reference) && (allowedPath is null || allowedPath(reference)))))
            .DistinctBy(edge => (edge.From, edge.To))
            .OrderBy(edge => edge.From, StringComparer.Ordinal)
            .ThenBy(edge => edge.To, StringComparer.Ordinal)
            .ToList();
        var incoming = edges.GroupBy(edge => edge.To, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var unreferenced = nodes
            .Where(node => !incoming.ContainsKey(node.RelativePath))
            .Select(node => node.RelativePath)
            .Order(StringComparer.Ordinal)
            .ToList();
        var missing = edges.Where(static edge => !edge.Exists).ToList();
        return new(root, nodes, edges, unreferenced, missing);

        async Task AddClosureAsync(string project, CancellationToken token) {
            var pending = new Queue<string>();
            pending.Enqueue(Path.GetFullPath(project));
            while (pending.TryDequeue(out var current)) {
                token.ThrowIfCancellationRequested();
                if (cache.ContainsKey(current))
                    continue;
                if (allowedPath is not null && !allowedPath(current)) {
                    cache[current] = new ProjectGraphNode(current, Relative(root, current), Path.GetFileNameWithoutExtension(current),
                        false, [], [], false, new Dictionary<string, string>(), [], [], false, allowProjectEvaluation, [], [], true);
                    continue;
                }
                var exists = File.Exists(current);
                if (exists)
                    Stamp(current);
                var directories = new Dictionary<string, ProjectGraphDirectory>(StringComparer.Ordinal);
                ProjectGraphDirectory StampDirectory(string directory) {
                    var fullDirectory = Path.GetFullPath(directory);
                    if (directories.TryGetValue(fullDirectory, out var recorded))
                        return recorded;
                    DirectoryInfo info;
                    try {
                        info = new DirectoryInfo(fullDirectory);
                        recorded = new ProjectGraphDirectory(fullDirectory, info.Exists ? info.LastWriteTimeUtc.Ticks : -1L);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                        recorded = new ProjectGraphDirectory(fullDirectory, -1L);
                    }
                    directories[fullDirectory] = recorded;
                    return recorded;
                }
                if (exists)
                    StampDirectory(Path.GetDirectoryName(current)!);
                var needsEvaluation = exists && NeedsMSBuildEvaluation(current);
                IReadOnlyList<string> references = [];
                if (exists && !needsEvaluation)
                    references = ReadProjectReferences(current);
                else if (exists && needsEvaluation && allowProjectEvaluation)
                    references = await ProjectEvaluation.ProjectReferencesAsync(current, token);
                else if (exists)
                    references = ReadProjectReferences(current);
                var details = exists
                    ? ReadProjectDetails(current, references, needsEvaluation, allowProjectEvaluation, Stamp, StampDirectory, allowedPath)
                    : Details.Empty;
                cache[current] = new(
                    current, Relative(root, current), Path.GetFileNameWithoutExtension(current), exists, references,
                    details.Documents, details.IsTest, details.Options, details.ExternalReferences,
                    details.InternalsVisibleTo, needsEvaluation, allowProjectEvaluation, details.BuildFiles,
                    directories.Values.ToList(), details.SettingsComplete);
                foreach (var reference in references)
                    pending.Enqueue(reference);
            }
        }
    }

    private sealed record Details(
        IReadOnlyList<string> Documents,
        bool IsTest,
        IReadOnlyDictionary<string, string> Options,
        IReadOnlyList<string> ExternalReferences,
        IReadOnlyList<string> InternalsVisibleTo,
        IReadOnlyList<ProjectGraphFile> BuildFiles,
        bool SettingsComplete) {
        internal static Details Empty { get; } = new([], false, new Dictionary<string, string>(), [], [], [], false);
    }

    private static Details ReadProjectDetails(
        string projectPath, IReadOnlyList<string> references, bool needsEvaluation, bool allowProjectEvaluation,
        Func<string, ProjectGraphFile> stamp, Func<string, ProjectGraphDirectory> stampDirectory, Func<string, bool>? allowedPath) {
        XDocument document;
        try {
            document = LoadXml(projectPath);
        }
        catch (PackageInputException) {
            return Details.Empty with { BuildFiles = [stamp(Path.GetFullPath(projectPath))] };
        }
        var directory = Path.GetDirectoryName(projectPath)!;
        RecordDirectoryTree(directory, stampDirectory);
        var settings = ReadReachabilitySettings(projectPath, stamp, stampDirectory, allowedPath);
        string Property(string name) => document.Descendants()
            .Where(element => element.Name.LocalName == name && element.Parent?.Name.LocalName == "PropertyGroup")
            .FirstOrDefault(element => !HasCondition(element))?.Value.Trim() ?? "";
        static bool HasCondition(XElement element) =>
            element.Attributes().Any(static attribute => attribute.Name.LocalName == "Condition")
            || element.Ancestors().Any(static ancestor => ancestor.Name.LocalName == "PropertyGroup"
                && ancestor.Attributes().Any(static attribute => attribute.Name.LocalName == "Condition"));

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        void AddOption(string key, string? value) {
            if (!string.IsNullOrWhiteSpace(value))
                options[key] = value!;
        }
        AddOption("LangVersion", Property("LangVersion"));
        AddOption("DefineConstants", ContainsVariable(Property("DefineConstants")) ? null : Property("DefineConstants"));
        AddOption("Nullable", Property("Nullable"));
        AddOption("RootNamespace", Property("RootNamespace"));
        AddOption("AssemblyName", settings.AssemblyName ?? Property("AssemblyName"));
        var outputType = Property("OutputType").ToLowerInvariant();
        if (outputType is "exe" or "winexe")
            AddOption("OutputKind", "exe");
        else if (outputType == "library")
            AddOption("OutputKind", "library");

        var implicitUsings = string.Equals(Property("ImplicitUsings"), "enable", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Property("ImplicitUsings"), "true", StringComparison.OrdinalIgnoreCase);
        var usings = new List<string>();
        foreach (var item in document.Descendants().Where(static element => element.Name.LocalName == "Using")) {
            foreach (var usingName in (item.Attribute("Include")?.Value ?? "")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                var text = PackageInput.GlobalUsing(usingName, ChildValue(item, "Static"), ChildValue(item, "Alias"));
                if (text.AsSpan().IndexOfAny("$@%") < 0)
                    usings.Add(text);
            }
        }
        var globalUsings = string.Join(';', (implicitUsings ? _sdkUsings : [])
            .Concat(usings).DistinctBy(static text => text.Split('=')[0]));
        AddOption("GlobalUsings", globalUsings);

        var internalsVisibleTo = settings.InternalsVisibleTo;

        var external = new List<string>();
        foreach (var reference in document.Descendants().Where(static element => element.Name.LocalName == "Reference")) {
            var hint = ChildValue(reference, "HintPath");
            if (!string.IsNullOrWhiteSpace(hint) && !ContainsVariable(hint)) {
                var fullPath = Path.GetFullPath(Path.Combine(directory, Unify(hint!)));
                external.Add(fullPath);
            }
        }

        var docs = new List<string>();
        var enableDefault = !string.Equals(Property("EnableDefaultCompileItems"), "false", StringComparison.OrdinalIgnoreCase);
        if (enableDefault)
            docs.AddRange(DefaultCompileFiles(directory));
        var removes = new List<string>();
        foreach (var item in document.Descendants().Where(static element => element.Name.LocalName == "Compile")) {
            var include = item.Attribute("Include")?.Value;
            var remove = item.Attribute("Remove")?.Value ?? item.Attribute("Exclude")?.Value;
            if (!string.IsNullOrWhiteSpace(include) && !ContainsVariable(include!))
                docs.AddRange(ExpandCompilePattern(directory, include!, allowMissing: true, stampDirectory));
            if (!string.IsNullOrWhiteSpace(remove))
                removes.AddRange(ExpandCompilePattern(directory, remove!, allowMissing: false, stampDirectory));
        }
        var removed = removes.ToHashSet(StringComparer.Ordinal);
        var compile = docs.Where(path => !removed.Contains(path)).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToList();

        var name = Path.GetFileNameWithoutExtension(projectPath);
        var isTest = string.Equals(Property("IsTestProject"), "true", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Test", StringComparison.OrdinalIgnoreCase)
            || name.Contains(".Tests", StringComparison.OrdinalIgnoreCase)
            || document.Descendants().Where(static element => element.Name.LocalName == "PackageReference")
                .Select(static element => element.Attribute("Include")?.Value ?? "")
                .Any(static package => package.StartsWith("TUnit", StringComparison.OrdinalIgnoreCase)
                    || package.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)
                    || package.StartsWith("NUnit", StringComparison.OrdinalIgnoreCase)
                    || package.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase)
                    || package.StartsWith("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase));
        return new Details(compile, isTest, options, external,
            internalsVisibleTo.Distinct(StringComparer.Ordinal).ToList(), settings.Files, settings.Complete);
    }

    private sealed record ReachabilitySettings(
        string? AssemblyName,
        IReadOnlyList<string> InternalsVisibleTo,
        IReadOnlyList<ProjectGraphFile> Files,
        bool Complete);

    private static ReachabilitySettings ReadReachabilitySettings(
        string projectPath, Func<string, ProjectGraphFile> stamp, Func<string, ProjectGraphDirectory> stampDirectory,
        Func<string, bool>? allowedPath) {
        var reader = new BuildSettingsReader(Path.GetFullPath(projectPath), stamp, stampDirectory, allowedPath);
        return reader.Read();
    }

    private static void RecordDirectoryTree(string root, Func<string, ProjectGraphDirectory> stampDirectory) {
        var pending = new Stack<string>();
        if (Directory.Exists(root))
            pending.Push(Path.GetFullPath(root));
        while (pending.TryPop(out var current)) {
            stampDirectory(current);
            IEnumerable<string> entries;
            try {
                entries = Directory.EnumerateDirectories(current);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                continue;
            }
            foreach (var entry in entries) {
                if (IsExcludedDirectory(Path.GetFileName(entry)))
                    continue;
                pending.Push(entry);
            }
        }
    }

    private sealed class BuildSettingsReader(
        string projectPath, Func<string, ProjectGraphFile> stamp, Func<string, ProjectGraphDirectory> stampDirectory,
        Func<string, bool>? allowedPath) {
        private readonly string _projectPath = projectPath;
        private readonly string _projectDirectory = Path.GetDirectoryName(projectPath)!;
        private readonly Dictionary<string, string> _properties = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _active = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ProjectGraphFile> _files = new(StringComparer.Ordinal);
        private readonly List<string> _internalsVisibleTo = [];
        private string? _assemblyName;
        private string _currentFile = "";
        private string _currentFullPath = "";
        private bool _complete = true;

        internal ReachabilitySettings Read() {
            var props = FindUpward(_projectDirectory, "Directory.Build.props");
            if (props is not null)
                ProcessFile(props);
            ProcessFile(_projectPath);
            var targets = FindUpward(_projectDirectory, "Directory.Build.targets");
            if (targets is not null)
                ProcessFile(targets);
            return new(_assemblyName, _internalsVisibleTo, [.. _files.Values], _complete);
        }

        private string? FindUpward(string directory, string name) {
            for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent) {
                stampDirectory(current.FullName);
                var candidate = Path.Combine(current.FullName, name);
                if (!_files.ContainsKey(candidate) && (allowedPath is null || allowedPath(candidate)))
                    _files[candidate] = stamp(candidate);
                if (File.Exists(candidate))
                    return candidate;
            }
            return null;
        }

        private void ProcessFile(string path) {
            var full = Path.GetFullPath(path);
            if (!_files.ContainsKey(full)) {
                if (allowedPath is not null && !allowedPath(full))
                    _complete = false;
                else
                    _files[full] = stamp(full);
            }
            if (allowedPath is not null && !allowedPath(full))
                return;
            if (_active.Contains(full)) {
                _complete = false;
                return;
            }
            if (_files.TryGetValue(full, out var recorded) && recorded.Length < 0) {
                _complete = false;
                return;
            }
            if (_active.Count > 32) {
                _complete = false;
                return;
            }
            XDocument document;
            try {
                document = LoadXml(full);
            }
            catch (PackageInputException) {
                _complete = false;
                return;
            }
            if (document.Descendants().Any(static element => element.Attributes().Any(static attribute => attribute.Name.LocalName == "Condition")))
                _complete = false;
            _active.Add(full);
            var previousFile = _currentFile;
            var previousFullPath = _currentFullPath;
            _currentFile = Path.GetFileName(full);
            _currentFullPath = full;
            try {
                ProcessChildren(document.Root, Path.GetDirectoryName(full)!);
            }
            finally {
                _currentFile = previousFile;
                _currentFullPath = previousFullPath;
                _active.Remove(full);
            }
        }

        private void ProcessChildren(XElement? container, string fileDirectory) {
            if (container is null)
                return;
            foreach (var element in container.Elements()) {
                switch (element.Name.LocalName) {
                    case "PropertyGroup":
                        if (HasCondition(element))
                            continue;
                        foreach (var property in element.Elements()) {
                            if (HasCondition(property))
                                continue;
                            var name = property.Name.LocalName;
                            if (!TryExpand(property.Value.Trim(), fileDirectory, out var value)) {
                                _complete = false;
                                if (string.Equals(name, "AssemblyName", StringComparison.OrdinalIgnoreCase))
                                    _assemblyName = null;
                                continue;
                            }
                            _properties[name] = value;
                            if (string.Equals(name, "AssemblyName", StringComparison.OrdinalIgnoreCase))
                                _assemblyName = value;
                        }
                        break;
                    case "ItemGroup":
                        if (HasCondition(element))
                            continue;
                        foreach (var item in element.Elements()) {
                            if (HasCondition(item))
                                continue;
                            ProcessItem(item, fileDirectory);
                        }
                        break;
                    case "Import":
                        if (HasCondition(element))
                            break;
                        ProcessImport(element, fileDirectory);
                        break;
                    case "ImportGroup":
                        if (HasCondition(element))
                            break;
                        ProcessChildren(element, fileDirectory);
                        break;
                    case "Choose":
                        _complete = false;
                        break;
                }
            }
        }

        private void ProcessImport(XElement element, string fileDirectory) {
            var project = element.Attribute("Project")?.Value;
            if (string.IsNullOrWhiteSpace(project)
                || !TryExpand(project!, fileDirectory, out var expanded)
                || expanded.Contains('*') || expanded.Contains('?') || expanded.Contains(';')) {
                _complete = false;
                return;
            }
            ProcessFile(Path.GetFullPath(Path.Combine(fileDirectory, Unify(expanded))));
        }

        private void ProcessItem(XElement item, string fileDirectory) {
            switch (item.Name.LocalName) {
                case "InternalsVisibleTo":
                    if (item.Attribute("Remove") is not null || item.Attribute("Update") is not null
                        || item.Attribute("Exclude") is not null) {
                        _complete = false;
                        return;
                    }
                    AddInternalsVisibleTo(item.Attribute("Include")?.Value, fileDirectory);
                    break;
                case "AssemblyAttribute":
                    var include = item.Attribute("Include")?.Value;
                    if (string.IsNullOrWhiteSpace(include))
                        return;
                    if (!TryExpand(include!, fileDirectory, out var attributeName)) {
                        _complete = false;
                        return;
                    }
                    if (!string.Equals(attributeName.Trim(), "System.Runtime.CompilerServices.InternalsVisibleToAttribute", StringComparison.Ordinal))
                        return;
                    var parameter = item.Elements().FirstOrDefault(static child => child.Name.LocalName == "_Parameter1")?.Value
                        ?? item.Attribute("_Parameter1")?.Value;
                    AddInternalsVisibleTo(parameter, fileDirectory);
                    break;
            }
        }

        private void AddInternalsVisibleTo(string? value, string fileDirectory) {
            if (string.IsNullOrWhiteSpace(value))
                return;
            if (!TryExpand(value!, fileDirectory, out var expanded)) {
                _complete = false;
                return;
            }
            foreach (var entry in expanded.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                var friend = entry.Split(',')[0].Trim();
                if (friend.Length > 0)
                    _internalsVisibleTo.Add(friend);
            }
        }

        private static bool HasCondition(XElement element) =>
            element.Attributes().Any(static attribute => attribute.Name.LocalName == "Condition");

        private bool TryExpand(string raw, string fileDirectory, out string value) {
            var current = raw;
            for (var pass = 0; pass < 16 && current.Contains("$(", StringComparison.Ordinal); pass++) {
                var replaced = false;
                current = System.Text.RegularExpressions.Regex.Replace(current, @"\$\(([^()]+)\)", match => {
                    var name = match.Groups[1].Value.Trim();
                    if (TryGetProperty(name, fileDirectory, out var known)) {
                        replaced = true;
                        return known;
                    }
                    return match.Value;
                });
                if (!replaced)
                    break;
            }
            value = current.Trim();
            return !value.Contains("$(", StringComparison.Ordinal)
                && !value.Contains("@(", StringComparison.Ordinal)
                && !value.Contains("%(", StringComparison.Ordinal);
        }

        private bool TryGetProperty(string name, string fileDirectory, out string value) {
            if (string.Equals(name, "MSBuildProjectDirectory", StringComparison.OrdinalIgnoreCase)) {
                value = _projectDirectory;
                return true;
            }
            if (string.Equals(name, "MSBuildProjectFullPath", StringComparison.OrdinalIgnoreCase)) {
                value = _projectPath;
                return true;
            }
            if (string.Equals(name, "MSBuildProjectFile", StringComparison.OrdinalIgnoreCase)) {
                value = Path.GetFileName(_projectPath);
                return true;
            }
            if (string.Equals(name, "MSBuildProjectName", StringComparison.OrdinalIgnoreCase)) {
                value = Path.GetFileNameWithoutExtension(_projectPath);
                return true;
            }
            if (string.Equals(name, "MSBuildThisFileDirectory", StringComparison.OrdinalIgnoreCase)) {
                value = fileDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return true;
            }
            if (string.Equals(name, "MSBuildThisFile", StringComparison.OrdinalIgnoreCase)) {
                value = _currentFile;
                return true;
            }
            if (string.Equals(name, "MSBuildThisFileName", StringComparison.OrdinalIgnoreCase)) {
                value = Path.GetFileNameWithoutExtension(_currentFile);
                return true;
            }
            if (string.Equals(name, "MSBuildThisFileFullPath", StringComparison.OrdinalIgnoreCase)) {
                value = _currentFullPath;
                return true;
            }
            return _properties.TryGetValue(name, out value!);
        }
    }

    private static bool ContainsVariable(string value) => value.Contains("$(") || value.Contains("@(") || value.Contains("%(");

    private static string? ChildValue(XElement parent, string name) =>
        parent.Elements().FirstOrDefault(element => element.Name.LocalName == name)?.Value
        ?? parent.Attribute(name)?.Value;

    private static string Unify(string path) => Path.DirectorySeparatorChar == '/' ? path.Replace('\\', '/') : path;

    private static IEnumerable<string> DefaultCompileFiles(string directory) {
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
                var name = Path.GetFileName(entry);
                if (Directory.Exists(entry)) {
                    if (name is "bin" or "obj" or "node_modules" || name.StartsWith('.'))
                        continue;
                    pending.Push(entry);
                }
                else if (entry.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) {
                    yield return Path.GetFullPath(entry);
                }
            }
        }
    }

    private static IEnumerable<string> ExpandCompilePattern(
        string directory, string pattern, bool allowMissing, Func<string, ProjectGraphDirectory> stampDirectory) {
        foreach (var raw in pattern.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            var normalized = Unify(raw)
                .Replace("$(MSBuildThisFileDirectory)", directory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                .Replace("$(MSBuildProjectDirectory)", directory, StringComparison.Ordinal);
            var hasWildcard = normalized.Contains('*') || normalized.Contains('?');
            if (!hasWildcard) {
                var full = Path.GetFullPath(Path.Combine(directory, normalized));
                if (allowMissing || File.Exists(full))
                    yield return full;
                continue;
            }
            var basePart = normalized.Split('*', '?')[0];
            var lastSeparator = basePart.LastIndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
            var baseDirectory = lastSeparator >= 0
                ? Path.GetFullPath(Path.Combine(directory, basePart[..lastSeparator]))
                : Path.GetFullPath(directory);
            if (!Directory.Exists(baseDirectory))
                continue;
            RecordDirectoryTree(baseDirectory, stampDirectory);
            var regex = new System.Text.RegularExpressions.Regex(
                "^" + System.Text.RegularExpressions.Regex.Escape(Path.GetFullPath(Path.Combine(directory, normalized)))
                    .Replace("\\*", ".*").Replace("\\?", ".") + "$",
                OperatingSystem.IsWindows() ? System.Text.RegularExpressions.RegexOptions.IgnoreCase : System.Text.RegularExpressions.RegexOptions.None);
            foreach (var file in EnumerateFilesSkippingBuildOutput(baseDirectory)) {
                if (regex.IsMatch(Path.GetFullPath(file)))
                    yield return Path.GetFullPath(file);
            }
        }
    }

    private static IEnumerable<string> EnumerateFilesSkippingBuildOutput(string root) {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var current)) {
            IEnumerable<string> files;
            try {
                files = Directory.EnumerateFiles(current);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                continue;
            }
            foreach (var file in files)
                yield return file;
            IEnumerable<string> directories;
            try {
                directories = Directory.EnumerateDirectories(current);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                continue;
            }
            foreach (var directory in directories) {
                if (IsExcludedDirectory(Path.GetFileName(directory)))
                    continue;
                pending.Push(directory);
            }
        }
    }

    private static bool IsExcludedDirectory(string name) =>
        !string.IsNullOrEmpty(name)
        && (name is "node_modules"
            || name.StartsWith('.')
            || string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> EnumerateProjects(string directory) {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var current)) {
            IEnumerable<string> entries;
            try {
                entries = Directory.EnumerateFileSystemEntries(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                continue;
            }
            foreach (var entry in entries) {
                if (Directory.Exists(entry)) {
                    if (IsExcludedDirectory(Path.GetFileName(entry)))
                        continue;
                    pending.Push(entry);
                }
                else if (entry.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) {
                    yield return entry;
                }
            }
        }
    }

    private static IReadOnlyList<string> ParseSolution(string path) {
        var document = LoadXml(path);
        var root = Path.GetDirectoryName(path)!;
        return [.. document.Descendants()
            .Where(static element => element.Name.LocalName == "Project")
            .Select(static element => element.Attribute("Path")?.Value)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(value => NormalizePath(root, value!))
            .Where(static project => project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))];
    }

    private static bool NeedsMSBuildEvaluation(string projectPath) {
        for (var directory = new DirectoryInfo(Path.GetDirectoryName(projectPath)!); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Directory.Build.props"))
                || File.Exists(Path.Combine(directory.FullName, "Directory.Build.targets")))
                return true;
        }
        var document = LoadXml(projectPath);
        foreach (var element in document.Descendants()) {
            if (element.Attributes().Any(static attribute => attribute.Name.LocalName == "Condition"))
                return true;
            if (element.Name.LocalName == "Import")
                return true;
            if (element.Name.LocalName != "ProjectReference")
                continue;
            if (element.Attribute("Exclude") is not null || element.Attribute("Remove") is not null
                || element.Attribute("Update") is not null)
                return true;
            var include = element.Attribute("Include")?.Value ?? "";
            if (include.Contains("$(", StringComparison.Ordinal) || include.Contains("%(", StringComparison.Ordinal)
                || include.Contains('*') || include.Contains('?'))
                return true;
        }
        return false;
    }

    private static IReadOnlyList<string> ReadProjectReferences(string projectPath) {
        var document = LoadXml(projectPath);
        var directory = Path.GetDirectoryName(projectPath)!;
        var references = new List<string>();
        foreach (var item in document.Descendants().Where(static element => element.Name.LocalName == "ProjectReference")) {
            var include = item.Attribute("Include")?.Value;
            if (string.IsNullOrWhiteSpace(include))
                continue;
            foreach (var value in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                if (value.Contains('*') || value.Contains('?'))
                    continue;
                references.Add(NormalizePath(directory, value));
            }
        }
        return references.Distinct(StringComparer.Ordinal).ToList();
    }

    private static XDocument LoadXml(string path) {
        try {
            using var reader = XmlReader.Create(File.OpenRead(path),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            return XDocument.Load(reader);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException) {
            throw new PackageInputException($"could not read {path}: {ex.Message}");
        }
    }

    private static string NormalizePath(string baseDirectory, string value) {
        var expanded = value.Trim()
            .Replace("$(MSBuildThisFileDirectory)", baseDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            .Replace("$(MSBuildProjectDirectory)", baseDirectory, StringComparison.Ordinal);
        if (Path.DirectorySeparatorChar == '/')
            expanded = expanded.Replace('\\', '/');
        return Path.GetFullPath(Path.Combine(baseDirectory, expanded));
    }

    internal static string Relative(string root, string fullPath) =>
        Path.GetRelativePath(root, fullPath).Replace('\\', '/');

    private static string CommonDirectory(IEnumerable<string> files) {
        var directories = files.Select(file => Path.GetFullPath(Path.GetDirectoryName(Path.GetFullPath(file))!)).ToList();
        if (directories.Count == 0)
            return Directory.GetCurrentDirectory();
        var root = Path.GetPathRoot(directories[0]) ?? "";
        var segments = directories[0][root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var commonLength = segments.Length;
        foreach (var directory in directories.Skip(1)) {
            var other = directory[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            var shared = 0;
            while (shared < commonLength && shared < other.Length
                && string.Equals(segments[shared], other[shared], StringComparison.Ordinal))
                shared++;
            commonLength = shared;
        }
        var common = root;
        for (var i = 0; i < commonLength; i++)
            common = Path.Combine(common, segments[i]);
        return common;
    }
}
