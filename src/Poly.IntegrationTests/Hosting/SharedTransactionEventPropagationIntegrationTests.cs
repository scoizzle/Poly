using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// #1537 / #1677: a generated producer action and a synchronous cross-domain consumer handler on
/// one shared SQLite connection, or on the same SQLite file through separate connections, commit in
/// one database transaction. Stateful consumers hydrate only rows related through their direct
/// relationship derived stored key; a producer save failure rolls back every related consumer write too;
/// a caller-owned transaction keeps its scope and can append outbox rows before it commits or rolls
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
          Id: Text unique prefixed("run_")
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
          Id: Text unique prefixed("proj_")
          run: Run optional
          published: Boolean default(false)
          note: Text default("")
          OnRunPublished: action (request: RunPublishedPayload) {
            assign published to true
            assign note to request.note
          }
        }

        ObserveRunPublished: bind Producer RunPublished to OnRunPublished request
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
        using System.Collections.Generic;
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

            private static string[] SeedRuns(DbContextOptions<ProducerDbContext> options, params string[] titles) {
                using var db = new ProducerDbContext(options);
                var ids = new List<string>();
                foreach (var title in titles) {
                    var run = Must(Run.Create(title));
                    if (!run.Id.StartsWith("run_", StringComparison.Ordinal))
                        throw new Exception("seeded producer id did not use its own prefix");
                    ids.Add(run.Id);
                    db.Runs.Add(run);
                }
                db.SaveChanges();
                if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
                    throw new Exception("seeded producer ids were not distinct");
                return ids.ToArray();
            }

            private static List<string> SeedConsumerRows(DbContextOptions<ConsumerDbContext> options, bool ensureCreated, params string[] runIds) {
                using var db = new ConsumerDbContext(options);
                if (ensureCreated)
                    db.Database.EnsureCreated();
                foreach (var runId in runIds)
                    db.ProjectionResults.Add(Must(ProjectionResult.Create(runId: runId)));
                db.SaveChanges();
                var rows = db.ProjectionResults.ToList().OrderBy(row => row.Id, StringComparer.Ordinal).ToList();
                if (rows.Count != runIds.Length
                    || rows.Any(row => !row.Id.StartsWith("proj_", StringComparison.Ordinal)
                        || runIds.Contains(row.Id, StringComparer.Ordinal))
                    || rows.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != rows.Count)
                    throw new Exception("seeded consumer ids were not independently prefixed");
                if (!rows.Select(row => row.RunId).OrderBy(id => id, StringComparer.Ordinal)
                        .SequenceEqual(runIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal))
                    throw new Exception("seeded consumer rows did not store the derived runId column");
                return rows.Select(row => row.Id).ToList();
            }

            private static string? VerifyConsumerRows(
                DbContextOptions<ConsumerDbContext> options,
                IReadOnlyList<string> expectedIds,
                string relatedRunId,
                bool expectRelatedUpdated,
                string expectedNote) {
                using var db = new ConsumerDbContext(options);
                var rows = db.ProjectionResults.ToList();
                if (rows.Count != expectedIds.Count
                    || !rows.Select(row => row.Id).OrderBy(id => id, StringComparer.Ordinal)
                        .SequenceEqual(expectedIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal))
                    return "consumer row count or ids changed";
                foreach (var row in rows) {
                    var related = row.RunId == relatedRunId;
                    var expectedPublished = related && expectRelatedUpdated;
                    var expectedRowNote = related && expectRelatedUpdated ? expectedNote : "";
                    if (row.Published != expectedPublished || row.Note != expectedRowNote)
                        return $"consumer row {row.Id} had published={row.Published} note='{row.Note}'";
                }
                return null;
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

                var runIds = SeedRuns(producerOptions, "seed-1", "seed-2", "seed-3");
                var run1Id = runIds[0];
                var run2Id = runIds[1];
                var run3Id = runIds[2];
                const string unrelatedRunId = "run_unrelated";
                var consumerIds = SeedConsumerRows(consumerOptions, false, run1Id, run1Id, run2Id, run2Id, unrelatedRunId);

                var bridge = new ConsumerObserveRunPublishedEventHandler(consumerOptions);
                var dispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = bridge.Handle,
                };
                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, dispatcher);
                    var published = await actions.PublishAsync(run1Id, "first", CancellationToken.None);
                    if (!published.IsSuccess)
                        return "shared publish failed: " + published.ErrorMessage;
                }
                if (WorkspaceTransactionScope.TryGetCurrent(out _))
                    return "ambient transaction leaked after shared commit";
                using (var db = new ProducerDbContext(producerOptions)) {
                    if (!db.Runs.Single(row => row.Id == run1Id).Published)
                        return "shared producer state was not committed";
                    if (db.Runs.Single(row => row.Id == run2Id).Published || db.Runs.Single(row => row.Id == run3Id).Published)
                        return "shared dispatch mutated an unrelated producer row";
                }
                var commitFailure = VerifyConsumerRows(consumerOptions, consumerIds, run1Id, true, "first");
                if (commitFailure is not null)
                    return "shared " + commitFailure;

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
                            return ContractCallResult.Failure("no ambient transaction", DomainFailureKind.Constraint);
                        using var command = connection.CreateCommand();
                        command.Transaction = (SqliteTransaction)transaction;
                        command.CommandText = "UPDATE Runs SET Version = Version + 1 WHERE id = $id";
                        var parameter = command.CreateParameter();
                        parameter.ParameterName = "$id";
                        parameter.Value = run2Id;
                        command.Parameters.Add(parameter);
                        command.ExecuteNonQuery();
                        return handled;
                    },
                };
                DomainResult failed;
                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, bumpingDispatcher);
                    failed = await actions.PublishAsync(run2Id, "rolled-back", CancellationToken.None);
                }
                if (failed.IsSuccess || failed.Error?.Kind != DomainFailureKind.Conflict)
                    return $"expected producer save Conflict failure, got success={failed.IsSuccess} kind={failed.Error?.Kind}";
                if (WorkspaceTransactionScope.TryGetCurrent(out _))
                    return "ambient transaction leaked after rollback";
                using (var db = new ProducerDbContext(producerOptions)) {
                    var row = db.Runs.Single(row => row.Id == run2Id);
                    if (row.Published || row.Title != "seed-2")
                        return "failed producer save persisted producer state";
                    if (!db.Runs.Single(row => row.Id == run1Id).Published)
                        return "rollback reverted the earlier committed producer row";
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    var related = db.ProjectionResults.Where(row => row.RunId == run2Id).ToList();
                    if (related.Count != 2 || related.Any(row => row.Published || row.Note.Length != 0))
                        return "failed producer save did not roll back every related consumer write";
                    var committed = db.ProjectionResults.Where(row => row.RunId == run1Id).ToList();
                    if (committed.Count != 2 || committed.Any(row => !row.Published || row.Note != "first"))
                        return "rollback reverted the earlier committed related consumer rows";
                    if (db.ProjectionResults.Single(row => row.RunId == unrelatedRunId).Published)
                        return "failed dispatch mutated an unrelated consumer row";
                }

                // Zero related consumer rows is a successful no-op, never MissingTarget.
                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, dispatcher);
                    var empty = await actions.PublishAsync(run3Id, "no-related", CancellationToken.None);
                    if (!empty.IsSuccess)
                        return "zero-related shared publish failed: " + empty.ErrorMessage;
                }
                using (var db = new ProducerDbContext(producerOptions)) {
                    if (!db.Runs.Single(row => row.Id == run3Id).Published)
                        return "zero-related shared publish persisted no producer state";
                }
                var noOpFailure = VerifyConsumerRows(consumerOptions, consumerIds, run1Id, true, "first");
                if (noOpFailure is not null)
                    return "zero-related shared publish " + noOpFailure;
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
                var runIds = SeedRuns(producerOptions, "seed-f1", "seed-f2", "seed-f3");
                var run1Id = runIds[0];
                var run2Id = runIds[1];
                var run3Id = runIds[2];
                const string unrelatedRunId = "run_unrelated_file";
                var consumerIds = SeedConsumerRows(consumerOptions, false, run1Id, run1Id, run2Id, run2Id, unrelatedRunId);

                var bridge = new ConsumerObserveRunPublishedEventHandler(consumerOptions);
                var dispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = bridge.Handle,
                };
                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, dispatcher);
                    var published = await actions.PublishAsync(run1Id, "same-file-first", CancellationToken.None);
                    if (!published.IsSuccess)
                        return "same-file publish failed: " + published.ErrorMessage;
                }
                if (WorkspaceTransactionScope.TryGetCurrent(out _))
                    return "ambient transaction leaked after same-file commit";
                using (var db = new ProducerDbContext(producerOptions)) {
                    if (!db.Runs.Single(row => row.Id == run1Id).Published)
                        return "same-file producer state was not committed";
                }
                var commitFailure = VerifyConsumerRows(consumerOptions, consumerIds, run1Id, true, "same-file-first");
                if (commitFailure is not null)
                    return "same-file " + commitFailure;

                var failingBridge = new ConsumerObserveRunPublishedEventHandler(consumerOptions);
                var bumpingDispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = envelope => {
                        var handled = failingBridge.Handle(envelope);
                        if (!handled.Succeeded)
                            return handled;
                        var transaction = WorkspaceTransactionScope.CurrentTransaction;
                        if (transaction?.Connection is null)
                            return ContractCallResult.Failure("no ambient transaction connection", DomainFailureKind.Constraint);
                        using var command = transaction.Connection.CreateCommand();
                        command.Transaction = (SqliteTransaction)transaction;
                        command.CommandText = "UPDATE Runs SET Version = Version + 1 WHERE id = $id";
                        var parameter = command.CreateParameter();
                        parameter.ParameterName = "$id";
                        parameter.Value = run2Id;
                        command.Parameters.Add(parameter);
                        command.ExecuteNonQuery();
                        return handled;
                    },
                };
                DomainResult failed;
                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, bumpingDispatcher);
                    failed = await actions.PublishAsync(run2Id, "same-file-rolled-back", CancellationToken.None);
                }
                if (failed.IsSuccess || failed.Error?.Kind != DomainFailureKind.Conflict)
                    return $"expected same-file producer save Conflict failure, got success={failed.IsSuccess} kind={failed.Error?.Kind}";
                if (WorkspaceTransactionScope.TryGetCurrent(out _))
                    return "ambient transaction leaked after same-file rollback";
                using (var db = new ProducerDbContext(producerOptions)) {
                    var row = db.Runs.Single(row => row.Id == run2Id);
                    if (row.Published || row.Title != "seed-f2")
                        return "same-file failed producer save persisted producer state";
                    if (!db.Runs.Single(row => row.Id == run1Id).Published)
                        return "same-file rollback reverted the earlier committed producer row";
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    var related = db.ProjectionResults.Where(row => row.RunId == run2Id).ToList();
                    if (related.Count != 2 || related.Any(row => row.Published || row.Note.Length != 0))
                        return "same-file failed producer save did not roll back every related consumer write";
                    var committed = db.ProjectionResults.Where(row => row.RunId == run1Id).ToList();
                    if (committed.Count != 2 || committed.Any(row => !row.Published || row.Note != "same-file-first"))
                        return "same-file rollback reverted the earlier committed related consumer rows";
                    if (db.ProjectionResults.Single(row => row.RunId == unrelatedRunId).Published)
                        return "same-file failed dispatch mutated an unrelated consumer row";
                }

                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, dispatcher);
                    var empty = await actions.PublishAsync(run3Id, "same-file-no-related", CancellationToken.None);
                    if (!empty.IsSuccess)
                        return "zero-related same-file publish failed: " + empty.ErrorMessage;
                }
                using (var db = new ProducerDbContext(producerOptions)) {
                    if (!db.Runs.Single(row => row.Id == run3Id).Published)
                        return "zero-related same-file publish persisted no producer state";
                }
                var noOpFailure = VerifyConsumerRows(consumerOptions, consumerIds, run1Id, true, "same-file-first");
                if (noOpFailure is not null)
                    return "zero-related same-file publish " + noOpFailure;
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
                var runIds = SeedRuns(producerOptions, "seed-c1", "seed-c2");
                var run1Id = runIds[0];
                var run2Id = runIds[1];
                const string unrelatedRunId = "run_unrelated_caller";
                var consumerIds = SeedConsumerRows(consumerOptions, false, run1Id, run1Id, run2Id, run2Id, unrelatedRunId);

                var bridge = new ConsumerObserveRunPublishedEventHandler(consumerOptions);
                var dispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = bridge.Handle,
                };
                var outbox = new RelayOutbox();

                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    using var transaction = producerDb.Database.BeginTransaction();
                    var actions = new RunActions(producerDb, dispatcher);
                    var published = await actions.PublishAsync(run1Id, "caller-commit", CancellationToken.None);
                    if (!published.IsSuccess)
                        return "caller-owned publish failed: " + published.ErrorMessage;
                    if (WorkspaceTransactionScope.TryGetCurrent(out _))
                        return "ambient transaction leaked from caller-owned handler";
                    var entity = producerDb.Runs.Single(row => row.Id == run1Id);
                    var payload = new RunPublishedPayload { Id = run1Id, Note = "caller-outbox" };
                    var record = ProducerOutbox.CreateRunPublishedRecord(
                        "evt-caller-commit", "idem-caller-commit", "producer", "RunPublished", entity, payload, run1Id);
                    outbox.AppendInTransaction(producerDb, record);
                    transaction.Commit();
                }
                using (var db = new ProducerDbContext(producerOptions)) {
                    if (!db.Runs.Single(row => row.Id == run1Id).Published)
                        return "caller-owned commit did not persist producer state";
                }
                var commitFailure = VerifyConsumerRows(consumerOptions, consumerIds, run1Id, true, "caller-commit");
                if (commitFailure is not null)
                    return "caller-owned " + commitFailure;
                if (CountOutboxRows(producerOptions, "evt-caller-commit") != 1)
                    return "caller-owned commit did not persist the outbox row";

                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    using var transaction = producerDb.Database.BeginTransaction();
                    var actions = new RunActions(producerDb, dispatcher);
                    var published = await actions.PublishAsync(run2Id, "caller-rollback", CancellationToken.None);
                    if (!published.IsSuccess)
                        return "caller-owned rollback publish failed: " + published.ErrorMessage;
                    var entity = producerDb.Runs.Single(row => row.Id == run2Id);
                    var payload = new RunPublishedPayload { Id = run2Id, Note = "caller-rollback-outbox" };
                    var record = ProducerOutbox.CreateRunPublishedRecord(
                        "evt-caller-rollback", "idem-caller-rollback", "producer", "RunPublished", entity, payload, run2Id);
                    outbox.AppendInTransaction(producerDb, record);
                    transaction.Rollback();
                }
                using (var db = new ProducerDbContext(producerOptions)) {
                    var row = db.Runs.Single(row => row.Id == run2Id);
                    if (row.Published || row.Title != "seed-c2")
                        return "caller-owned rollback persisted producer state";
                    if (!db.Runs.Single(row => row.Id == run1Id).Published)
                        return "caller-owned rollback reverted the earlier committed producer row";
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    var related = db.ProjectionResults.Where(row => row.RunId == run2Id).ToList();
                    if (related.Count != 2 || related.Any(row => row.Published || row.Note.Length != 0))
                        return "caller-owned rollback persisted related consumer state";
                    var committed = db.ProjectionResults.Where(row => row.RunId == run1Id).ToList();
                    if (committed.Count != 2 || committed.Any(row => !row.Published || row.Note != "caller-commit"))
                        return "caller-owned rollback reverted the earlier committed related consumer rows";
                    if (db.ProjectionResults.Single(row => row.RunId == unrelatedRunId).Published)
                        return "caller-owned rollback mutated an unrelated consumer row";
                }
                if (CountOutboxRows(producerOptions, "evt-caller-rollback") != 0)
                    return "caller-owned rollback persisted the outbox row";
                if (CountOutboxRows(producerOptions, "evt-caller-commit") != 1)
                    return "caller-owned rollback reverted the earlier committed outbox row";

                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var entity = producerDb.Runs.Single(row => row.Id == run1Id);
                    var payload = new RunPublishedPayload { Id = run1Id, Note = "outside" };
                    var record = ProducerOutbox.CreateRunPublishedRecord(
                        "evt-outside", "idem-outside", "producer", "RunPublished", entity, payload, run1Id);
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

            private static async Task<string?> RunAmbientSeparateContextFlow(string directory) {
                var path = Path.Combine(directory, "ambient-separate.sqlite");
                var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                    .UseSqlite("Data Source=" + path + ";Default Timeout=1").Options;
                var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                    .UseSqlite("DataSource=" + Path.Combine(directory, ".", "ambient-separate.sqlite") + ";Default Timeout=1").Options;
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
                var runIds = SeedRuns(producerOptions, "seed-a1", "seed-a2");
                var run1Id = runIds[0];
                var run2Id = runIds[1];
                const string unrelatedRunId = "run_unrelated_ambient";
                var consumerIds = SeedConsumerRows(consumerOptions, false, run1Id, run1Id, run2Id, run2Id, unrelatedRunId);

                // Factory-created consumer contexts per handler over a separate connection object.
                var bridge = new ConsumerObserveRunPublishedEventHandler(() => new ConsumerDbContext(consumerOptions));
                var dispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = bridge.Handle,
                };
                var outbox = new RelayOutbox();

                using (var callerDb = new ProducerDbContext(producerOptions)) {
                    using var transaction = callerDb.Database.BeginTransaction();
                    using (WorkspaceTransactionScope.Enter(transaction.GetDbTransaction())) {
                        // A different DbContext/connection to the same SQLite file joins the caller's ambient transaction.
                        using var actionDb = new ProducerDbContext(producerOptions);
                        var actions = new RunActions(actionDb, dispatcher);
                        var published = await actions.PublishAsync(run1Id, "ambient-commit", CancellationToken.None);
                        if (!published.IsSuccess)
                            return "ambient separate-context commit publish failed: " + published.ErrorMessage;
                    }
                    if (WorkspaceTransactionScope.TryGetCurrent(out _))
                        return "ambient separate-context scope leaked after commit action";
                    var entity = callerDb.Runs.Single(row => row.Id == run1Id);
                    var payload = new RunPublishedPayload { Id = run1Id, Note = "ambient-outbox-commit" };
                    outbox.AppendInTransaction(callerDb,
                        ProducerOutbox.CreateRunPublishedRecord(
                            "evt-ambient-commit", "idem-ambient-commit", "producer", "RunPublished", entity, payload, run1Id));
                    transaction.Commit();
                }
                using (var db = new ProducerDbContext(producerOptions)) {
                    if (!db.Runs.Single(row => row.Id == run1Id).Published)
                        return "ambient separate-context commit persisted no producer state";
                }
                var commitFailure = VerifyConsumerRows(consumerOptions, consumerIds, run1Id, true, "ambient-commit");
                if (commitFailure is not null)
                    return "ambient separate-context commit " + commitFailure;
                if (CountOutboxRows(producerOptions, "evt-ambient-commit") != 1)
                    return "ambient separate-context commit persisted no outbox row";

                using (var callerDb = new ProducerDbContext(producerOptions)) {
                    using var transaction = callerDb.Database.BeginTransaction();
                    using (WorkspaceTransactionScope.Enter(transaction.GetDbTransaction())) {
                        using var actionDb = new ProducerDbContext(producerOptions);
                        var actions = new RunActions(actionDb, dispatcher);
                        var published = await actions.PublishAsync(run2Id, "ambient-rollback", CancellationToken.None);
                        if (!published.IsSuccess)
                            return "ambient separate-context rollback publish failed: " + published.ErrorMessage;
                    }
                    if (WorkspaceTransactionScope.TryGetCurrent(out _))
                        return "ambient separate-context scope leaked after rollback action";
                    var entity = callerDb.Runs.Single(row => row.Id == run2Id);
                    var payload = new RunPublishedPayload { Id = run2Id, Note = "ambient-outbox-rollback" };
                    outbox.AppendInTransaction(callerDb,
                        ProducerOutbox.CreateRunPublishedRecord(
                            "evt-ambient-rollback", "idem-ambient-rollback", "producer", "RunPublished", entity, payload, run2Id));
                    transaction.Rollback();
                }
                using (var db = new ProducerDbContext(producerOptions)) {
                    var row = db.Runs.Single(row => row.Id == run2Id);
                    if (row.Published || row.Title != "seed-a2")
                        return "ambient separate-context rollback persisted producer state";
                    if (!db.Runs.Single(row => row.Id == run1Id).Published)
                        return "ambient separate-context rollback reverted the earlier committed producer row";
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    var related = db.ProjectionResults.Where(row => row.RunId == run2Id).ToList();
                    if (related.Count != 2 || related.Any(row => row.Published || row.Note.Length != 0))
                        return "ambient separate-context rollback persisted related consumer state";
                    var committed = db.ProjectionResults.Where(row => row.RunId == run1Id).ToList();
                    if (committed.Count != 2 || committed.Any(row => !row.Published || row.Note != "ambient-commit"))
                        return "ambient separate-context rollback reverted the earlier committed related consumer rows";
                    if (db.ProjectionResults.Single(row => row.RunId == unrelatedRunId).Published)
                        return "ambient separate-context rollback mutated an unrelated consumer row";
                }
                if (CountOutboxRows(producerOptions, "evt-ambient-rollback") != 0)
                    return "ambient separate-context rollback persisted the outbox row";
                if (CountOutboxRows(producerOptions, "evt-ambient-commit") != 1)
                    return "ambient separate-context rollback reverted the earlier committed outbox row";
                return null;
            }

            private static async Task<string?> RunSeparateDatabaseFlow(string directory) {
                var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                    .UseSqlite("Data Source=" + Path.Combine(directory, "producer.sqlite")).Options;
                var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                    .UseSqlite("Data Source=" + Path.Combine(directory, "consumer.sqlite")).Options;
                using (var db = new ProducerDbContext(producerOptions))
                    db.Database.EnsureCreated();
                var runIds = SeedRuns(producerOptions, "seed-3", "seed-4");
                var runId = runIds[0];
                var failedRunId = runIds[1];
                const string unrelatedRunId = "run_unrelated_separate";
                var consumerIds = SeedConsumerRows(consumerOptions, true, runId, runId, failedRunId, failedRunId, unrelatedRunId);

                var bridge = new ConsumerObserveRunPublishedEventHandler(consumerOptions);
                var dispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = bridge.Handle,
                };
                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, dispatcher);
                    var published = await actions.PublishAsync(runId, "separate", CancellationToken.None);
                    if (!published.IsSuccess)
                        return "separate-db publish failed: " + published.ErrorMessage;
                }
                using (var db = new ProducerDbContext(producerOptions)) {
                    if (!db.Runs.Single(row => row.Id == runId).Published)
                        return "separate-db producer state was not committed";
                    if (db.Runs.Single(row => row.Id == failedRunId).Published)
                        return "separate-db seeded failure row was unexpectedly published";
                }
                var verifyFailure = VerifyConsumerRows(consumerOptions, consumerIds, runId, true, "separate");
                if (verifyFailure is not null)
                    return "separate-db " + verifyFailure;

                // A consumer on a different database target keeps its own independent save:
                // the consumer commits while the producer transaction rolls back on a conflict.
                var failingBridge = new ConsumerObserveRunPublishedEventHandler(consumerOptions);
                var bumpingDispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = envelope => {
                        var handled = failingBridge.Handle(envelope);
                        if (!handled.Succeeded)
                            return handled;
                        var transaction = WorkspaceTransactionScope.CurrentTransaction;
                        if (transaction?.Connection is null)
                            return ContractCallResult.Failure("no ambient producer transaction connection", DomainFailureKind.Constraint);
                        using var command = transaction.Connection.CreateCommand();
                        command.Transaction = (SqliteTransaction)transaction;
                        command.CommandText = "UPDATE Runs SET Version = Version + 1 WHERE id = $id";
                        var parameter = command.CreateParameter();
                        parameter.ParameterName = "$id";
                        parameter.Value = failedRunId;
                        command.Parameters.Add(parameter);
                        command.ExecuteNonQuery();
                        return handled;
                    },
                };
                DomainResult failed;
                using (var producerDb = new ProducerDbContext(producerOptions)) {
                    var actions = new RunActions(producerDb, bumpingDispatcher);
                    failed = await actions.PublishAsync(failedRunId, "separate-rolled-back", CancellationToken.None);
                }
                if (failed.IsSuccess || failed.Error?.Kind != DomainFailureKind.Conflict)
                    return $"expected separate-db producer Conflict failure, got success={failed.IsSuccess} kind={failed.Error?.Kind}";
                using (var db = new ProducerDbContext(producerOptions)) {
                    var row = db.Runs.Single(candidate => candidate.Id == failedRunId);
                    if (row.Published || row.Title != "seed-4")
                        return "separate-db failed producer save persisted producer state";
                    if (!db.Runs.Single(candidate => candidate.Id == runId).Published)
                        return "separate-db rollback reverted the earlier committed producer row";
                }
                using (var db = new ConsumerDbContext(consumerOptions)) {
                    var related = db.ProjectionResults.Where(row => row.RunId == failedRunId).ToList();
                    if (related.Count != 2 || related.Any(row => !row.Published || row.Note != "separate-rolled-back"))
                        return "separate-db independent consumer did not keep its own committed write";
                    var committed = db.ProjectionResults.Where(row => row.RunId == runId).ToList();
                    if (committed.Count != 2 || committed.Any(row => !row.Published || row.Note != "separate"))
                        return "separate-db earlier consumer row changed";
                    if (db.ProjectionResults.Single(row => row.RunId == unrelatedRunId).Published)
                        return "separate-db failed dispatch mutated an unrelated consumer row";
                }
                return null;
            }

            // #1677 follow-up: the producer handler on a separate same-file connection joins the caller's ambient
            // transaction before its root load, so it reads the caller's uncommitted write (and its version)
            // instead of the last committed row, and every write commits or rolls back with the caller.
            private static async Task<string?> RunAmbientSeparateContextReadsCallerWriteFlow(string directory) {
                var path = Path.Combine(directory, "ambient-caller-write.sqlite");
                var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                    .UseSqlite("Data Source=" + path + ";Default Timeout=1").Options;
                var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                    .UseSqlite("Data Source=" + path + ";Default Timeout=1").Options;
                using (var setup = new SqliteConnection("Data Source=" + path)) {
                    setup.Open();
                    using (var db = new ProducerDbContext(producerOptions))
                        ExecuteScript(setup, db.Database.GenerateCreateScript());
                    using (var db = new ConsumerDbContext(consumerOptions))
                        ExecuteScript(setup, db.Database.GenerateCreateScript());
                }
                var runIds = SeedRuns(producerOptions, "seed-w1", "seed-w2", "seed-w3", "seed-w4");
                SeedConsumerRows(consumerOptions, false, runIds[0], runIds[1], runIds[2], runIds[3]);
                var bridge = new ConsumerObserveRunPublishedEventHandler(() => new ConsumerDbContext(consumerOptions));
                var dispatcher = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = bridge.Handle,
                };

                string? RunState(string runId, bool published, string title) {
                    using var db = new ProducerDbContext(producerOptions);
                    var row = db.Runs.Single(candidate => candidate.Id == runId);
                    return row.Published == published && row.Title == title
                        ? null
                        : $"run {runId} had published={row.Published} title='{row.Title}', expected published={published} title='{title}'";
                }
                string? ConsumerState(string runId, bool published, string note) {
                    using var db = new ConsumerDbContext(consumerOptions);
                    var row = db.ProjectionResults.Single(candidate => candidate.RunId == runId);
                    return row.Published == published && row.Note == note
                        ? null
                        : $"consumer row for {runId} had published={row.Published} note='{row.Note}'";
                }

                // Caller writes the root (bumping its version), then a separate same-file context publishes it.
                async Task<DomainResult> PublishAfterCallerWrite(
                    ProducerDbContext callerDb, string runId, string title, string note, ProducerRunPublishedEventDispatcher handlers) {
                    callerDb.Database.ExecuteSqlRaw(
                        "UPDATE Runs SET Title = {0}, Version = Version + 1 WHERE Id = {1}", title, runId);
                    using (WorkspaceTransactionScope.Enter(callerDb.Database.CurrentTransaction!.GetDbTransaction())) {
                        using var actionDb = new ProducerDbContext(producerOptions);
                        var actions = new RunActions(actionDb, handlers);
                        return await actions.PublishAsync(runId, note, CancellationToken.None);
                    }
                }

                using (var callerDb = new ProducerDbContext(producerOptions)) {
                    using var transaction = callerDb.Database.BeginTransaction();
                    var published = await PublishAfterCallerWrite(callerDb, runIds[0], "caller-commit", "joined-commit", dispatcher);
                    if (!published.IsSuccess)
                        return $"ambient caller-write publish failed: kind={published.Error?.Kind} {published.ErrorMessage}";
                    transaction.Commit();
                }
                var failure = RunState(runIds[0], true, "caller-commit") ?? ConsumerState(runIds[0], true, "joined-commit");
                if (failure is not null)
                    return "ambient caller-write commit " + failure;

                using (var callerDb = new ProducerDbContext(producerOptions)) {
                    using var transaction = callerDb.Database.BeginTransaction();
                    var published = await PublishAfterCallerWrite(callerDb, runIds[1], "caller-rollback", "joined-rollback", dispatcher);
                    if (!published.IsSuccess)
                        return $"ambient caller-write rollback publish failed: kind={published.Error?.Kind} {published.ErrorMessage}";
                    transaction.Rollback();
                }
                failure = RunState(runIds[1], false, "seed-w2") ?? ConsumerState(runIds[1], false, "");
                if (failure is not null)
                    return "ambient caller-write rollback " + failure;

                // A later concurrency failure inside the joined transaction fails the producer save; the caller
                // rolls back its own write, the producer state and the consumer write together.
                var bumping = new ProducerRunPublishedEventDispatcher {
                    ConsumerObserveRunPublishedHandler = envelope => {
                        var handled = bridge.Handle(envelope);
                        if (!handled.Succeeded)
                            return handled;
                        var ambient = WorkspaceTransactionScope.CurrentTransaction;
                        if (ambient?.Connection is null)
                            return ContractCallResult.Failure("no ambient transaction connection", DomainFailureKind.Constraint);
                        using var command = ambient.Connection.CreateCommand();
                        command.Transaction = (SqliteTransaction)ambient;
                        command.CommandText = "UPDATE Runs SET Version = Version + 1 WHERE Id = $id";
                        var parameter = command.CreateParameter();
                        parameter.ParameterName = "$id";
                        parameter.Value = runIds[2];
                        command.Parameters.Add(parameter);
                        command.ExecuteNonQuery();
                        return handled;
                    },
                };
                using (var callerDb = new ProducerDbContext(producerOptions)) {
                    using var transaction = callerDb.Database.BeginTransaction();
                    var failed = await PublishAfterCallerWrite(callerDb, runIds[2], "caller-conflict", "joined-conflict", bumping);
                    if (failed.IsSuccess || failed.Error?.Kind != DomainFailureKind.Conflict)
                        return $"expected ambient caller-write Conflict, got success={failed.IsSuccess} kind={failed.Error?.Kind}";
                    transaction.Rollback();
                }
                failure = RunState(runIds[2], false, "seed-w3") ?? ConsumerState(runIds[2], false, "");
                if (failure is not null)
                    return "ambient caller-write conflict rollback " + failure;

                // An ambient transaction on a different database target is not joined: the producer keeps its
                // independent save and commits although the caller rolls back.
                using (var other = new SqliteConnection("Data Source=" + Path.Combine(directory, "ambient-other.sqlite"))) {
                    other.Open();
                    ExecuteScript(other, "CREATE TABLE Marker (Id INTEGER PRIMARY KEY)");
                    using var otherTransaction = other.BeginTransaction();
                    using (var insert = other.CreateCommand()) {
                        insert.Transaction = otherTransaction;
                        insert.CommandText = "INSERT INTO Marker (Id) VALUES (1)";
                        insert.ExecuteNonQuery();
                    }
                    using (WorkspaceTransactionScope.Enter(otherTransaction)) {
                        using var actionDb = new ProducerDbContext(producerOptions);
                        var actions = new RunActions(actionDb, dispatcher);
                        var published = await actions.PublishAsync(runIds[3], "independent", CancellationToken.None);
                        if (!published.IsSuccess)
                            return "ambient different-target publish failed: " + published.ErrorMessage;
                        if (actionDb.Database.CurrentTransaction is not null
                            && ReferenceEquals(actionDb.Database.CurrentTransaction.GetDbTransaction(), otherTransaction))
                            return "ambient different-target producer joined the unrelated transaction";
                    }
                    otherTransaction.Rollback();
                }
                failure = RunState(runIds[3], true, "seed-w4") ?? ConsumerState(runIds[3], true, "independent");
                if (failure is not null)
                    return "ambient different-target " + failure;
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
                    var ambientFailure = await RunAmbientSeparateContextFlow(directory);
                    if (ambientFailure is not null) {
                        Console.Error.WriteLine(ambientFailure);
                        return 5;
                    }
                    var callerWriteFailure = await RunAmbientSeparateContextReadsCallerWriteFlow(directory);
                    if (callerWriteFailure is not null) {
                        Console.Error.WriteLine(callerWriteFailure);
                        return 6;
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
