using Poly.DomainModeling.Libraries.Http;
using Poly.Extensions.Storage.Sqlite;

using GoldenEmitTests = Poly.Tests.DomainModeling.Compile.EmitGoldenTests;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// Guards the shared golden corpus: every path exists and parses, and <c>All</c> picks up anything
/// dropped in <c>src/Poly.Tests/Corpus/swarm/</c> without a code change. The lists themselves have one
/// owner, <see cref="GoldenDomains"/>; <see cref="GoldenEmitTests"/> compares each <c>Compilable</c>
/// domain against its own golden directory, so moving one fails there.
/// </summary>
public sealed class GoldenDomainsTests {
    // Same session factory EmitGoldenTests compiles with.
    private static readonly LibraryCatalog Catalog = TestCatalogs.Core
        .With(new SqliteLibrary())
        .With(new HttpLibrary());

    private static readonly string[] Seed = [.. LibraryCatalog.ProductAuthoring, "sqlite"];

    [Test]
    public async Task All_EveryPathExists_AndParsesWithTheSessionFactory() {
        var all = GoldenDomains.All.ToList();
        await Assert.That(all.Count).IsGreaterThanOrEqualTo(GoldenDomains.Compilable.Count);

        foreach (var domain in all) {
            var fullPath = Path.Combine(GoldenDomains.RepoRoot, domain.Path);
            await Assert.That(File.Exists(fullPath)).IsTrue().Because(domain.Path);

            var poly = await File.ReadAllTextAsync(fullPath);
            await Assert.That(domain.Poly).IsEqualTo(poly).Because(domain.Path);

            var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, Seed, Catalog);
            var changes = new PolyDslParser(poly, session).Parse();
            await Assert.That(changes).IsNotNull().Because(domain.Path);
        }
    }

    [Test]
    public async Task Swarm_DirectoryIsGlobbed_SoAnyDroppedPolyIsPickedUp() {
        var swarmDir = Path.Combine(GoldenDomains.RepoRoot, "src", "Poly.Tests", "Corpus", "swarm");
        await Assert.That(GoldenDomains.SwarmDirectory).IsEqualTo(swarmDir);
        await Assert.That(Directory.Exists(swarmDir)).IsTrue();

        // Independent recomputation: Swarm() is exactly the *.poly on disk now.
        var onDisk = Directory.GetFiles(swarmDir, "*.poly")
            .Select(p => Path.GetRelativePath(GoldenDomains.RepoRoot, p).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);
        var fromCatalog = GoldenDomains.Swarm()
            .Select(d => d.Path)
            .Order(StringComparer.Ordinal);

        await Assert.That(string.Join("\n", fromCatalog)).IsEqualTo(string.Join("\n", onDisk));
        foreach (var domain in GoldenDomains.Swarm())
            await Assert.That(domain.SkipReason).IsNotNull().Because("a parked repro is recorded with its reason");
    }
}