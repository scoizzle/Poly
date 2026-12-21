using Poly.DomainModeling.Ontology;

using Artifact = Poly.DomainModeling.Compile.Artifact;
using CompileMode = Poly.Compilation.CompileMode;
using Compiler = Poly.Compilation.HostCompilation;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// The artifact hook: packs may emit files from the analyzed domain via
/// <see cref="IArtifactContributor"/>. The compiler asks contributors after analysis
/// succeeds; structural analysis failures still fail closed first and contributors
/// are never asked.
/// </summary>
public class DslCompilerArtifactContributorTests {
    private const string SampleDomain = """
        domain Library

        Book: entity {
          Title: Text
          Pages: Number
        }
        """;

    private const string StructurallyInvalidDomain = """
        domain Library

        Book: entity {
          Title: Text
        }

        Book: entity {
          Pages: Number
        }
        """;

    private sealed class HelloContributor : IArtifactContributor {
        public int Calls { get; private set; }

        public ArtifactContribution Contribute(Domain domain, AnalysisResult analysis, ArtifactCatalog catalog) {
            Calls++;
            return ArtifactContribution.From([ContributedFile.Create(domain, "hello.txt", $"hello from {domain.Name}", nameof(HelloContributor))]);
        }
    }

    [Test]
    public async Task Compile_All_WithArtifactContributor_IncludesContributedFile() {
        var contributor = new HelloContributor();
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddArtifactContributor(contributor)
            .Compile(SampleDomain, CompileMode.All);

        await Assert.That(result.Success).IsTrue();
        await Assert.That(result.Files).IsNotNull();

        // Core entity C# export stays in core — not moved into a pack.
        await Assert.That(result.Files!.Any(f => f.FileName == "Book.cs")).IsTrue();

        var hello = result.Files!.Single(f => f.FileName == "hello.txt");
        await Assert.That(hello.Source).IsEqualTo("hello from Library");
        await AssertHelloCameFromContributor(result, hello.Source);
        await Assert.That(contributor.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task Compile_LibraryRegisteringArtifact_IncludesContributedFile() {
        var contributor = new HelloContributor();
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).Compile(
            SampleDomain,
            CompileMode.Entities,
            new HelloLibrary(contributor));

        await Assert.That(result.Success).IsTrue();
        var hello = result.Files!.Single(f => f.FileName == "hello.txt");
        await Assert.That(hello.Source).IsEqualTo("hello from Library");
        await AssertHelloCameFromContributor(result, hello.Source);
        await Assert.That(contributor.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task Compile_WithArtifactContributor_OnStructuralFailure_EmitsNothing() {
        var contributor = new HelloContributor();
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddArtifactContributor(contributor)
            .Compile(StructurallyInvalidDomain, CompileMode.All);

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Files).IsNull();
        await Assert.That(contributor.Calls).IsEqualTo(0);
    }

    private static async Task AssertHelloCameFromContributor(Compiler.CompileResult result, string source) {
        var artifact = result.Catalog!.Artifacts.Single(a =>
            a.Descriptor.Id.Type == ContributedFile.Type && ContributedFile.FileName(a) == "hello.txt");
        await Assert.That(artifact.Descriptor.Producer).IsEqualTo(nameof(HelloContributor));
        await Assert.That(source).IsEqualTo(ContributedFile.Text(artifact));
    }

    private sealed class HelloLibrary(HelloContributor contributor) : IDomainLibrary {
        public string Id => "hello-artifact";

        public void Register(SessionBuilder builder) =>
            builder.AddArtifactContributor(contributor);
    }
}