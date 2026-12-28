using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// #1537 / #1677: a generated producer action and a synchronous cross-domain consumer handler on
/// one shared SQLite connection, or on the same SQLite file through separate connections, commit in
/// one database transaction. A producer save failure rolls back the consumer write too; a
/// caller-owned transaction keeps its scope and can append outbox rows before it commits or rolls
/// back, while separate databases keep their independent save behavior.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public class SharedTransactionEventPropagationIntegrationTests {
    private const string Producer = """
        domain Producer
        uses sqlite

        public value RunPublishedPayload {
          Id: Text
          note: Text
        }

        public entity Run key(Id) {
          Id: Text
          Title: Text
          Published: Boolean default(false)
          public action Publish (note: Text) {
            assign Published to true
          }
        }

        RunPublished: event RunPublishedPayload on Run.Publish
        """;

    private const string Consumer = """
        domain Consumer
        uses sqlite
        uses producer

        ProjectionResult: entity key(Id) {
          Id: Text
          published: Boolean default(false)
          note: Text default("")
          OnRunPublished: action (request: RunPublishedPayload)
            require request.Id == Id
          {
            assign published to true
            assign note to request.note
          }
        }

        ObserveRunPublished: bind Producer RunPublished to OnRunPublished request where Id == request.Id
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_SharedConnection_CommitsAndRollsBackTogether_SeparateDatabasesStayIndependent(
        CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "producer.poly"), Producer);
        await File.WriteAllTextAsync(Path.Combine(directory, "consumer.poly"), Consumer);
        var output = Path.Combine(directory, "out");

        var build = await PolyProcess.BuildAsync(directory, output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        var solutionBuild = await PolyProcess.RunAsync(new ChildSpec("build",
            [Path.Combine(output, "PolyWorkspace.slnx"), "-warnaserror", "-nodeReuse:false", "-p:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        var solutionLog = solutionBuild.Stdout + solutionBuild.Stderr;
        await Assert.That(solutionBuild.ExitCode).IsEqualTo(0).Because(solutionLog);
        await Assert.That(solutionLog.Contains(": warning ", StringComparison.OrdinalIgnoreCase)).IsFalse().Because(solutionLog);

        var harness = Path.Combine(directory, "Harness");
        Directory.CreateDirectory(harness);
        await File.WriteAllTextAsync(Path.Combine(harness, "Harness.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>disable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../out/Host/Host.csproj" />
                <PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="11.0.0" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), ProgramSource);

        var run = await PolyProcess.RunAsync(new ChildSpec("run",
            ["--project", Path.Combine(harness, "Harness.csproj"), "-nodeReuse:false", "--property:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }

    private const string ProgramSource = """
        using System;
        using System.Data;
        using System.IO;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Consumer;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.EntityFrameworkCore.Storage;
        using Poly.Generated.Contracts;
        using Poly.Generated.Host;
        using Poly.Generated.Producer;
        using Poly.Runtime;
        using Producer;

        internal static class Program {
            private sealed class RelayOutbox : TransactionalOutbox {
                public RelayOutbox() : base(OutboxBoundaryKind.CrossServiceRelay) { }
                public int Appends { get; private set; }

                protected override void AppendCore(IStorageUnitOfWork unitOfWork, TransactionalOutboxRecord record) {
                    if (unitOfWork is not ProducerDbContext db)
                        throw new InvalidOperationException("The producer DbContext is the expected unit of work.");
                    var transaction = db.Database.CurrentTransaction
                        ?? throw new InvalidOperationException("AppendCore requires an active transaction.");
                    using var command = db.Database.GetDbConnection().CreateCommand();
                    command.Transaction = transaction.GetDbTransaction();
                    command.CommandText =
                        "INSERT INTO OutboxMessages (EventId, ProducerDomain, EventName, IdempotencyKey, PayloadType, PayloadJson, AggregateType, AggregateId, EntitySnapshotJson) " +
                        "VALUES ($eventId, $producerDomain, $eventName, $idempotencyKey, $payloadType, $payloadJson, $aggregateType, $aggregateId, $entitySnapshotJson)";
                    Add(command, "$eventId", record.EventId);
                    Add(command, "$producerDomain", record.ProducerDomain);
                    Add(command, "$eventName", record.EventName);
                    Add(command, "$idempotencyKey", record.IdempotencyKey);
                    Add(command, "$payloadType", record.PayloadType);
                    Add(command, "$payloadJson", record.PayloadJson);
                    Add(command, "$aggregateType", record.AggregateType);
                    Add(command, "$aggregateId", record.AggregateId);
                    Add(command, "$entitySnapshotJson", record.EntitySnapshotJson);
                    command.ExecuteNonQuery();
                    Appends++;
                }

                private static void Add(System.Data.Common.DbCommand command, string name, object? value) {
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = name;
                    parameter.Value = value ?? (object)DBNull.Value;
                    command.Parameters.Add(parameter);
                }
            }

            private static T Must<T>(DomainResult<T> result) =>
                result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

            private static void ExecuteScript(SqliteConnection connection, string script) {
                using var command = connection.CreateCommand();
                command.CommandText = script;
                command.ExecuteNonQuery();
            }

            private static int CountOutboxRows(DbContextOptions<ProducerDbContext> options, string eventId) {
                using var db = new ProducerDbContext(options);
                var connection = db.Database.GetDbConnection();
                var shouldClose = connection.State != ConnectionState.Open;
                if (shouldClose)
                    connection.Open();
                try {
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT COUNT(*) FROM OutboxMessages WHERE EventId = $eventId";
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = "$eventId";
                    parameter.Value = eventId;
                    command.Parameters.Add(parameter);
                    return Convert.ToInt32(command.ExecuteScalar());
                }
                finally {
                    if (shouldClose)
                        connection.Close();
                }
            }

            private static async Task<string?> RunSharedConnectionFlow() {
                using var connection = new SqliteConnection("Data Source=:memory:");
                connection.Open();
                var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;

                string producerScript;
                using (var db = new ProducerDbContext(producerOptions))
                    producerScript = db.Database.GenerateCreateScript();
                ExecuteScript(connection, producerScript);
                string consumerScript;
                using (var db = new ConsumerDbContext(consumerOptions))
                    consumerScript = db.Database.GenerateCreateScript();
                ExecuteScript(connection, consumerScript);

                using (var db = new ProducerDbContext(producerOptions)) {
                    db.Runs.Add(Must(Run.Create("p1", "seed-1", db)));
                    db.Runs.Add(Must(Run.Create("p2", "seed-2", db)));
                    db.SaveChanges();
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    db.ProjectionResults.Add(Must(ProjectionResult.Create("p1", db)));
                    db.ProjectionResults.Add(Must(ProjectionResult.Create("p2", db)));
                    db.SaveChanges();
                }

                var bridge = new ConsumerObserveRunPublishedEventHandler(consumerOptions);
                var dispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = bridge.Handle,
                };
                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, dispatcher);
                    var published = await actions.PublishAsync("p1", "first", CancellationToken.None);
                    if (!published.IsSuccess)
                        return "shared publish failed: " + published.ErrorMessage;
                }
                if (WorkspaceTransactionScope.TryGetCurrent(out _))
                    return "ambient transaction leaked after shared commit";
                using (var db = new ProducerDbContext(producerOptions)) {
                    if (!db.Runs.Single(row => row.Id == "p1").Published)
                        return "shared producer state was not committed";
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    var row = db.ProjectionResults.Single(row => row.Id == "p1");
                    if (!row.Published || row.Note != "first")
                        return "shared consumer state was not committed";
                    var untouched = db.ProjectionResults.Single(row => row.Id == "p2");
                    if (untouched.Published || untouched.Note.Length != 0)
                        return "shared dispatch mutated an unrelated consumer row";
                }

                // Force the producer save to lose its optimistic-concurrency update after the
                // consumer handler has saved inside the shared transaction.
                var failingBridge = new ConsumerObserveRunPublishedEventHandler(consumerOptions);
                var bumpingDispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = envelope => {
                        var handled = failingBridge.Handle(envelope);
                        if (!handled.Succeeded)
                            return handled;
                        var transaction = WorkspaceTransactionScope.CurrentTransaction;
                        if (transaction is null)
                            return ContractCallResult.Failure("no ambient transaction", ContractErrorKind.Constraint);
                        using var command = connection.CreateCommand();
                        command.Transaction = (SqliteTransaction)transaction;
                        command.CommandText = "UPDATE Runs SET Version = Version + 1 WHERE id = $id";
                        var parameter = command.CreateParameter();
                        parameter.ParameterName = "$id";
                        parameter.Value = "p2";
                        command.Parameters.Add(parameter);
                        command.ExecuteNonQuery();
                        return handled;
                    },
                };
                DomainResult failed;
                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, bumpingDispatcher);
                    failed = await actions.PublishAsync("p2", "rolled-back", CancellationToken.None);
                }
                if (failed.IsSuccess || failed.Error?.Kind != DomainFailureKind.Conflict)
                    return $"expected producer save Conflict failure, got success={failed.IsSuccess} kind={failed.Error?.Kind}";
                if (WorkspaceTransactionScope.TryGetCurrent(out _))
                    return "ambient transaction leaked after rollback";
                using (var db = new ProducerDbContext(producerOptions)) {
                    var row = db.Runs.Single(row => row.Id == "p2");
                    if (row.Published || row.Title != "seed-2")
                        return "failed producer save persisted producer state";
                    if (!db.Runs.Single(row => row.Id == "p1").Published)
                        return "rollback reverted the earlier committed producer row";
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    var row = db.ProjectionResults.Single(row => row.Id == "p2");
                    if (row.Published || row.Note.Length != 0)
                        return "failed producer save did not roll back the consumer write";
                    var committed = db.ProjectionResults.Single(row => row.Id == "p1");
                    if (!committed.Published || committed.Note != "first")
                        return "rollback reverted the earlier committed consumer row";
                }
                return null;
            }

            private static async Task<string?> RunSameFileSeparateConnectionsFlow(string directory) {
                var path = Path.Combine(directory, "shared-file.sqlite");
                var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                    .UseSqlite("Data Source=" + path).Options;
                var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                    .UseSqlite("DataSource=" + Path.Combine(directory, ".", "shared-file.sqlite")).Options;
                using (var setup = new SqliteConnection("Data Source=" + path)) {
                    setup.Open();
                    using (var db = new ProducerDbContext(producerOptions))
                        ExecuteScript(setup, db.Database.GenerateCreateScript());
                    using (var db = new ConsumerDbContext(consumerOptions))
                        ExecuteScript(setup, db.Database.GenerateCreateScript());
                }
                using (var db = new ProducerDbContext(producerOptions)) {
                    db.Runs.Add(Must(Run.Create("f1", "seed-f1", db)));
                    db.Runs.Add(Must(Run.Create("f2", "seed-f2", db)));
                    db.SaveChanges();
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    db.ProjectionResults.Add(Must(ProjectionResult.Create("f1", db)));
                    db.ProjectionResults.Add(Must(ProjectionResult.Create("f2", db)));
                    db.SaveChanges();
                }

                var bridge = new ConsumerObserveRunPublishedEventHandler(consumerOptions);
                var dispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = bridge.Handle,
                };
                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, dispatcher);
                    var published = await actions.PublishAsync("f1", "same-file-first", CancellationToken.None);
                    if (!published.IsSuccess)
                        return "same-file publish failed: " + published.ErrorMessage;
                }
                if (WorkspaceTransactionScope.TryGetCurrent(out _))
                    return "ambient transaction leaked after same-file commit";
                using (var db = new ProducerDbContext(producerOptions)) {
                    if (!db.Runs.Single(row => row.Id == "f1").Published)
                        return "same-file producer state was not committed";
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    var row = db.ProjectionResults.Single(row => row.Id == "f1");
                    if (!row.Published || row.Note != "same-file-first")
                        return "same-file consumer state was not committed";
                    var untouched = db.ProjectionResults.Single(row => row.Id == "f2");
                    if (untouched.Published || untouched.Note.Length != 0)
                        return "same-file dispatch mutated an unrelated consumer row";
                }

                var failingBridge = new ConsumerObserveRunPublishedEventHandler(consumerOptions);
                var bumpingDispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = envelope => {
                        var handled = failingBridge.Handle(envelope);
                        if (!handled.Succeeded)
                            return handled;
                        var transaction = WorkspaceTransactionScope.CurrentTransaction;
                        if (transaction?.Connection is null)
                            return ContractCallResult.Failure("no ambient transaction connection", ContractErrorKind.Constraint);
                        using var command = transaction.Connection.CreateCommand();
                        command.Transaction = (SqliteTransaction)transaction;
                        command.CommandText = "UPDATE Runs SET Version = Version + 1 WHERE id = $id";
                        var parameter = command.CreateParameter();
                        parameter.ParameterName = "$id";
                        parameter.Value = "f2";
                        command.Parameters.Add(parameter);
                        command.ExecuteNonQuery();
                        return handled;
                    },
                };
                DomainResult failed;
                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, bumpingDispatcher);
                    failed = await actions.PublishAsync("f2", "same-file-rolled-back", CancellationToken.None);
                }
                if (failed.IsSuccess || failed.Error?.Kind != DomainFailureKind.Conflict)
                    return $"expected same-file producer save Conflict failure, got success={failed.IsSuccess} kind={failed.Error?.Kind}";
                if (WorkspaceTransactionScope.TryGetCurrent(out _))
                    return "ambient transaction leaked after same-file rollback";
                using (var db = new ProducerDbContext(producerOptions)) {
                    var row = db.Runs.Single(row => row.Id == "f2");
                    if (row.Published || row.Title != "seed-f2")
                        return "same-file failed producer save persisted producer state";
                    if (!db.Runs.Single(row => row.Id == "f1").Published)
                        return "same-file rollback reverted the earlier committed producer row";
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    var row = db.ProjectionResults.Single(row => row.Id == "f2");
                    if (row.Published || row.Note.Length != 0)
                        return "same-file failed producer save did not roll back the consumer write";
                    var committed = db.ProjectionResults.Single(row => row.Id == "f1");
                    if (!committed.Published || committed.Note != "same-file-first")
                        return "same-file rollback reverted the earlier committed consumer row";
                }
                return null;
            }

            private static async Task<string?> RunCallerOwnedTransactionFlow(string directory) {
                var path = Path.Combine(directory, "caller-owned.sqlite");
                var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                    .UseSqlite("Data Source=" + path).Options;
                var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                    .UseSqlite("Data Source=" + path).Options;
                using (var setup = new SqliteConnection("Data Source=" + path)) {
                    setup.Open();
                    using (var db = new ProducerDbContext(producerOptions))
                        ExecuteScript(setup, db.Database.GenerateCreateScript());
                    using (var db = new ConsumerDbContext(consumerOptions))
                        ExecuteScript(setup, db.Database.GenerateCreateScript());
                    ExecuteScript(setup,
                        "CREATE TABLE OutboxMessages (EventId TEXT PRIMARY KEY, ProducerDomain TEXT NOT NULL, EventName TEXT NOT NULL, " +
                        "IdempotencyKey TEXT NOT NULL, PayloadType TEXT NOT NULL, PayloadJson TEXT NOT NULL, AggregateType TEXT NULL, " +
                        "AggregateId TEXT NULL, EntitySnapshotJson TEXT NULL)");
                }
                using (var db = new ProducerDbContext(producerOptions)) {
                    db.Runs.Add(Must(Run.Create("c1", "seed-c1", db)));
                    db.Runs.Add(Must(Run.Create("c2", "seed-c2", db)));
                    db.SaveChanges();
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    db.ProjectionResults.Add(Must(ProjectionResult.Create("c1", db)));
                    db.ProjectionResults.Add(Must(ProjectionResult.Create("c2", db)));
                    db.SaveChanges();
                }

                var bridge = new ConsumerObserveRunPublishedEventHandler(consumerOptions);
                var dispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = bridge.Handle,
                };
                var outbox = new RelayOutbox();

                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    using var transaction = producerDb.Database.BeginTransaction();
                    var actions = new RunActions(producerDb, dispatcher);
                    var published = await actions.PublishAsync("c1", "caller-commit", CancellationToken.None);
                    if (!published.IsSuccess)
                        return "caller-owned publish failed: " + published.ErrorMessage;
                    if (WorkspaceTransactionScope.TryGetCurrent(out _))
                        return "ambient transaction leaked from caller-owned handler";
                    var entity = producerDb.Runs.Single(row => row.Id == "c1");
                    var payload = new RunPublishedPayload { Id = "c1", Note = "caller-outbox" };
                    var record = ProducerOutbox.CreateRunPublishedRecord(
                        "evt-caller-commit", "idem-caller-commit", "producer", "RunPublished", entity, payload, "c1");
                    outbox.AppendInTransaction(producerDb, record);
                    transaction.Commit();
                }
                using (var db = new ProducerDbContext(producerOptions)) {
                    if (!db.Runs.Single(row => row.Id == "c1").Published)
                        return "caller-owned commit did not persist producer state";
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    var row = db.ProjectionResults.Single(row => row.Id == "c1");
                    if (!row.Published || row.Note != "caller-commit")
                        return "caller-owned commit did not persist consumer state";
                }
                if (CountOutboxRows(producerOptions, "evt-caller-commit") != 1)
                    return "caller-owned commit did not persist the outbox row";

                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    using var transaction = producerDb.Database.BeginTransaction();
                    var actions = new RunActions(producerDb, dispatcher);
                    var published = await actions.PublishAsync("c2", "caller-rollback", CancellationToken.None);
                    if (!published.IsSuccess)
                        return "caller-owned rollback publish failed: " + published.ErrorMessage;
                    var entity = producerDb.Runs.Single(row => row.Id == "c2");
                    var payload = new RunPublishedPayload { Id = "c2", Note = "caller-rollback-outbox" };
                    var record = ProducerOutbox.CreateRunPublishedRecord(
                        "evt-caller-rollback", "idem-caller-rollback", "producer", "RunPublished", entity, payload, "c2");
                    outbox.AppendInTransaction(producerDb, record);
                    transaction.Rollback();
                }
                using (var db = new ProducerDbContext(producerOptions)) {
                    var row = db.Runs.Single(row => row.Id == "c2");
                    if (row.Published || row.Title != "seed-c2")
                        return "caller-owned rollback persisted producer state";
                    if (!db.Runs.Single(row => row.Id == "c1").Published)
                        return "caller-owned rollback reverted the earlier committed producer row";
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    var row = db.ProjectionResults.Single(row => row.Id == "c2");
                    if (row.Published || row.Note.Length != 0)
                        return "caller-owned rollback persisted consumer state";
                    var committed = db.ProjectionResults.Single(row => row.Id == "c1");
                    if (!committed.Published || committed.Note != "caller-commit")
                        return "caller-owned rollback reverted the earlier committed consumer row";
                }
                if (CountOutboxRows(producerOptions, "evt-caller-rollback") != 0)
                    return "caller-owned rollback persisted the outbox row";
                if (CountOutboxRows(producerOptions, "evt-caller-commit") != 1)
                    return "caller-owned rollback reverted the earlier committed outbox row";

                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var entity = producerDb.Runs.Single(row => row.Id == "c1");
                    var payload = new RunPublishedPayload { Id = "c1", Note = "outside" };
                    var record = ProducerOutbox.CreateRunPublishedRecord(
                        "evt-outside", "idem-outside", "producer", "RunPublished", entity, payload, "c1");
                    try {
                        outbox.AppendInTransaction(producerDb, record);
                        return "AppendInTransaction accepted an inactive unit of work";
                    }
                    catch (InvalidOperationException) { }
                }
                if (CountOutboxRows(producerOptions, "evt-outside") != 0)
                    return "inactive outbox append reached the table";
                return null;
            }

            private static async Task<string?> RunSeparateDatabaseFlow(string directory) {
                var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                    .UseSqlite("Data Source=" + Path.Combine(directory, "producer.sqlite")).Options;
                var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                    .UseSqlite("Data Source=" + Path.Combine(directory, "consumer.sqlite")).Options;
                using (var db = new ProducerDbContext(producerOptions)) {
                    db.Database.EnsureCreated();
                    db.Runs.Add(Must(Run.Create("p3", "seed-3", db)));
                    db.SaveChanges();
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    db.Database.EnsureCreated();
                    db.ProjectionResults.Add(Must(ProjectionResult.Create("p3", db)));
                    db.SaveChanges();
                }

                var bridge = new ConsumerObserveRunPublishedEventHandler(consumerOptions);
                var dispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = bridge.Handle,
                };
                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, dispatcher);
                    var published = await actions.PublishAsync("p3", "separate", CancellationToken.None);
                    if (!published.IsSuccess)
                        return "separate-db publish failed: " + published.ErrorMessage;
                }
                using (var db = new ProducerDbContext(producerOptions)) {
                    if (!db.Runs.Single(row => row.Id == "p3").Published)
                        return "separate-db producer state was not committed";
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    var row = db.ProjectionResults.Single(row => row.Id == "p3");
                    if (!row.Published || row.Note != "separate")
                        return "separate-db consumer state was not preserved";
                }
                return null;
            }

            private static async Task<int> Main() {
                var directory = Path.Combine(Path.GetTempPath(), "polyws_shared_tx_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                try {
                    var sharedFailure = await RunSharedConnectionFlow();
                    if (sharedFailure is not null) {
                        Console.Error.WriteLine(sharedFailure);
                        return 1;
                    }
                    var sameFileFailure = await RunSameFileSeparateConnectionsFlow(directory);
                    if (sameFileFailure is not null) {
                        Console.Error.WriteLine(sameFileFailure);
                        return 2;
                    }
                    var callerFailure = await RunCallerOwnedTransactionFlow(directory);
                    if (callerFailure is not null) {
                        Console.Error.WriteLine(callerFailure);
                        return 3;
                    }
                    var separateFailure = await RunSeparateDatabaseFlow(directory);
                    if (separateFailure is not null) {
                        Console.Error.WriteLine(separateFailure);
                        return 4;
                    }
                    Console.WriteLine("ok");
                    return 0;
                }
                finally {
                    if (Directory.Exists(directory))
                        Directory.Delete(directory, recursive: true);
                }
            }
        }
        """;
}
