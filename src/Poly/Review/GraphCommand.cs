using System.CommandLine;
using System.CommandLine.Help;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

using Poly.Hosting.Conversions;

namespace Poly.Hosting.Review;

/// <summary><c>poly graph</c>: the .csproj project-reference graph of a solution, project or directory.</summary>
internal static class GraphCommand {
    private sealed record ProjectNode(string FullPath, string RelativePath, string Name, bool Exists, IReadOnlyList<string> ReferencePaths);
    private sealed record Edge(string From, string To, bool Exists);

    internal static Command Create() {
        var command = new Command("graph",
            "Show project-reference edges and unreferenced projects for a .slnx, .csproj or directory.");
        command.Options.Add(new HelpOption());

        var path = new Argument<string>("path") {
            Description = "A .slnx file, a .csproj file, or a directory containing .csproj files.",
        };
        command.Arguments.Add(path);
        var format = PolyCommand.FormatOption("Output format: text or json (default text).");
        command.Options.Add(format);

        command.SetAction(async (parseResult, cancellationToken) => {
            var stdout = parseResult.InvocationConfiguration.Output;
            var stderr = parseResult.InvocationConfiguration.Error;
            try {
                var graph = await LoadAsync(parseResult.GetValue(path)!, cancellationToken);
                stdout.Write(ReviewCommandSupport.Format(parseResult, format) == ReviewCommandSupport.JsonFormat
                    ? Json(graph.Root, graph.Nodes, graph.Edges, graph.Unreferenced, graph.Missing)
                    : Text(graph.Root, graph.Nodes, graph.Edges, graph.Unreferenced, graph.Missing));
                return 0;
            }
            catch (PackageInputException ex) {
                return ReviewCommandSupport.UsageError(stderr, ex.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                stderr.WriteLine("poly: cancelled.");
                return 2;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or InvalidOperationException) {
                return ReviewCommandSupport.UsageError(stderr, $"could not read project graph: {ex.Message}");
            }
        });
        return command;
    }

    private sealed record Graph(
        string Root,
        IReadOnlyList<ProjectNode> Nodes,
        IReadOnlyList<Edge> Edges,
        IReadOnlyList<string> Unreferenced,
        IReadOnlyList<Edge> Missing);

    private static async Task<Graph> LoadAsync(string path, CancellationToken cancellationToken) {
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new PackageInputException($"no such file or directory: {path}");
        var full = Path.GetFullPath(path);
        var root = Directory.Exists(full) ? full : Path.GetDirectoryName(full)!;
        var cache = new Dictionary<string, ProjectNode>(StringComparer.Ordinal);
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
                : new ProjectNode(project, Relative(root, project), Path.GetFileNameWithoutExtension(project), false, []))
            .OrderBy(node => node.RelativePath, StringComparer.Ordinal)
            .ToList();
        var edges = nodes
            .SelectMany(node => node.ReferencePaths
                .Where(reference => !string.Equals(reference, node.FullPath, StringComparison.Ordinal))
                .Select(reference => new Edge(node.RelativePath, Relative(root, reference), File.Exists(reference))))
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
                var exists = File.Exists(current);
                IReadOnlyList<string> references = exists
                    ? NeedsMSBuildEvaluation(current)
                        ? await ProjectEvaluation.ProjectReferencesAsync(current, token)
                        : ReadProjectReferences(current)
                    : [];
                cache[current] = new(
                    current, Relative(root, current), Path.GetFileNameWithoutExtension(current), exists, references);
                foreach (var reference in references)
                    pending.Enqueue(reference);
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

    /// <summary>
    /// True when the project's references can be conditioned, imported or computed, so the XML
    /// scan is not the evaluated answer. Simple projects stay in-process; the rest use MSBuild's
    /// own evaluation, and any failure there fails closed.
    /// </summary>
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

    private static string Relative(string root, string fullPath) =>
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

    private static string Json(
        string root, IReadOnlyList<ProjectNode> nodes, IReadOnlyList<Edge> edges,
        IReadOnlyList<string> unreferenced, IReadOnlyList<Edge> missing) {
        var incoming = edges.GroupBy(edge => edge.To, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(edge => edge.From).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        return JsonSerializer.Serialize(new {
            root,
            projects = nodes.Select(node => new {
                path = node.RelativePath,
                name = node.Name,
                exists = node.Exists,
                references = node.ReferencePaths.Select(reference => Relative(root, reference)).Order(StringComparer.Ordinal),
                referencedBy = incoming.TryGetValue(node.RelativePath, out var by) ? by : [],
                unreferenced = !incoming.ContainsKey(node.RelativePath),
            }),
            edges = edges.Select(static edge => new { from = edge.From, to = edge.To, exists = edge.Exists }),
            unreferenced,
            missing = missing.Select(static edge => new { from = edge.From, to = edge.To }),
        }, Poly.Hosting.Analyze.AnalyzeReport.JsonOptions) + "\n";
    }

    private static string Text(
        string root, IReadOnlyList<ProjectNode> nodes, IReadOnlyList<Edge> edges,
        IReadOnlyList<string> unreferenced, IReadOnlyList<Edge> missing) {
        var text = new StringBuilder();
        text.Append("root: ").Append(root).Append('\n');
        text.Append("projects: ").Append(nodes.Count).Append('\n');
        text.Append("edges: ").Append(edges.Count).Append('\n');
        foreach (var edge in edges)
            text.Append("  ").Append(edge.From).Append(" -> ").Append(edge.To)
                .Append(edge.Exists ? "" : "  (missing)").Append('\n');
        text.Append(unreferenced.Count == 0 ? "unreferenced: none\n" : "unreferenced:\n");
        foreach (var project in unreferenced)
            text.Append("  ").Append(project).Append('\n');
        if (missing.Count > 0) {
            text.Append("missing:\n");
            foreach (var edge in missing)
                text.Append("  ").Append(edge.From).Append(" -> ").Append(edge.To).Append('\n');
        }
        return text.ToString();
    }
}
