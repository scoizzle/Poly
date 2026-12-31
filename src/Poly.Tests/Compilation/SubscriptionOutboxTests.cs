using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Extensions.Storage.Sqlite;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Producer-side subscription outbox generation: only a producer with a boundary hook emits the
/// outbox entity/mapping and the Host boundary adapter and drain API; inline-only workspaces are
/// unchanged.
/// </summary>
public sealed class SubscriptionOutboxTests {
    private sealed class AltStoreLibrary : IDomainLibrary, IStoreVendorLibrary, ILibrarySelectionRuleProvider {
        public string Id => "altstore";
        public string StoreVendorId => "altstore";

        public void Register(SessionBuilder builder) =>
            new SqliteLibrary(new DbContextArtifactContributor()).Register(builder);

        public IReadOnlyList<ILibrarySelectionRule> SelectionRules => [StorageLibrarySelectionRule.Instance];
    }

    private const string Producer = """
        domain Producer
        uses sqlite

        Run: internal entity key(Id) {
          Id: Text
          Title: Text default("")
          Draft: stage {
            Publish: internal action { transition to Published }
          }
          Published: stage { }
        }
        """;

    private const string BoundaryConsumer = """
        domain Consumer
        uses altstore
        uses producer

        Tracker: entity key(Id) {
          Id: Text length(1, 64)
          run: Run optional
          flag: Boolean default(false)
          seen: Text length(0, 128) default("")
          when run Published as r {
            assign flag to true
            assign seen to r Title
          }
        }
        """;

    private const string InlineConsumer = """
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

    private static WorkspaceCompileResult Compile(bool boundary) {
        var catalog = boundary
            ? ProductCatalog.Catalog.With(new AltStoreLibrary())
            : ProductCatalog.Catalog;
        var compiled = HostCompilation.CreateWorkspaceCompiler(catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", Producer),
                new WorkspaceDocument("consumer.poly", boundary ? BoundaryConsumer : InlineConsumer),
            ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(d => d.IsError).Select(d => $"{d.Code}: {d.Message}")));
        return compiled;
    }

    private static (IReadOnlyList<(string FileName, string Source)> Files, WorkspaceCSharpPlan Plan) Generate(WorkspaceCompileResult compiled) {
        var files = new List<(string FileName, string Source)>();
        foreach (var unit in compiled.Documents) {
            foreach (var file in unit.Files.Where(file => file.FileName != "Poly.Runtime.cs"))
                files.Add(($"{unit.DomainName}/{file.FileName}", file.Source));
        }
        return (files, WorkspaceCSharpGenerator.Plan(compiled.Documents));
    }

    [Test]
    public async Task BoundaryWorkspace_EmitsProducerOutboxEntityAndMapping_AndHostDrain() {
        var compiled = Compile(boundary: true);
        var producer = compiled.Documents.Single(document => document.DomainName == "Producer");
        var consumer = compiled.Documents.Single(document => document.DomainName == "Consumer");
        await Assert.That(producer.Files.Any(file => file.FileName == SubscriptionOutboxFacts.EntityFileName)).IsTrue();
        await Assert.That(consumer.Files.Any(file => file.FileName == SubscriptionOutboxFacts.EntityFileName)).IsFalse();

        var outbox = producer.Files.Single(file => file.FileName == SubscriptionOutboxFacts.EntityFileName).Source;
        await Assert.That(outbox).Contains("namespace Producer;");
        await Assert.That(outbox).Contains("public class SubscriptionOutboxEntry");
        foreach (var property in new[] {
            "SubscriptionId", "ConsumerDomain", "ConsumerEntity", "ConsumerStage", "RelationshipName",
            "ProducerEntity", "ProducerKey", "ProducerVersion", "IdempotencyKey", "CarriedFieldsJson",
            "Hop", "Delivered", "DeadLettered", "Attempts", "LastError",
        })
            await Assert.That(outbox).Contains($"public ").And.Contains(property);
        await Assert.That(outbox).DoesNotContain("public long Version");

        var producerDbContext = producer.Files.Single(file => file.FileName == "ProducerDbContext.cs").Source;
        await Assert.That(producerDbContext).Contains("DbSet<SubscriptionOutboxEntry> SubscriptionOutbox");
        await Assert.That(producerDbContext).Contains("ToTable(\"SubscriptionOutbox\")");
        await Assert.That(producerDbContext).Contains("HasKey(\"SubscriptionId\", \"ProducerEntity\", \"ProducerKey\", \"ProducerVersion\")");
        await Assert.That(producerDbContext).Contains("HasIndex(\"SubscriptionId\", \"ProducerEntity\", \"Delivered\", \"DeadLettered\", \"ProducerKey\", \"ProducerVersion\")");
        await Assert.That(producerDbContext).DoesNotContain("SubscriptionInbox");

        await Assert.That(consumer.Files.Any(file => file.FileName == SubscriptionOutboxFacts.InboxEntityFileName)).IsTrue();
        var inbox = consumer.Files.Single(file => file.FileName == SubscriptionOutboxFacts.InboxEntityFileName).Source;
        await Assert.That(inbox).Contains("namespace Consumer;");
        await Assert.That(inbox).Contains("public class SubscriptionInboxEntry");
        foreach (var property in new[] {
            "IdempotencyKey", "SubscriptionId", "ProducerEntity", "ProducerKey", "ProducerVersion",
        })
            await Assert.That(inbox).Contains("public ").And.Contains(property);
        await Assert.That(inbox).DoesNotContain("public long Version");

        var consumerDbContext = consumer.Files.Single(file => file.FileName == "ConsumerDbContext.cs").Source;
        await Assert.That(consumerDbContext).Contains("DbSet<SubscriptionInboxEntry> SubscriptionInbox");
        await Assert.That(consumerDbContext).Contains("ToTable(\"SubscriptionInbox\")");
        await Assert.That(consumerDbContext).Contains("HasKey(\"IdempotencyKey\")");
        await Assert.That(consumerDbContext).DoesNotContain("SubscriptionOutbox");
        await Assert.That(consumerDbContext).DoesNotContain("SubscriptionOutboxEntry");

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains("SubscriptionOutboxDelivery");
        await Assert.That(integration).Contains("ISubscriptionOutboxChannel");
        await Assert.That(integration).Contains("WorkspaceSubscriptionOutbox");
        await Assert.That(integration).Contains("public async Task<IReadOnlyList<SubscriptionOutboxDelivery>> DrainAsync(IReadOnlySet<string> skipIdempotencyKeys, CancellationToken ct = default)");
        await Assert.That(integration).Contains("Task<IReadOnlyList<SubscriptionOutboxDelivery>> DrainAsync(CancellationToken ct = default)");
        await Assert.That(integration).Contains("skipIdempotencyKeys.Contains(row.IdempotencyKey)");
        await Assert.That(integration).Contains("blockedProducerKeys.Add(row.ProducerKey)");
        await Assert.That(integration).Contains("!blocked.Contains(row.ProducerKey)");
        await Assert.That(integration).Contains("earlier.ProducerVersion < row.ProducerVersion");
        await Assert.That(integration).Contains("row.ProducerEntity == \"Run\"");
        await Assert.That(integration).Contains($"Take({SubscriptionOutboxFacts.DrainBatchSize} - attempted)");
        await Assert.That(integration).Contains($"row.Attempts >= {SubscriptionOutboxFacts.MaxAttempts}");
        await Assert.That(integration).Contains("PolyRuntimeStorage.RollbackQuietlyAsync(transaction)");
        await Assert.That(integration).Contains("consumerDb.SubscriptionInbox.AsNoTracking().AnyAsync");
        await Assert.That(integration).Contains("if (!alreadyDelivered)");
        await Assert.That(integration).Contains("WorkspaceOutboxHopScope.Enter(row.Hop)");
        await Assert.That(integration).Contains("WorkspaceOutboxHopScope.CurrentHop + 1");
        await Assert.That(integration).Contains("producerDb.SubscriptionOutbox.Add(row)");
        await Assert.That(integration).Contains("HandleAsync(string aggregateId, long version");
        await Assert.That(integration).Contains("public Task<DomainResult> HandleAsync(string aggregateId, long version");
        await Assert.That(integration).DoesNotContain("public async Task<DomainResult> HandleAsync");
        await Assert.That(integration).DoesNotContain("Task.Yield()");
        await Assert.That(integration).Contains("catch (Exception ex)");
        await Assert.That(integration).DoesNotContain("RequireAmbientTransaction(consumerDb");
        await Assert.That(integration).Contains("if (delivery.Succeeded || delivery.DeadLettered)");
        var runtimeSource = plan.Files.Single(file => file.RelativePath == "Poly.Runtime/Poly.Runtime.cs").Text;
        await Assert.That(runtimeSource).Contains("public sealed class WorkspaceOutboxHopScope");
        await Assert.That(runtimeSource).Contains("public static async System.Threading.Tasks.Task RollbackQuietlyAsync");
    }

    [Test]
    public async Task InlineWorkspace_EmitsNoOutboxEntityMappingOrHostDrain() {
        var compiled = Compile(boundary: false);
        var (files, plan) = Generate(compiled);
        foreach (var unit in compiled.Documents) {
            await Assert.That(unit.Files.Any(file => file.FileName == SubscriptionOutboxFacts.EntityFileName)).IsFalse();
            await Assert.That(unit.Files.Single(file => file.FileName == $"{unit.DomainName}DbContext.cs").Source)
                .DoesNotContain("SubscriptionOutbox");
        }
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).DoesNotContain("SubscriptionOutbox");
        await Assert.That(integration).DoesNotContain("ISubscriptionOutboxChannel");
        await Assert.That(integration).Contains("SubscriberAdapter");
        await Assert.That(files.Any(file => file.FileName.Contains("SubscriptionOutboxEntry", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task BoundaryWorkspace_GeneratedCSharpCompilesWithWarningsAsErrors() {
        var compiled = Compile(boundary: true);
        var (files, plan) = Generate(compiled);
        var sources = files.ToList();
        foreach (var file in plan.Files.Where(file => file.RelativePath.EndsWith(".cs", StringComparison.Ordinal)))
            sources.Add((file.RelativePath, file.Text));
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("SubscriptionOutboxGenerated", sources);
        await Assert.That(diagnostics).IsEmpty().Because(string.Join("\n", diagnostics.Take(20)));
    }

    [Test]
    public async Task BoundaryWorkspace_SchemaIdCoversOutboxAndInboxTables_InlineDoesNot() {
        var compiled = Compile(boundary: true);
        var producer = compiled.Documents.Single(document => document.DomainName == "Producer");
        var consumer = compiled.Documents.Single(document => document.DomainName == "Consumer");
        var producerInput = SchemaIdInputFor(producer);
        var consumerInput = SchemaIdInputFor(consumer);
        await Assert.That(producerInput).Contains("table SubscriptionOutbox");
        await Assert.That(producerInput).Contains("column SubscriptionOutbox SubscriptionId ");
        await Assert.That(producerInput).Contains("primary-key SubscriptionOutbox PK_SubscriptionOutbox cols=SubscriptionId,ProducerEntity,ProducerKey,ProducerVersion");
        await Assert.That(producerInput).Contains("index SubscriptionOutbox IX_SubscriptionOutbox_SubscriptionId_ProducerEntity_Delivered_DeadLettered_ProducerKey_ProducerVersion");
        await Assert.That(producerInput).DoesNotContain("SubscriptionInbox");
        await Assert.That(consumerInput).Contains("table SubscriptionInbox");
        await Assert.That(consumerInput).Contains("column SubscriptionInbox IdempotencyKey ");
        await Assert.That(consumerInput).Contains("primary-key SubscriptionInbox PK_SubscriptionInbox cols=IdempotencyKey");
        await Assert.That(consumerInput).DoesNotContain("SubscriptionOutbox");

        var inline = Compile(boundary: false);
        var inlineProducer = inline.Documents.Single(document => document.DomainName == "Producer");
        var inlineInput = SchemaIdInputFor(inlineProducer);
        await Assert.That(inlineInput).DoesNotContain("SubscriptionOutbox");
        await Assert.That(inlineInput).DoesNotContain("SubscriptionInbox");

        static string SchemaIdInputFor(CompileResult compiled) {
            var domain = compiled.Domain!;
            var analysis = compiled.Analysis!;
            var storage = analysis.GetMetadata<StorageMappingMetadata>(domain)!.Storage;
            var behavior = BehaviorMetadata.From(domain, analysis);
            var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)!.Aggregate;
            return new MinimalApiGenerator(domain, analysis, storage, behavior, aggregate).SchemaIdInput();
        }
    }

    [Test]
    public async Task OutboxIdempotencyKey_MatchesCanonicalProducerChangeIdentity() {
        var key = SubscriptionOutboxFacts.IdempotencyKey("Producer", "sub:Producer.Tracker.-.run.stage.Published", "Run", "r1", 2);
        await Assert.That(key).IsEqualTo("8:producer42:sub:Producer.Tracker.-.run.stage.Published3:Run2:r11:2");
    }
}
