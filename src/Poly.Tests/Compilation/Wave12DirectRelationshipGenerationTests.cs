using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.Extensions.Product;

namespace Poly.Tests.Compilation;

/// <summary>
/// Wave 12 generation follow-ups: direct-relationship derived scalar columns get a non-unique
/// index for event subscriber hydration unless an existing usable leading index already covers
/// them, an explicit companion property is rejected, and the stateful shared-transaction bridge
/// reuses its consumer DbContext instead of allocating a second one.
/// </summary>
public sealed class Wave12DirectRelationshipGenerationTests {
    private const string Producer = """
        domain Producer
        uses sqlite

        public entity Run key(Id) {
          Id: Text unique prefixed("run_")
          Title: Text
        }
        """;

    private const string EventProducer = """
        domain EventProducer
        uses sqlite

        public value FiredPayload { note: Text }

        public entity Run key(Id) {
          Id: Text unique prefixed("run_")
          fired: Boolean default(false)
          public action Fire (note: Text) { assign fired to true }
        }

        Fired: event FiredPayload on Run.Fire
        """;

    private static WorkspaceCompileResult CompileRaw(params (string File, string Source)[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = CompileRaw(documents);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static string DbContextSource(WorkspaceCompileResult compiled, string domain) {
        var document = compiled.Documents.Single(candidate => candidate.DomainName == domain);
        return document.Files.Single(file => file.FileName == $"{domain}DbContext.cs").Source;
    }

    private static int CountOccurrences(string text, string value) {
        var count = 0;
        for (var index = 0; (index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0; index += value.Length)
            count++;
        return count;
    }

    [Test]
    public async Task DirectRelationship_DerivesNonUniqueIndex() {
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Projection: entity key(Id) {
              Id: Text unique prefixed("proj_")
              run: Run optional
            }
            """;
        var compiled = Compile(("producer.poly", Producer), ("consumer.poly", consumer));
        var source = DbContextSource(compiled, "Consumer");

        await Assert.That(source).Contains("RunId");
        await Assert.That(source).Contains("b.HasIndex(x => x.RunId);");
        await Assert.That(source).DoesNotContain("b.HasIndex(x => x.RunId).IsUnique()");
    }

    [Test]
    public async Task DirectRelationship_ExplicitCompanionProperty_IsRejected() {
        var result = CompileRaw(
            ("producer.poly", Producer),
            ("consumer.poly", """
                domain Consumer
                uses sqlite
                uses producer

                Projection: entity key(Id) {
                  Id: Text unique prefixed("proj_")
                  run: Run optional
                  runId: Text unique default("")
                }
                """));

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Diagnostics.Any(diagnostic =>
            diagnostic.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && diagnostic.IsError)).IsTrue();
    }

    [Test]
    public async Task DirectRelationship_SingleColumnKeySuppressesDuplicateIndex() {
        var source = ConsumerContextSource(
            """
            Projection: entity key(runId) {
              Id: Text unique prefixed("proj_")
              run: Run
            }
            """);

        await Assert.That(source).Contains("b.HasIndex(x => x.RunId).IsUnique();");
        await Assert.That(CountOccurrences(source, "b.HasIndex(x => x.RunId)")).IsEqualTo(1);
    }

    [Test]
    public async Task DirectRelationship_LeadingCompositeKeySuppressesDuplicateIndex() {
        var source = ConsumerContextSource(
            """
            Projection: entity key(runId, Code) {
              Id: Text unique prefixed("proj_")
              Code: Text
              run: Run
            }
            """);

        await Assert.That(source).Contains("b.HasIndex(\"RunId\", \"Code\").IsUnique();");
        await Assert.That(source).DoesNotContain("b.HasIndex(x => x.RunId)");
    }

    [Test]
    public async Task DirectRelationship_LeadingScopedUniqueIndexSuppressesDuplicateIndex() {
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Parent: entity key(Id) {
              Id: Text unique prefixed("par_")
              entries: many Entry
              Add: action (label: Text)
                require none entries where runId == label
              {
                create in entries { runId: label }
              }
            }

            Entry: entity key(Id) {
              Id: Text unique prefixed("ent_")
              run: Run
              parent: Parent
            }
            """;
        var compiled = Compile(("producer.poly", Producer), ("consumer.poly", consumer));
        var source = DbContextSource(compiled, "Consumer");

        await Assert.That(source).Contains("b.HasIndex(\"RunId\"");
        await Assert.That(source).Contains(".IsUnique();");
        await Assert.That(source).DoesNotContain("b.HasIndex(x => x.RunId)");
        await Assert.That(CountOccurrences(source, "b.HasIndex(\"RunId\"")).IsEqualTo(1);
    }

    [Test]
    public async Task SharedTransactionBridge_ReusesConsumerContext_WithSetDbConnection() {
        const string consumer = """
            domain Consumer
            uses sqlite
            uses eventproducer

            ProjectionResult: entity key(Id) {
              Id: Text unique prefixed("proj_")
              run: Run optional
              fired: Boolean default(false)
              OnFired: action (request: FiredPayload) {
                assign fired to true
              }
            }

            ObserveFired: bind EventProducer Fired to OnFired request
            """;
        var compiled = Compile(("eventproducer.poly", EventProducer), ("consumer.poly", consumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        var dbContext = DbContextSource(compiled, "Consumer");

        await Assert.That(integration).Contains("db.Database.SetDbConnection(tx.Connection!, false);");
        await Assert.That(integration).Contains("db.Database.UseTransaction(tx);");
        await Assert.That(integration).Contains("else if (db.CanJoinSharedTransaction(tx))");
        await Assert.That(integration).DoesNotContain("sharedDb");
        await Assert.That(integration).DoesNotContain("CreateSharedTransactionOptions");
        await Assert.That(integration).DoesNotContain("sharedActions");
        await Assert.That(dbContext).Contains("public override bool CanJoinSharedTransaction");
        await Assert.That(dbContext).Contains("WorkspaceTransactionDatabase.IsSameTarget(\"sqlite\", this.Database.GetDbConnection(), transaction)");
        await Assert.That(dbContext).DoesNotContain("CreateSharedTransactionOptions");
        var runtime = WorkspaceCSharpGenerator.Plan(compiled.Documents).Files
            .Single(file => file.RelativePath == "Poly.Runtime/Poly.Runtime.cs").Text;
        await Assert.That(runtime).Contains("public virtual bool CanJoinSharedTransaction");
        await Assert.That(runtime).Contains("EnlistAmbientTransaction(db, ambient);");
        await Assert.That(runtime).Contains("db.Database.SetDbConnection(sharedConnection, false);");
        await Assert.That(runtime).Contains("public static void JoinAmbientTransaction(Microsoft.EntityFrameworkCore.DbContext db)");
    }

    [Test]
    public async Task SharedTransactionBridge_SqlServerConsumer_OverridesProviderAwareJoinHelper() {
        const string producer = """
            domain EventProducer
            uses sqlserver

            public value FiredPayload { note: Text }

            public entity Run key(Id) {
              Id: Text unique length(1, 64) prefixed("run_")
              fired: Boolean default(false)
              LastNote: Text default("")
              public action Fire (note: Text) {
                assign fired to true
                assign LastNote to note
              }
            }

            Fired: event FiredPayload on Run.Fire
            """;
        const string consumer = """
            domain Consumer
            uses sqlserver
            uses eventproducer

            ProjectionResult: entity key(Id) {
              Id: Text unique length(1, 64) prefixed("proj_")
              run: Run optional
              fired: Boolean default(false)
              LastNote: Text default("")
              OnFired: action (request: FiredPayload) {
                assign fired to true
                assign LastNote to request.note
              }
            }

            ObserveFired: bind EventProducer Fired to OnFired request
            """;
        var compiled = Compile(("eventproducer.poly", producer), ("consumer.poly", consumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        var dbContext = DbContextSource(compiled, "Consumer");

        await Assert.That(integration).Contains("else if (db.CanJoinSharedTransaction(tx))");
        await Assert.That(integration).Contains("db.Database.SetDbConnection(tx.Connection!, false);");
        await Assert.That(dbContext).Contains("public override bool CanJoinSharedTransaction");
        await Assert.That(dbContext).Contains("WorkspaceTransactionDatabase.IsSameTarget(\"sqlserver\", this.Database.GetDbConnection(), transaction)");
    }

    [Test]
    public async Task SharedTransactionBridge_GenericPersistenceConsumer_KeepsReferenceEqualJoinOnly() {
        const string producer = """
            domain EventProducer
            uses persistence

            public value FiredPayload { note: Text }

            public entity Run key(Id) {
              Id: Text unique prefixed("run_")
              fired: Boolean default(false)
              public action Fire (note: Text) { assign fired to true }
            }

            Fired: event FiredPayload on Run.Fire
            """;
        const string consumer = """
            domain Consumer
            uses persistence
            uses eventproducer

            ProjectionResult: entity key(Id) {
              Id: Text unique prefixed("proj_")
              run: Run optional
              fired: Boolean default(false)
              OnFired: action (request: FiredPayload) {
                assign fired to true
              }
            }

            ObserveFired: bind EventProducer Fired to OnFired request
            """;
        var compiled = Compile(("eventproducer.poly", producer), ("consumer.poly", consumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        var dbContext = DbContextSource(compiled, "Consumer");

        await Assert.That(integration).Contains("ReferenceEquals(db.Database.GetDbConnection(), tx.Connection)");
        await Assert.That(integration).DoesNotContain("CanJoinSharedTransaction");
        await Assert.That(integration).DoesNotContain("SetDbConnection");
        await Assert.That(dbContext).DoesNotContain("CanJoinSharedTransaction");
    }

    private static string ConsumerContextSource(string entityBody) {
        var consumer = $$"""
            domain Consumer
            uses sqlite
            uses producer

            {{entityBody}}
            """;
        var compiled = Compile(("producer.poly", Producer), ("consumer.poly", consumer));
        return DbContextSource(compiled, "Consumer");
    }
}
