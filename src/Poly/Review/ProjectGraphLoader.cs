using System.IO.Enumeration;
using System.Xml;
using System.Xml.Linq;

using Poly.Hosting.Conversions;

namespace Poly.Hosting.Review;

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
    bool EvaluationAllowed);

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
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new PackageInputException($"no such file or directory: {path}");
        var full = Path.GetFullPath(path);
        var root = Directory.Exists(full) ? full : Path.GetDirectoryName(full)!;
        var cache = new Dictionary<string, ProjectGraphNode>(StringComparer.Ordinal);
        var listed = new List<string>();
        var isProject = File.Exists(full) && full.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);

        if (Directory.Exists(full)) {
            listed.AddRange(EnumerateProjects(full));
        }
        else if (full.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)) {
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
                    [], [], false, new Dictionary<string, string>(), [], [], false, allowProjectEvaluation))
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
                        false, [], [], false, new Dictionary<string, string>(), [], [], false, allowProjectEvaluation);
                    continue;
                }
                var exists = File.Exists(current);
                var needsEvaluation = exists && NeedsMSBuildEvaluation(current);
                IReadOnlyList<string> references = [];
                if (exists && !needsEvaluation)
                    references = ReadProjectReferences(current);
                else if (exists && needsEvaluation && allowProjectEvaluation)
                    references = await ProjectEvaluation.ProjectReferencesAsync(current, token);
                else if (exists)
                    references = ReadProjectReferences(current);
                var details = exists ? ReadProjectDetails(current, references, needsEvaluation, allowProjectEvaluation) : Details.Empty;
                cache[current] = new(
                    current, Relative(root, current), Path.GetFileNameWithoutExtension(current), exists, references,
                    details.Documents, details.IsTest, details.Options, details.ExternalReferences,
                    details.InternalsVisibleTo, needsEvaluation, allowProjectEvaluation);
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
        IReadOnlyList<string> InternalsVisibleTo) {
        internal static Details Empty { get; } = new([], false, new Dictionary<string, string>(), [], []);
    }

    private static Details ReadProjectDetails(
        string projectPath, IReadOnlyList<string> references, bool needsEvaluation, bool allowProjectEvaluation) {
        XDocument document;
        try {
            document = LoadXml(projectPath);
        }
        catch (PackageInputException) {
            return Details.Empty;
        }
        var directory = Path.GetDirectoryName(projectPath)!;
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
        AddOption("AssemblyName", Property("AssemblyName"));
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

        var internalsVisibleTo = new List<string>();
        foreach (var item in document.Descendants().Where(static element => element.Name.LocalName == "InternalsVisibleTo")) {
            var include = item.Attribute("Include")?.Value;
            if (!string.IsNullOrWhiteSpace(include))
                internalsVisibleTo.Add(include!.Split(',')[0].Trim());
        }
        foreach (var item in document.Descendants().Where(static element => element.Name.LocalName == "AssemblyAttribute")) {
            if (!string.Equals(item.Attribute("Include")?.Value, "System.Runtime.CompilerServices.InternalsVisibleToAttribute", StringComparison.Ordinal))
                continue;
            var parameter = item.Elements().FirstOrDefault(static element => element.Name.LocalName == "_Parameter1")?.Value
                ?? item.Attribute("_Parameter1")?.Value;
            if (!string.IsNullOrWhiteSpace(parameter))
                internalsVisibleTo.Add(parameter!.Split(',')[0].Trim());
        }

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
                docs.AddRange(ExpandCompilePattern(directory, include!, allowMissing: true));
            if (!string.IsNullOrWhiteSpace(remove))
                removes.AddRange(ExpandCompilePattern(directory, remove!, allowMissing: false));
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
            internalsVisibleTo.Distinct(StringComparer.Ordinal).ToList());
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

    private static IEnumerable<string> ExpandCompilePattern(string directory, string pattern, bool allowMissing) {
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
            var regex = new System.Text.RegularExpressions.Regex(
                "^" + System.Text.RegularExpressions.Regex.Escape(Path.GetFullPath(Path.Combine(directory, normalized)))
                    .Replace("\\*", ".*").Replace("\\?", ".") + "$",
                OperatingSystem.IsWindows() ? System.Text.RegularExpressions.RegexOptions.IgnoreCase : System.Text.RegularExpressions.RegexOptions.None);
            foreach (var file in Directory.EnumerateFiles(baseDirectory, "*", SearchOption.AllDirectories)) {
                if (regex.IsMatch(Path.GetFullPath(file)))
                    yield return Path.GetFullPath(file);
            }
        }
    }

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
                    var name = Path.GetFileName(entry);
                    if (name is "bin" or "obj" || name.StartsWith('.'))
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
