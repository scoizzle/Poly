using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.Style;

/// <summary>
/// Every BannedSymbols*.txt entry must name a real declaration, and every project that runs the
/// banned-API analyzer must attach a ban file. A stale entry is inert, so the ban silently stops
/// guarding. Other compiler composition roots remain tracked by #957.
/// </summary>
public class BannedSymbolsTests {
    private static readonly string Repo = GoldenDomains.RepoRoot;

    [Test]
    public async Task BanEntries_ResolveToExistingDeclarations() {
        var compilation = CSharpCompilation.Create(
            "BannedSymbolsProbe",
            references: RoslynReferences.PlatformAndTestOutput);
        var stale = new List<string>();

        foreach (var file in BanFiles()) {
            foreach (var id in Entries(file)) {
                if (DocumentationCommentId.GetFirstSymbolForDeclarationId(id, compilation) is null)
                    stale.Add($"{Path.GetRelativePath(Repo, file)}: {id}");
            }
        }

        await Assert.That(string.Join(", ", stale)).IsEmpty()
            .Because("every banned-API documentation ID must resolve in the built assemblies");
    }

    [Test]
    public async Task ProjectsWithBannedApiAnalyzers_AttachABanFile() {
        var missing = new List<string>();

        foreach (var project in ProjectFiles()) {
            var document = XDocument.Load(project);
            var usesAnalyzer = document.Descendants()
                .Where(element => element.Name.LocalName == "PackageReference")
                .Any(element =>
                    string.Equals((string?)element.Attribute("Include") ?? (string?)element.Element("Include"),
                        "Microsoft.CodeAnalysis.BannedApiAnalyzers", StringComparison.OrdinalIgnoreCase));
            if (!usesAnalyzer)
                continue;

            var banFiles = document.Descendants()
                .Where(element => element.Name.LocalName == "AdditionalFiles")
                .Select(element => (string?)element.Attribute("Include") ?? (string?)element.Element("Include"))
                .Where(include => include is not null &&
                    System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(include), "^BannedSymbols.*\\.txt$"))
                .ToList();

            if (banFiles.Count == 0 || banFiles.Any(include =>
                    !File.Exists(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!, include!)))))
                missing.Add(Path.GetRelativePath(Repo, project));
        }

        await Assert.That(string.Join(", ", missing)).IsEmpty()
            .Because("a project running BannedApiAnalyzers must attach an existing BannedSymbols*.txt");
    }

    private static IEnumerable<string> BanFiles() =>
        Directory.EnumerateFiles(Repo, "BannedSymbols*.txt", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path));

    private static IEnumerable<string> ProjectFiles() =>
        Directory.EnumerateFiles(Repo, "*.csproj", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path));

    private static bool IsBuildOutput(string path) {
        var relative = Path.GetRelativePath(Repo, path).Replace('\\', '/');
        return relative.StartsWith(".git/", StringComparison.Ordinal) ||
            relative.Contains("/bin/", StringComparison.Ordinal) ||
            relative.Contains("/obj/", StringComparison.Ordinal);
    }

    private static List<string> Entries(string file) {
        var entries = new List<string>();
        foreach (var raw in File.ReadLines(file)) {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var semicolon = line.IndexOf(';');
            entries.Add((semicolon < 0 ? line : line[..semicolon]).Trim());
        }
        return entries;
    }
}
