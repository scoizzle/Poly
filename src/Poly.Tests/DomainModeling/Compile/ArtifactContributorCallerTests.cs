using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

using Artifact = Poly.DomainModeling.Compile.Artifact;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// S9: <see cref="DomainSession.Emit"/> runs each session artifact contributor
/// once and returns its host files. Callers that never construct
/// <c>DslCompiler</c> still receive them. A second Emit of the same compilation
/// lists each host file once.
/// </summary>
public sealed class ArtifactContributorCallerTests {
    private const string Spotless = """
        domain Spotless
        Item: entity {
          Name: Text
          Open: stage { }
        }
        """;

    [Test]
    public async Task Export_WithoutDslCompiler_StillGetsHostFiles() {
        var contributor = new HostFileContributor();
        var (domain, analysis, session) = Evolve(Spotless, contributor);

        var files = session.Emit(domain, analysis.RequireClean());

        await Assert.That(files.Select(f => f.FileName).SequenceEqual(["Item.cs", "Poly.Types.cs", "Poly.Runtime.cs", "Host.txt"])).IsTrue();
        var host = files.Single(f => f.FileName == "Host.txt");
        await Assert.That(host.Source).IsEqualTo("host from Spotless");
        await Assert.That(contributor.Calls).IsEqualTo(1);

        var artifact = session.ArtifactCatalog.Artifacts.Single(a =>
            a.Descriptor.Id.Type == ContributedFile.Type && ContributedFile.FileName(a) == "Host.txt");
        await Assert.That(artifact.Descriptor.Producer).IsEqualTo(nameof(HostFileContributor));
        await Assert.That(ContributedFile.Text(artifact)).IsEqualTo(host.Source);
        await Assert.That(session.ArtifactCatalog.Find(GeneratedTree.IdFor(domain, "Host.txt"))).IsNotNull();
    }

    [Test]
    public async Task McpExportDomainToCSharp_RunsSessionContributorOnce() {
        // OracleTool exports through state.Execution. With the persistence overlay that is the
        // authored session, so the contributor survives Store.Replace; the reference checks below
        // pin that no export rebinds the domain to a fresh session.
        const string uses = """
            domain McpHost
            uses persistence
            uses hostfile
            Item: entity {
              Name: Text
              Open: stage { }
            }
            """;
        var contributor = new HostFileContributor();
        var catalog = TestCatalogs.Core.With(new UsesHostLibrary(contributor));
        var session = DomainSession.ForSource(DslFrontEnd.Instance, uses, ProductCatalog.AuthoringSeed, catalog);
        var result = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(
            new PolyDslParser(uses, session).Parse(), session: session);
        await Assert.That(result.Succeeded).IsTrue();
        var domain = result.Root!;
        await Assert.That(domain.Extensions.SequenceEqual(session.Extensions)).IsTrue();

        var (sessionId, _) = McpTestTools.Store.Create("McpHost");
        await Assert.That(McpTestTools.Store.Replace(sessionId, domain, result.Analysis, session)).IsTrue();
        await Assert.That(McpTestTools.Store.TryGet(sessionId, out var state)).IsTrue();
        var executionSession = state.Execution.Session;
        await Assert.That(executionSession.Artifacts.Contains(contributor)).IsTrue();
        await Assert.That(ReferenceEquals(RuntimeAnalysisCache.Session(domain), executionSession)).IsTrue();

        var export = McpTestTools.Oracle.ExportDomainToCSharp(sessionId);

        await Assert.That(export.Success).IsTrue();
        await Assert.That(contributor.Calls).IsEqualTo(1);
        var files = (string[])export.Data!.GetType().GetProperty("files")!.GetValue(export.Data)!;
        await Assert.That(files.Any(f => string.Equals(f, "Host.txt", StringComparison.Ordinal))).IsTrue();

        var second = McpTestTools.Oracle.ExportDomainToCSharp(sessionId);

        await Assert.That(second.Success).IsTrue();
        await Assert.That(contributor.Calls).IsEqualTo(1)
            .Because("the second export reuses the state's cached produce catalog instead of producing again");
        var secondFiles = (string[])second.Data!.GetType().GetProperty("files")!.GetValue(second.Data)!;
        await Assert.That(secondFiles.Any(f => string.Equals(f, "Host.txt", StringComparison.Ordinal))).IsTrue();
        await Assert.That(ReferenceEquals(RuntimeAnalysisCache.Session(domain), executionSession)).IsTrue();
    }

    [Test]
    public async Task Emit_NoContributors_ReturnsOnlyModuleFiles() {
        var (domain, analysis, session) = SliceCProducerLoopCatalogTests.Evolve(Spotless);
        await Assert.That(session.Artifacts.Count).IsEqualTo(0);

        var files = session.Emit(domain, analysis.RequireClean());

        await Assert.That(files.Select(f => f.FileName).SequenceEqual(["Item.cs", "Poly.Types.cs", "Poly.Runtime.cs"])).IsTrue();
    }

    [Test]
    public async Task Emit_Twice_SameCompilation_DoesNotDuplicateHostFiles() {
        var contributor = new HostFileContributor();
        var (domain, analysis, session) = Evolve(Spotless, contributor);

        var first = session.Emit(domain, analysis.RequireClean());
        var second = session.Emit(domain, analysis.RequireClean());

        await Assert.That(first.Count(f => f.FileName == "Host.txt")).IsEqualTo(1);
        await Assert.That(second.Count(f => f.FileName == "Host.txt")).IsEqualTo(1);
        await Assert.That(second.Select(f => f.FileName).SequenceEqual(first.Select(f => f.FileName))).IsTrue();
        await Assert.That(session.ArtifactCatalog.Artifacts.Count(a =>
            a.Descriptor.Id.Type == ContributedFile.Type && ContributedFile.FileName(a) == "Host.txt")).IsEqualTo(1);
        await Assert.That(contributor.Calls).IsEqualTo(2);
    }

    private sealed class HostFileContributor : IArtifactContributor {
        public int Calls { get; private set; }

        public ArtifactContribution Contribute(Domain domain, AnalysisResult analysis, ArtifactCatalog catalog) {
            Calls++;
            var tree = GeneratedTree.Create(
                domain,
                "Host.txt",
                new CompilationUnitNode([], null, [], null),
                nameof(HostFileContributor));
            return ArtifactContribution.From([
                tree,
                ContributedFile.Create(
                    domain,
                    "Host.txt",
                    $"host from {domain.Name}",
                    nameof(HostFileContributor),
                    [tree.Descriptor.Id]),
            ]);
        }
    }

    private sealed class HostLibrary(HostFileContributor contributor) : IDomainLibrary {
        public string Id => "host-file";

        public void Register(SessionBuilder builder) => builder.AddArtifactContributor(contributor);
    }

    /// <summary>Same contributor under an id the DSL <c>uses</c> line can spell (no hyphen).</summary>
    private sealed class UsesHostLibrary(HostFileContributor contributor) : IDomainLibrary {
        public string Id => "hostfile";

        public void Register(SessionBuilder builder) => builder.AddArtifactContributor(contributor);
    }

    private static (Domain Domain, AnalysisResult Analysis, DomainSession Session) Evolve(
        string poly, HostFileContributor contributor) {
        var catalog = TestCatalogs.Core.With(new HostLibrary(contributor));
        var seed = ProductCatalog.AuthoringSeed.Append("host-file").ToArray();
        var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, seed, catalog);
        var result = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).ApplyAndAnalyze(
            new PolyDslParser(poly, session).Parse(), session: session);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.FailureSummary ?? "evolution rejected the domain");
        return (result.Root, result.Analysis, session);
    }
}