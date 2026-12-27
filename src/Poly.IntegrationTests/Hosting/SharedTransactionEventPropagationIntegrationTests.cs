using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// #1537 / #1677: a generated producer action and a synchronous cross-domain consumer handler on
/// one shared SQLite connection commit in one database transaction. A producer save failure rolls
/// back the consumer write too, while separate databases keep their independent save behavior.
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
        using System.Data;
        using System.IO;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Consumer;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Poly.Generated.Contracts;
        using Poly.Generated.Host;
        using Poly.Runtime;
        using Producer;

        internal static class Program {
            private static T Must<T>(DomainResult<T> result) =>
                result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

            private static void ExecuteScript(SqliteConnection connection, string script) {
                using var command = connection.CreateCommand();
                command.CommandText = script;
                command.ExecuteNonQuery();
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
                    var separateFailure = await RunSeparateDatabaseFlow(directory);
                    if (separateFailure is not null) {
                        Console.Error.WriteLine(separateFailure);
                        return 2;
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
