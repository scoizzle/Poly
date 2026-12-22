using System.Xml.Linq;

using Poly.Tests.TestHelpers;
using static Poly.Tests.TestHelpers.ProjectExecutables;

namespace Poly.Tests.Style;

/// <summary>
/// Packaging contract for the single shipped <c>poly</c> tool (#1262). Poly.slnx is the source of
/// truth: exactly one project packs as a tool and it is src/Poly/Poly.csproj with the shipped
/// command name. Every executable project in the solution is allow-listed with its
/// role, so a new executable project cannot ship unnoticed.
/// </summary>
public class PackagingContractTests {
    private static readonly string Repo = GoldenDomains.RepoRoot;
    private const string ToolProject = "src/Poly/Poly.csproj";

    /// <summary>Current executable solution projects and why each is executable.</summary>
    private static readonly Dictionary<string, string> ExecutableAllowList = new(StringComparer.Ordinal) {
        [ToolProject] = "the single shipped poly tool",
        ["src/Poly.Benchmarks/Poly.Benchmarks.csproj"] = "benchmark dev executable",
        ["src/Poly.Demo/Poly.Demo.Web/Poly.Demo.Web.csproj"] = "Blazor demo host (Microsoft.NET.Sdk.Web)",
        ["src/Poly.IntegrationTests/Poly.IntegrationTests.csproj"] = "end-to-end test harness executable",
        ["src/Poly.RestApi/Poly.RestApi.csproj"] = "REST API demo host (Microsoft.NET.Sdk.Web)",
        ["src/Poly.Samples.Fulfillment.Cli/Poly.Samples.Fulfillment.Cli.csproj"] = "sample CLI over the generated Fulfillment library",
        ["src/Poly.Tests/Poly.Tests.csproj"] = "TUnit test runner executable",
    };

    [Test]
    public async Task ToolPackaging_IsSinglePackAsToolWithPolyCommand() {
        var projects = SolutionProjects();
        var toolCommandProjects = new List<string>();
        var packAsToolProjects = new List<string>();

        foreach (var project in projects) {
            var document = XDocument.Load(project.FullPath);
            if (document.Descendants("PackAsTool").Any(IsTrue))
                packAsToolProjects.Add(project.RelativePath);
            if (document.Descendants("ToolCommandName").Any(element => !string.IsNullOrWhiteSpace(element.Value)))
                toolCommandProjects.Add(project.RelativePath);
        }

        await Assert.That(string.Join("\n", packAsToolProjects)).IsEqualTo(ToolProject)
            .Because("no other solution project may set PackAsTool=true");
        await Assert.That(string.Join("\n", toolCommandProjects)).IsEqualTo(ToolProject)
            .Because("no other solution project may carry ToolCommandName");

        var tool = projects.Single(project => project.RelativePath == ToolProject);
        var toolDocument = XDocument.Load(tool.FullPath);
        await Assert.That(Property(toolDocument, "PackAsTool")).IsEqualTo("true");
        await Assert.That(Property(toolDocument, "ToolCommandName")).IsEqualTo("poly");
    }

    [Test]
    public async Task ExecutableProjects_MatchAllowListExactly() {
        var actual = SolutionProjects()
            .Where(project => IsExecutableProject(project.FullPath))
            .Select(project => project.RelativePath)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();
        var unexpected = actual.Where(path => !ExecutableAllowList.ContainsKey(path)).ToList();
        var stale = ExecutableAllowList.Keys.Where(path => !actual.Contains(path, StringComparer.Ordinal))
            .OrderBy(path => path, StringComparer.Ordinal).ToList();

        await Assert.That(string.Join("\n", unexpected)).IsEmpty()
            .Because("a new executable project must be added to the executable allow-list with its role");
        await Assert.That(string.Join("\n", stale)).IsEmpty()
            .Because("an allow-list entry that is no longer executable must be removed");
    }

    private static bool IsTrue(XElement element) =>
        element.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

    private static string? Property(XDocument document, string name) =>
        document.Descendants(name).Select(element => element.Value.Trim()).FirstOrDefault();

    private sealed record SolutionProject(string RelativePath, string FullPath);

    private static List<SolutionProject> SolutionProjects() {
        var solution = XDocument.Load(Path.Combine(Repo, "Poly.slnx"));
        var projects = new List<SolutionProject>();
        foreach (var element in solution.Descendants("Project")) {
            var path = ((string?)element.Attribute("Path"))?.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(path))
                continue;
            projects.Add(new SolutionProject(path, Path.GetFullPath(Path.Combine(Repo, path))));
        }
        return projects;
    }
}
