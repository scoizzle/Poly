using Poly.DomainModeling.Ontology;

using Artifact = Poly.DomainModeling.Compile.Artifact;
using CompileMode = Poly.DslCompiler.CompileMode;
using Compiler = Poly.DslCompiler.DslCompiler;
using DbmsPack = Poly.DslCompiler.DbmsPack;

namespace Poly.Tests.Hosting;

/// <summary>
/// #1239: a caller-supplied library whose id is already in the catalog (or repeated among the
/// caller's libraries) fails closed instead of being silently ignored; catalog ids are seeded
/// by <see cref="Compiler.AddHostId"/>.
/// </summary>
public sealed class DslCompilerLoadDuplicateTests {
    private const string Entity = "domain D\nItem: entity {\n  Name: Text\n}\n";

    private sealed class MarkerContributor(string fileName) : IArtifactContributor {
        public IReadOnlyList<Artifact> Contribute(Domain domain, AnalysisResult analysis, ArtifactCatalog catalog) =>
            [ContributedFile.Create(domain, fileName, $"marker {domain.Name}", nameof(MarkerContributor))];
    }

    private sealed class RecordingLibrary(string id) : IDomainLibrary {
        public string Id => id;

        public int RegisterCalls { get; private set; }

        public void Register(SessionBuilder builder) {
            RegisterCalls++;
            builder.AddArtifactContributor(new MarkerContributor($"{id}.txt"));
        }
    }

    [Test]
    [Arguments("sqlite")]
    [Arguments("http")]
    public async Task Load_CatalogId_FailsClosedWithoutRegistering(string id) {
        var library = new RecordingLibrary(id);
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Load(library)
            .Compile(Entity, CompileMode.Db, DbmsPack.Generic);

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Files).IsNull();
        await Assert.That(result.Errors).IsNotNull();
        await Assert.That(result.Errors!).IsNotEmpty();
        await Assert.That(library.RegisterCalls).IsEqualTo(0);
    }

    [Test]
    public async Task CompileParams_CatalogId_FailsClosedWithoutRegistering() {
        var library = new RecordingLibrary("sqlite");
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Compile(Entity, CompileMode.Db, library);

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Files).IsNull();
        await Assert.That(result.Errors).IsNotNull();
        await Assert.That(result.Errors!).IsNotEmpty();
        await Assert.That(library.RegisterCalls).IsEqualTo(0);
    }

    [Test]
    public async Task DuplicateCallerLibraries_FailClosed() {
        var loaded = new RecordingLibrary("custom-dup");
        var supplied = new RecordingLibrary("custom-dup");
        var viaLoadAndParams = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Load(loaded)
            .Compile(Entity, CompileMode.Db, supplied);
        await AssertDuplicateFailure(viaLoadAndParams, loaded, supplied);

        var first = new RecordingLibrary("custom-dup");
        var second = new RecordingLibrary("custom-dup");
        var viaParams = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Compile(Entity, CompileMode.Db, first, second);
        await AssertDuplicateFailure(viaParams, first, second);
    }

    [Test]
    public async Task AddHostId_Http_SelectsCatalogHttpWithoutDuplicateLoad() {
        var compiler = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds);
        var returned = compiler.AddHostId("http");
        await Assert.That(ReferenceEquals(returned, compiler)).IsTrue();

        var result = compiler.Compile(Entity, CompileMode.Db, DbmsPack.Generic);
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Errors ?? []));
        var names = result.Files!.Select(f => f.FileName).ToList();
        await Assert.That(names).Contains("Program.cs");
        await Assert.That(names).Contains("demo.http");
        await Assert.That(names).Contains("DDbContext.cs");
        var program = result.Files!.Single(f => f.FileName == "Program.cs").Source;
        await Assert.That(program).Contains("WebApplication.CreateBuilder");
    }

    [Test]
    public async Task AddHostId_NullOrWhitespace_ThrowsArgumentException() {
        var compiler = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds);

        await Assert.That(() => compiler.AddHostId(null!)).Throws<ArgumentException>();
        await Assert.That(() => compiler.AddHostId("")).Throws<ArgumentException>();
        await Assert.That(() => compiler.AddHostId(" ")).Throws<ArgumentException>();
    }

    [Test]
    public async Task CallerLibrary_WithNonCatalogId_LoadsViaLoadAndParams() {
        var viaLoad = new RecordingLibrary("recording-load");
        var loadedResult = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Load(viaLoad)
            .Compile(Entity, CompileMode.Db, DbmsPack.Generic);
        await AssertContributed(viaLoad, "recording-load.txt", loadedResult);

        var viaParams = new RecordingLibrary("recording-params");
        var paramsResult = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Compile(Entity, CompileMode.Db, viaParams);
        await AssertContributed(viaParams, "recording-params.txt", paramsResult);
    }

    private static async Task AssertDuplicateFailure(
        Compiler.CompileResult result, params RecordingLibrary[] libraries) {
        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Files).IsNull();
        await Assert.That(result.Errors).IsNotNull();
        await Assert.That(result.Errors!).IsNotEmpty();
        foreach (var library in libraries)
            await Assert.That(library.RegisterCalls).IsEqualTo(0);
    }

    private static async Task AssertContributed(
        RecordingLibrary library, string fileName, Compiler.CompileResult result) {
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Errors ?? []));
        var file = result.Files!.Single(f => f.FileName == fileName);
        await Assert.That(file.Source).IsEqualTo("marker D");
        await Assert.That(library.RegisterCalls).IsGreaterThan(0);
        await Assert.That(result.Catalog).IsNotNull();
        var artifact = result.Catalog!.Artifacts.Single(a =>
            a.Descriptor.Id.Type == ContributedFile.Type && ContributedFile.FileName(a) == fileName);
        await Assert.That(artifact.Descriptor.Producer).IsEqualTo(nameof(MarkerContributor));
    }
}
