using Poly.Tests.TestHelpers;

namespace Poly.Tests.Style;

/// <summary>
/// PublicAPI baselines describe one state per symbol. Shipped is the append-only retention record: a removed shipped
/// symbol stays in Shipped and is marked <c>*REMOVED*</c> in Unshipped, which the analyzer recognizes only when the
/// exact shipped entry exists. An Unshipped line may not be both live and removed (the analyzer's removed lookup would
/// hide a live entry naming no compiled symbol), and an Unshipped <c>*REMOVED*</c> entry must have its exact Shipped
/// line. <see cref="KnownOrphanRemovals"/> names the one pre-existing orphan outside this change's allowed paths.
/// </summary>
public class PublicApiBaselineIntegrityTests {
    private static readonly string Repo = GoldenDomains.RepoRoot;

    /// <summary>Orphan removals already present before the baseline repair. A new orphan still fails the check.</summary>
    private static readonly HashSet<string> KnownOrphanRemovals = new(StringComparer.Ordinal) {
        "src/Poly.Extensions.Storage/PublicAPI.Unshipped.txt: *REMOVED*Poly.Extensions.Storage.TypeMappingRegistry.TypeMappingRegistry(Poly.DomainModeling.Meaning.DomainTypeMap? words = null) -> void",
    };

    [Test]
    public async Task UnshippedBaselines_NoSymbolIsBothLiveAndRemoved() {
        var offenders = new List<string>();
        foreach (var (project, unshipped) in Baselines()) {
            var live = unshipped.Where(static line => !IsRemoved(line)).ToHashSet(StringComparer.Ordinal);
            foreach (var removed in unshipped.Where(IsRemoved).Select(static line => line["*REMOVED*".Length..])) {
                if (live.Contains(removed))
                    offenders.Add($"{project}: {removed}");
            }
        }

        await Assert.That(string.Join("; ", offenders)).IsEmpty()
            .Because("no Unshipped symbol may be recorded as both live and removed");
    }

    [Test]
    public async Task UnshippedBaselines_EveryRemovedSymbolHasItsShippedEntry() {
        var offenders = new List<string>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (project, unshipped) in Baselines()) {
            var shipped = ShippedLines(project);
            foreach (var removed in unshipped.Where(IsRemoved)) {
                var symbol = removed["*REMOVED*".Length..];
                if (shipped.Contains(symbol))
                    continue;
                var entry = $"{project}: {removed}";
                if (KnownOrphanRemovals.Contains(entry))
                    known.Add(entry);
                else
                    offenders.Add(entry);
            }
        }

        await Assert.That(string.Join("; ", offenders)).IsEmpty()
            .Because("every *REMOVED* entry must name a shipped symbol, and no new orphan removal may be added");
        await Assert.That(known.Count).IsEqualTo(KnownOrphanRemovals.Count)
            .Because("a known orphan that is fixed must leave KnownOrphanRemovals");
    }

    private static bool IsRemoved(string line) => line.StartsWith("*REMOVED*", StringComparison.Ordinal);

    private static IEnumerable<(string Project, string[] Lines)> Baselines() {
        var projects = Directory.EnumerateDirectories(Path.Combine(Repo, "src"))
            .Select(static directory => Path.Combine(directory, "PublicAPI.Unshipped.txt"))
            .Where(File.Exists)
            .OrderBy(static path => path, StringComparer.Ordinal);
        foreach (var path in projects) {
            var project = Path.GetRelativePath(Repo, path).Replace('\\', '/');
            var lines = File.ReadAllLines(path)
                .Where(static line => line.Length > 0 && !line.StartsWith('#'))
                .ToArray();
            yield return (project, lines);
        }
    }

    private static HashSet<string> ShippedLines(string unshippedProject) {
        var shipped = Path.Combine(Repo, unshippedProject[..^"PublicAPI.Unshipped.txt".Length] + "PublicAPI.Shipped.txt");
        return File.ReadAllLines(shipped)
            .Where(static line => line.Length > 0 && !line.StartsWith('#'))
            .ToHashSet(StringComparer.Ordinal);
    }
}
