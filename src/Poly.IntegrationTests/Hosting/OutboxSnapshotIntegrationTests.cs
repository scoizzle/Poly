using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// #1677: a generated workspace producer captures an outbound entity snapshot with the public
/// event payload into a transactional outbox record; the append uses the producer DbContext's
/// active storage transaction as the unit of work, and the snapshot stays frozen at capture time.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public class OutboxSnapshotIntegrationTests {
    private const string Producer = """
        domain Producer
        uses persistence

        public value ProposalAcceptedPayload {
          Id: Text
          Title: Text
        }

        public entity Proposal key(Id) {
          Id: Text
          Title: Text
          Open: stage {
            public action Accept (request: ProposalAcceptedPayload) {
              transition to Accepted
            }
          }
          Accepted: stage { }
          public action Rename (title: Text) {
            assign Title to title
          }
        }

        ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accepted
        """;

    [Test]
    [Timeout(600_000)]
    public async Task OutboxSnapshot_SameTransactionAppend_FrozenAtStoreTime_RollbackAndCommit(
        CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "producer.poly"), Producer);
        var output = Path.Combine(directory, "out");

        var build = await PolyProcess.BuildAsync(directory, output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        var solutionBuild = await PolyProcess.RunAsync(new ChildSpec("build", [
            Path.Combine(output, "PolyWorkspace.slnx"),
            "-warnaserror",
            "-nodeReuse:false",
            "-p:UseSharedCompilation=false",
        ]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        var solutionLog = solutionBuild.Stdout + solutionBuild.Stderr;
        await Assert.That(solutionBuild.ExitCode).IsEqualTo(0).Because(solutionLog);
        await Assert.That(solutionLog).DoesNotContain(": warning ").Because(solutionLog);

        await Assert.That(File.ReadAllText(Path.Combine(output, "Contracts", "Contracts.cs")))
            .Contains("string? EntitySnapshotJson = null");
        await Assert.That(File.ReadAllText(Path.Combine(output, "Contracts", "OutboxSnapshots.cs")))
            .Contains("public sealed record ProposalOutboxSnapshot(string Id, string Title);");
        var outboxSource = await File.ReadAllTextAsync(Path.Combine(output, "Producer", "ProducerOutbox.cs"));
        await Assert.That(outboxSource).Contains("public static class ProducerOutbox");
        await Assert.That(outboxSource).Contains("CreateProposalAcceptedRecord(");
        await Assert.That(outboxSource).Contains("ProposalOutboxSnapshot");
        await Assert.That(outboxSource).Contains("TransactionalOutboxRecord");
        await Assert.That(File.ReadAllText(Path.Combine(output, "Producer", "ProducerDbContext.cs")))
            .Contains("IStorageUnitOfWork");
        await Assert.That(File.ReadAllText(Path.Combine(output, "Producer", "ProducerDbContext.cs")))
            .Contains("Database.CurrentTransaction is not null");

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
        using System.Text.Json;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.EntityFrameworkCore.Storage;
        using Poly.Generated.Contracts;
        using Poly.Generated.Producer;
        using Poly.Runtime;
        using Producer;

        internal static class Program {
            private sealed class Port : IStoragePort {
                public bool Exists(string entity, string property, string value) => false;
                public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
            }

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

            private sealed record OutboxRow(
                string EventId,
                string ProducerDomain,
                string EventName,
                string IdempotencyKey,
                string PayloadType,
                string PayloadJson,
                string? AggregateType,
                string? AggregateId,
                string? EntitySnapshotJson);

            private static T Must<T>(DomainResult<T> result) =>
                result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

            private static void MustSucceed(DomainResult result) {
                if (!result.IsSuccess)
                    throw new Exception(result.ErrorMessage);
            }

            private static int CountRows(ProducerDbContext db, string eventId) {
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

            private static OutboxRow? FindRow(ProducerDbContext db, string eventId) {
                var connection = db.Database.GetDbConnection();
                var shouldClose = connection.State != ConnectionState.Open;
                if (shouldClose)
                    connection.Open();
                try {
                    using var command = connection.CreateCommand();
                    command.CommandText =
                        "SELECT EventId, ProducerDomain, EventName, IdempotencyKey, PayloadType, PayloadJson, AggregateType, AggregateId, EntitySnapshotJson " +
                        "FROM OutboxMessages WHERE EventId = $eventId";
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = "$eventId";
                    parameter.Value = eventId;
                    command.Parameters.Add(parameter);
                    using var reader = command.ExecuteReader();
                    if (!reader.Read())
                        return null;
                    return new OutboxRow(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetString(5),
                        reader.IsDBNull(6) ? null : reader.GetString(6),
                        reader.IsDBNull(7) ? null : reader.GetString(7),
                        reader.IsDBNull(8) ? null : reader.GetString(8));
                }
                finally {
                    if (shouldClose)
                        connection.Close();
                }
            }

            private static int Main() {
                var path = Path.Combine(Path.GetTempPath(), "poly_outbox_" + Guid.NewGuid().ToString("N") + ".sqlite");
                var options = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite("Data Source=" + path).Options;
                var port = new Port();
                using (var db = new ProducerDbContext(options)) {
                    db.Database.EnsureCreated();
                    db.Database.ExecuteSqlRaw(
                        "CREATE TABLE OutboxMessages (EventId TEXT PRIMARY KEY, ProducerDomain TEXT NOT NULL, EventName TEXT NOT NULL, " +
                        "IdempotencyKey TEXT NOT NULL, PayloadType TEXT NOT NULL, PayloadJson TEXT NOT NULL, AggregateType TEXT NULL, " +
                        "AggregateId TEXT NULL, EntitySnapshotJson TEXT NULL)");
                }
                using (var db = new ProducerDbContext(options)) {
                    var entity = Must(Proposal.Create("p1", "seed", port));
                    db.Proposals.Add(entity);
                    db.SaveChanges();
                }

                var outbox = new RelayOutbox();
                using (var db = new ProducerDbContext(options)) {
                    using var transaction = db.Database.BeginTransaction();
                    IStorageUnitOfWork unitOfWork = db;
                    if (!db.IsActive || !unitOfWork.IsActive) {
                        Console.Error.WriteLine("DbContext did not report the active transaction.");
                        return 1;
                    }
                    var entity = db.Proposals.Single(candidate => candidate.Id == "p1");
                    MustSucceed(entity.Rename("rollback-v1"));
                    var payload = new ProposalAcceptedPayload { Id = "p1", Title = "rollback-payload" };
                    var record = ProducerOutbox.CreateProposalAcceptedRecord(
                        "evt-rollback", "idem-rollback", "producer", "ProposalAccepted", entity, payload);
                    MustSucceed(entity.Rename("rollback-v2"));
                    outbox.AppendInTransaction(db, record);
                    db.SaveChanges();
                    transaction.Rollback();
                }
                using (var db = new ProducerDbContext(options)) {
                    var entity = db.Proposals.Single(candidate => candidate.Id == "p1");
                    if (entity.Title != "seed") {
                        Console.Error.WriteLine("rolled-back entity mutation persisted: " + entity.Title);
                        return 2;
                    }
                    if (CountRows(db, "evt-rollback") != 0) {
                        Console.Error.WriteLine("rolled-back outbox row persisted.");
                        return 3;
                    }
                }

                using (var db = new ProducerDbContext(options)) {
                    using var transaction = db.Database.BeginTransaction();
                    var entity = db.Proposals.Single(candidate => candidate.Id == "p1");
                    MustSucceed(entity.Rename("commit-v1"));
                    var payload = new ProposalAcceptedPayload { Id = "p1", Title = "commit-payload" };
                    var record = ProducerOutbox.CreateProposalAcceptedRecord(
                        "evt-commit", "idem-commit", "producer", "ProposalAccepted", entity, payload);
                    if (record.AggregateType != "Proposal" || record.AggregateId != "p1"
                        || record.PayloadType != "ProposalAcceptedPayload"
                        || record.EntitySnapshotJson is null
                        || !record.EntitySnapshotJson.Contains("commit-v1", StringComparison.Ordinal)
                        || record.EntitySnapshotJson.Contains("commit-v2", StringComparison.Ordinal)) {
                        Console.Error.WriteLine("captured record metadata or frozen snapshot was wrong.");
                        return 4;
                    }
                    MustSucceed(entity.Rename("commit-v2"));
                    outbox.AppendInTransaction(db, record);
                    db.SaveChanges();
                    transaction.Commit();
                }

                using (var db = new ProducerDbContext(options)) {
                    var entity = db.Proposals.Single(candidate => candidate.Id == "p1");
                    if (entity.Title != "commit-v2") {
                        Console.Error.WriteLine("committed entity mutation was lost: " + entity.Title);
                        return 5;
                    }
                    var row = FindRow(db, "evt-commit");
                    if (row is null) {
                        Console.Error.WriteLine("committed outbox row was missing.");
                        return 6;
                    }
                    if (row.ProducerDomain != "producer" || row.EventName != "ProposalAccepted"
                        || row.IdempotencyKey != "idem-commit" || row.PayloadType != "ProposalAcceptedPayload"
                        || row.AggregateType != "Proposal" || row.AggregateId != "p1"
                        || row.EntitySnapshotJson is null) {
                        Console.Error.WriteLine("committed outbox row metadata was wrong.");
                        return 7;
                    }
                    var expectedPayload = new ProposalAcceptedPayload { Id = "p1", Title = "commit-payload" };
                    if (row.PayloadJson != JsonSerializer.Serialize(expectedPayload)) {
                        Console.Error.WriteLine("PayloadJson did not match the public payload at capture: " + row.PayloadJson);
                        return 8;
                    }
                    using var snapshotDoc = JsonDocument.Parse(row.EntitySnapshotJson);
                    if (snapshotDoc.RootElement.GetProperty("Id").GetString() != "p1"
                        || snapshotDoc.RootElement.GetProperty("Title").GetString() != "commit-v1"
                        || row.EntitySnapshotJson.Contains("commit-v2", StringComparison.Ordinal)) {
                        Console.Error.WriteLine("EntitySnapshotJson did not keep the earlier captured value: " + row.EntitySnapshotJson);
                        return 9;
                    }
                    using var payloadDoc = JsonDocument.Parse(row.PayloadJson);
                    if (payloadDoc.RootElement.GetProperty("Id").GetString() != "p1"
                        || payloadDoc.RootElement.GetProperty("Title").GetString() != "commit-payload") {
                        Console.Error.WriteLine("PayloadJson did not carry the captured public payload: " + row.PayloadJson);
                        return 10;
                    }
                    if (db.IsActive) {
                        Console.Error.WriteLine("DbContext reported an active transaction outside one.");
                        return 11;
                    }
                    try {
                        outbox.AppendInTransaction(db, new TransactionalOutboxRecord(
                            "evt-outside", "producer", "ProposalAccepted", "idem-outside",
                            "ProposalAcceptedPayload", "{}"));
                        Console.Error.WriteLine("AppendInTransaction accepted an inactive unit of work.");
                        return 12;
                    }
                    catch (InvalidOperationException) { }
                    if (CountRows(db, "evt-outside") != 0) {
                        Console.Error.WriteLine("inactive append reached the outbox table.");
                        return 13;
                    }
                }

                Console.WriteLine("ok");
                return 0;
            }
        }
        """;
}
