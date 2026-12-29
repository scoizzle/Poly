using System.CommandLine;
using System.CommandLine.Help;
using System.Text;
using System.Text.Json;
using System.Xml;

using Poly.Hosting.Conversions;

namespace Poly.Hosting.Review;

/// <summary><c>poly graph</c>: the .csproj project-reference graph of a solution, project or directory.</summary>
internal static class GraphCommand {
    internal static Command Create() {
        var command = new Command("graph",
            "Show project-reference edges and unreferenced projects for a .slnx, .csproj or directory.");
        command.Options.Add(new HelpOption());

        var path = PolyCommand.PathArgument(command, "path", "A .slnx file, a .csproj file, or a directory containing .csproj files.");
        command.Arguments.Add(path);
        var format = PolyCommand.FormatOption("Output format: text or json (default text).");
        command.Options.Add(format);

        command.SetAction(async (parseResult, cancellationToken) => {
            var stdout = parseResult.InvocationConfiguration.Output;
            var stderr = parseResult.InvocationConfiguration.Error;
            try {
                var graph = await ProjectGraphLoader.LoadAsync(parseResult.GetValue(path)!, cancellationToken);
                stdout.Write(ReviewCommandSupport.Format(parseResult, format) == ReviewCommandSupport.JsonFormat
                    ? Json(graph) : Text(graph));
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

    private static string Json(ProjectGraph graph) {
        var incoming = graph.Edges.GroupBy(edge => edge.To, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(edge => edge.From).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        return JsonSerializer.Serialize(new {
            root = graph.Root,
            projects = graph.Nodes.Select(node => new {
                path = node.RelativePath,
                name = node.Name,
                exists = node.Exists,
                references = node.ReferencePaths.Select(reference => ProjectGraphLoader.Relative(graph.Root, reference)).Order(StringComparer.Ordinal),
                referencedBy = incoming.TryGetValue(node.RelativePath, out var by) ? by : [],
                unreferenced = !incoming.ContainsKey(node.RelativePath),
            }),
            edges = graph.Edges.Select(static edge => new { from = edge.From, to = edge.To, exists = edge.Exists }),
            unreferenced = graph.Unreferenced,
            missing = graph.Missing.Select(static edge => new { from = edge.From, to = edge.To }),
        }, Poly.Hosting.Analyze.AnalyzeReport.JsonOptions) + "\n";
    }

    private static string Text(ProjectGraph graph) {
        var text = new StringBuilder();
        text.Append("root: ").Append(graph.Root).Append('\n');
        text.Append("projects: ").Append(graph.Nodes.Count).Append('\n');
        text.Append("edges: ").Append(graph.Edges.Count).Append('\n');
        foreach (var edge in graph.Edges)
            text.Append("  ").Append(edge.From).Append(" -> ").Append(edge.To)
                .Append(edge.Exists ? "" : "  (missing)").Append('\n');
        text.Append(graph.Unreferenced.Count == 0 ? "unreferenced: none\n" : "unreferenced:\n");
        foreach (var project in graph.Unreferenced)
            text.Append("  ").Append(project).Append('\n');
        if (graph.Missing.Count > 0) {
            text.Append("missing:\n");
            foreach (var edge in graph.Missing)
                text.Append("  ").Append(edge.From).Append(" -> ").Append(edge.To).Append('\n');
        }
        return text.ToString();
    }
}
