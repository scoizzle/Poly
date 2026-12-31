using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Commit-boundary vendor facts come from loaded storage capability (<see cref="IStoreVendorLibrary"/>),
/// not a hard-coded vendor id list; provider-neutral persistence has no concrete vendor.
/// </summary>
public sealed class CommitBoundaryFactsTests {
    private sealed class TestVendorLibrary : IDomainLibrary, IStoreVendorLibrary {
        public string Id => "acme";

        public string StoreVendorId => "acme-db";

        public void Register(SessionBuilder builder) { }
    }

    private static WorkspaceCompileResult Compile(LibraryCatalog catalog, params (string File, string Source)[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(catalog, ProductCatalog.ImplicitIds)
            .Analyze([.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);

    private static CompileResult Document(WorkspaceCompileResult result, string file) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == file);

    [Test]
    public async Task VendorOf_CustomStoreCapability_DerivesItsVendorId() {
        const string producer = """
            domain Producer
            uses acme

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var catalog = ProductCatalog.Catalog.With(new TestVendorLibrary());
        var result = Compile(catalog, ("producer.poly", producer), ("consumer.poly", consumer));
        await Assert.That(result.Succeeded).IsTrue().Because(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var producerDomain = Document(result, "producer.poly").Domain!;
        var consumerDomain = Document(result, "consumer.poly").Domain!;
        await Assert.That(CommitBoundaryFacts.VendorOf(producerDomain)).IsEqualTo("acme-db");
        await Assert.That(CommitBoundaryFacts.VendorOf(consumerDomain)).IsEqualTo("sqlite");

        var entry = Document(result, "consumer.poly").Analysis!
            .GetMetadata<DomainSubscriptionPlanMetadata>(consumerDomain)!.Entries.Single();
        await Assert.That(entry.IsBoundary).IsTrue();
        await Assert.That(entry.BoundaryReason).Contains("acme-db").And.Contains("sqlite");
        var hook = Document(result, "producer.poly").SubscriptionHooks.Single();
        await Assert.That(hook.IsBoundary).IsTrue();
        await Assert.That(hook.BoundaryReason).Contains("acme-db").And.Contains("sqlite");
        var factShape = new WorkspaceSubscriptionFact("id", hook.SubscriptionId, "Consumer", "Tracker", null,
            "run", "Producer", "Run", "r1", 1, "Stage", "Published", [], new Dictionary<string, object?>(),
            "idem", 1) { IsBoundary = hook.IsBoundary };
        await Assert.That(factShape.IsBoundary).IsTrue();
    }

    [Test]
    public async Task VendorOf_PersistenceNeutral_IsNullAndNotABoundary() {
        const string producer = """
            domain Producer
            uses persistence

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var result = Compile(ProductCatalog.Catalog, ("producer.poly", producer), ("consumer.poly", consumer));
        await Assert.That(result.Succeeded).IsTrue().Because(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var producerDomain = Document(result, "producer.poly").Domain!;
        var consumerDomain = Document(result, "consumer.poly").Domain!;
        await Assert.That(CommitBoundaryFacts.VendorOf(producerDomain)).IsNull();
        await Assert.That(CommitBoundaryFacts.VendorOf(consumerDomain)).IsEqualTo("sqlite");
        var entry = Document(result, "consumer.poly").Analysis!
            .GetMetadata<DomainSubscriptionPlanMetadata>(consumerDomain)!.Entries.Single();
        await Assert.That(entry.IsBoundary).IsFalse();
        await Assert.That(entry.CommitGroup).StartsWith("inline:");
    }

    [Test]
    public async Task VendorOf_VendorLibrariesExposeTheirDialectName() {
        var sqlite = new Poly.Extensions.Storage.Sqlite.SqliteLibrary();
        var sqlServer = new Poly.Extensions.Storage.SqlServer.SqlServerLibrary();
        var mySql = new Poly.Extensions.Storage.MySql.MySqlLibrary();
        var persistence = new Poly.Extensions.Storage.PersistenceEmitLibrary();
        await Assert.That(sqlite.StoreVendorId).IsEqualTo("sqlite");
        await Assert.That(sqlServer.StoreVendorId).IsEqualTo("sqlserver");
        await Assert.That(mySql.StoreVendorId).IsEqualTo("mysql");
        await Assert.That(((object)persistence) is IStoreVendorLibrary).IsFalse();
    }
}
