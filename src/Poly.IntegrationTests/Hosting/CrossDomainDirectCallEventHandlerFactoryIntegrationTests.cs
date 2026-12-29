using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// Generated access adapters and event-handler default factories thread the producer's contract
/// event-handler dependencies (and direct-call access dependencies) into the generated actions, so
/// a direct cross-domain call that publishes a contract event dispatches it to subscribers and
/// rolls back with the caller group exactly like the simulator; unwired handlers fail closed with
/// MissingHandler.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public sealed class CrossDomainDirectCallEventHandlerFactoryIntegrationTests {
    private const string Ledger = """
        domain Ledger
        uses sqlite

        public entity Account key(Id) {
          Id: Text
          Total: Number default(0)
          public action Add { assign Total to Total + 1 }
        }
        """;

    private const string Billing = """
        domain Billing
        uses sqlite
        uses ledger

        public value Signal {
          Id: Text
        }

        public entity Entitlement key(Id) {
          Id: Text
          Limit: Number default(0)
          account: Account optional
          public action Publish (request: Signal) {
            assign Limit to Limit + 1
            invoke account.Add
          }
        }

        Published: event Signal on Entitlement.Publish
        """;

    private const string Audit = """
        domain Audit
        uses sqlite
        uses billing

        Log: entity key(Id) {
          Id: Text
          entitlement: Entitlement optional
          Seen: Boolean default(false)
          OnPublished: action (request: Signal) require request.Id == Id {
            assign Seen to true
          }
        }
        ObservePublished: bind Billing Published to OnPublished request
        """;

    private const string Mcp = """
        domain Mcp
        uses sqlite
        uses billing

        Quota: entity {
          Id: Text
          entitlement: Entitlement optional
          Count: Number default(0)
          Never: policy { Count < 0 }
          TriggerPublish: action (request: Signal) {
            assign Count to Count + 1
            invoke entitlement.Publish(request: request)
          }
          TriggerThenFail: action (request: Signal) {
            assign Count to Count + 2
            invoke entitlement.Publish(request: request)
            invoke LocalFail
          }
          LocalFail: action require Never { assign Count to 1 }
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_GeneratedHost_AccessAdapter_ThreadsEventHandlers_AndRollsBackGroup(
        CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "ledger.poly"), Ledger);
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), Billing);
        await File.WriteAllTextAsync(Path.Combine(directory, "audit.poly"), Audit);
        await File.WriteAllTextAsync(Path.Combine(directory, "mcp.poly"), Mcp);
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
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), AdapterProgramSource);

        var run = await PolyProcess.RunAsync(new ChildSpec("run",
            ["--project", Path.Combine(harness, "Harness.csproj"), "-nodeReuse:false", "--property:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }

    private const string Alpha = """
        domain Alpha
        uses sqlite

        public value APayload {
          Id: Text
          reason: Text
        }

        public entity Run key(Id) {
          Id: Text
          Done: Boolean default(false)
          public action Finish (reason: Text) { assign Done to true }
        }

        AFinished: event APayload on Run.Finish
        """;

    private const string Delta = """
        domain Delta
        uses sqlite

        public entity Counter key(Id) {
          Id: Text
          Hits: Number default(0)
          public action Hit { assign Hits to Hits + 1 }
        }
        """;

    private const string Beta = """
        domain Beta
        uses sqlite
        uses alpha
        uses delta

        public value BPayload {
          Id: Text
        }

        public entity Mid key(Id) {
          Id: Text
          run: Run optional
          counter: Counter optional
          Waiting: stage {
            OnA: action (request: APayload) require request.Id == Id {
              invoke counter.Hit
              transition to Observed
            }
          }
          Observed: stage { }
        }

        MidSeen: event BPayload on Mid.Observed
        ObserveA: bind Alpha AFinished to OnA request
        """;

    private const string Gamma = """
        domain Gamma
        uses sqlite
        uses beta

        Leaf: entity key(Id) {
          Id: Text
          mid: Mid optional
          Hit: Boolean default(false)
          OnB: action (request: BPayload) require request.Id == Id {
            assign Hit to true
          }
        }
        ObserveB: bind Beta MidSeen to OnB request
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_GeneratedHost_EventHandlerDefaultFactory_ThreadsNestedEventAndAccessDependencies(
        CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "alpha.poly"), Alpha);
        await File.WriteAllTextAsync(Path.Combine(directory, "delta.poly"), Delta);
        await File.WriteAllTextAsync(Path.Combine(directory, "beta.poly"), Beta);
        await File.WriteAllTextAsync(Path.Combine(directory, "gamma.poly"), Gamma);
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
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), FactoryProgramSource);

        var run = await PolyProcess.RunAsync(new ChildSpec("run",
            ["--project", Path.Combine(harness, "Harness.csproj"), "-nodeReuse:false", "--property:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }

    private const string AdapterProgramSource = """
        using System;
        using System.IO;
        using System.Linq;
        using System.Threading.Tasks;
        using Audit;
        using Billing;
        using Ledger;
        using Mcp;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Poly.Generated.Host;
        using Poly.Runtime;

        internal static class Program {
            private sealed class Port : IStoragePort {
                public bool Exists(string entity, string property, string value) => false;
                public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
            }

            private static T Must<T>(DomainResult<T> result) =>
                result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

            private static void ExecuteScript(SqliteConnection connection, string script) {
                using var command = connection.CreateCommand();
                command.CommandText = script;
                command.ExecuteNonQuery();
            }

            private static void Check(bool condition, string message) {
                if (!condition)
                    throw new Exception(message);
            }

            private static async Task Main() {
                var directory = Path.Combine(Path.GetTempPath(), "polyws_event_adapter_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                try {
                    var connectionString = "Data Source=" + Path.Combine(directory, "shared.sqlite");
                    var ledgerOptions = new DbContextOptionsBuilder<LedgerDbContext>().UseSqlite(connectionString).Options;
                    var billingOptions = new DbContextOptionsBuilder<BillingDbContext>().UseSqlite(connectionString).Options;
                    var auditOptions = new DbContextOptionsBuilder<AuditDbContext>().UseSqlite(connectionString).Options;
                    var mcpOptions = new DbContextOptionsBuilder<McpDbContext>().UseSqlite(connectionString).Options;
                    using (var connection = new SqliteConnection(connectionString)) {
                        connection.Open();
                        using (var ledger = new LedgerDbContext(ledgerOptions))
                            ExecuteScript(connection, ledger.Database.GenerateCreateScript());
                        using (var billing = new BillingDbContext(billingOptions))
                            ExecuteScript(connection, billing.Database.GenerateCreateScript());
                        using (var audit = new AuditDbContext(auditOptions))
                            ExecuteScript(connection, audit.Database.GenerateCreateScript());
                        using (var mcp = new McpDbContext(mcpOptions))
                            ExecuteScript(connection, mcp.Database.GenerateCreateScript());
                    }

                    var port = new Port();
                    using (var db = new LedgerDbContext(ledgerOptions)) {
                        db.Set<Account>().Add(Must(Account.Create(id: "a1", db: port)));
                        db.SaveChanges();
                    }
                    using (var db = new BillingDbContext(billingOptions)) {
                        db.Set<Entitlement>().Add(Must(Entitlement.Create(id: "e1", accountId: "a1", db: port)));
                        db.Set<Entitlement>().Add(Must(Entitlement.Create(id: "e2", accountId: "a1", db: port)));
                        db.SaveChanges();
                    }
                    using (var db = new AuditDbContext(auditOptions)) {
                        db.Set<Log>().Add(Must(Log.Create(id: "q1", db: port, entitlementId: "e1")));
                        db.Set<Log>().Add(Must(Log.Create(id: "q2", db: port, entitlementId: "e2")));
                        db.SaveChanges();
                    }
                    using (var db = new McpDbContext(mcpOptions)) {
                        db.Set<Quota>().Add(Must(Quota.Create(id: "q1", entitlementId: "e1")));
                        db.Set<Quota>().Add(Must(Quota.Create(id: "q2", entitlementId: "e2")));
                        db.SaveChanges();
                    }

                    var ledgerAdapter = new LedgerAccountAccessAdapter(ledgerOptions);
                    var auditHandler = new AuditObservePublishedEventHandler(auditOptions);
                    var dispatcher = new BillingPublishedEventDispatcher {
                        AuditObservePublishedHandler = envelope => auditHandler.Handle(envelope),
                        AuditObservePublishedHandlerAsync = (envelope, ct) => auditHandler.HandleAsync(envelope, ct),
                    };
                    var billingAdapter = new BillingEntitlementAccessAdapter(billingOptions, ledgerAdapter, dispatcher);

                    DomainResult published;
                    using (var db = new McpDbContext(mcpOptions))
                        published = await new QuotaActions(db, billingAdapter).TriggerPublishAsync("q1", new Poly.Generated.Billing.Signal { Id = "q1" });
                    Check(published.IsSuccess, "publishing direct call failed: " + published.ErrorMessage);
                    using (var db = new McpDbContext(mcpOptions))
                        Check(db.Set<Quota>().Single(row => row.Id == "q1").Count == 1, "caller write did not commit");
                    using (var db = new BillingDbContext(billingOptions))
                        Check(db.Set<Entitlement>().Single(row => row.Id == "e1").Limit == 1, "producer write did not commit");
                    using (var db = new LedgerDbContext(ledgerOptions))
                        Check(db.Set<Account>().Single(row => row.Id == "a1").Total == 1, "nested direct write did not commit");
                    using (var db = new AuditDbContext(auditOptions))
                        Check(db.Set<Log>().Single(row => row.Id == "q1").Seen, "contract event subscriber did not run");

                    DomainResult rolledBack;
                    using (var db = new McpDbContext(mcpOptions))
                        rolledBack = await new QuotaActions(db, billingAdapter).TriggerThenFailAsync("q2", new Poly.Generated.Billing.Signal { Id = "q2" });
                    Check(!rolledBack.IsSuccess && rolledBack.Error?.Kind == DomainFailureKind.Policy,
                        $"TriggerThenFail did not fail Policy: ok={rolledBack.IsSuccess} kind={rolledBack.Error?.Kind}");
                    using (var db = new McpDbContext(mcpOptions))
                        Check(db.Set<Quota>().Single(row => row.Id == "q2").Count == 0, "caller write was not rolled back");
                    using (var db = new BillingDbContext(billingOptions))
                        Check(db.Set<Entitlement>().Single(row => row.Id == "e2").Limit == 0, "producer write was not rolled back");
                    using (var db = new LedgerDbContext(ledgerOptions))
                        Check(db.Set<Account>().Single(row => row.Id == "a1").Total == 1, "nested direct write was not rolled back");
                    using (var db = new AuditDbContext(auditOptions))
                        Check(!db.Set<Log>().Single(row => row.Id == "q2").Seen, "subscriber write was not rolled back");

                    var unwiredAdapter = new BillingEntitlementAccessAdapter(billingOptions, ledgerAdapter);
                    DomainResult unwired;
                    using (var db = new McpDbContext(mcpOptions))
                        unwired = await new QuotaActions(db, unwiredAdapter).TriggerPublishAsync("q1", new Poly.Generated.Billing.Signal { Id = "q1" });
                    Check(!unwired.IsSuccess && unwired.Error?.Kind == DomainFailureKind.MissingHandler,
                        $"unwired handler did not fail MissingHandler: ok={unwired.IsSuccess} kind={unwired.Error?.Kind}");
                    using (var db = new McpDbContext(mcpOptions))
                        Check(db.Set<Quota>().Single(row => row.Id == "q1").Count == 1, "unwired caller write was not rolled back");
                    using (var db = new BillingDbContext(billingOptions))
                        Check(db.Set<Entitlement>().Single(row => row.Id == "e1").Limit == 1, "unwired producer write was not rolled back");
                    using (var db = new LedgerDbContext(ledgerOptions))
                        Check(db.Set<Account>().Single(row => row.Id == "a1").Total == 1, "unwired nested direct write was not rolled back");
                    Console.WriteLine("ok");
                }
                finally {
                    try { Directory.Delete(directory, recursive: true); }
                    catch (IOException) { }
                }
            }
        }
        """;

    private const string FactoryProgramSource = """
        using System;
        using System.IO;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Alpha;
        using Beta;
        using Delta;
        using Gamma;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Poly.Generated.Host;
        using Poly.Runtime;

        internal static class Program {
            private sealed class Port : IStoragePort {
                public bool Exists(string entity, string property, string value) => false;
                public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
            }

            private static T Must<T>(DomainResult<T> result) =>
                result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

            private static void ExecuteScript(SqliteConnection connection, string script) {
                using var command = connection.CreateCommand();
                command.CommandText = script;
                command.ExecuteNonQuery();
            }

            private static void Check(bool condition, string message) {
                if (!condition)
                    throw new Exception(message);
            }

            private static async Task Main() {
                var directory = Path.Combine(Path.GetTempPath(), "polyws_event_factory_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                try {
                    var connectionString = "Data Source=" + Path.Combine(directory, "shared.sqlite");
                    var alphaOptions = new DbContextOptionsBuilder<AlphaDbContext>().UseSqlite(connectionString).Options;
                    var deltaOptions = new DbContextOptionsBuilder<DeltaDbContext>().UseSqlite(connectionString).Options;
                    var betaOptions = new DbContextOptionsBuilder<BetaDbContext>().UseSqlite(connectionString).Options;
                    var gammaOptions = new DbContextOptionsBuilder<GammaDbContext>().UseSqlite(connectionString).Options;
                    using (var connection = new SqliteConnection(connectionString)) {
                        connection.Open();
                        using (var alpha = new AlphaDbContext(alphaOptions))
                            ExecuteScript(connection, alpha.Database.GenerateCreateScript());
                        using (var delta = new DeltaDbContext(deltaOptions))
                            ExecuteScript(connection, delta.Database.GenerateCreateScript());
                        using (var beta = new BetaDbContext(betaOptions))
                            ExecuteScript(connection, beta.Database.GenerateCreateScript());
                        using (var gamma = new GammaDbContext(gammaOptions))
                            ExecuteScript(connection, gamma.Database.GenerateCreateScript());
                    }

                    var port = new Port();
                    using (var db = new AlphaDbContext(alphaOptions)) {
                        db.Set<Run>().Add(Must(Run.Create(id: "r1", db: port)));
                        db.Set<Run>().Add(Must(Run.Create(id: "r2", db: port)));
                        db.SaveChanges();
                    }
                    using (var db = new DeltaDbContext(deltaOptions)) {
                        db.Set<Counter>().Add(Must(Counter.Create(id: "r1", db: port)));
                        db.Set<Counter>().Add(Must(Counter.Create(id: "r2", db: port)));
                        db.SaveChanges();
                    }
                    using (var db = new BetaDbContext(betaOptions)) {
                        db.Set<Mid>().Add(Must(Mid.Create(id: "r1", runId: "r1", counterId: "r1", db: port)));
                        db.Set<Mid>().Add(Must(Mid.Create(id: "r2", runId: "r2", counterId: "r2", db: port)));
                        db.SaveChanges();
                    }
                    using (var db = new GammaDbContext(gammaOptions)) {
                        db.Set<Leaf>().Add(Must(Leaf.Create(id: "r1", midId: "r1", db: port)));
                        db.Set<Leaf>().Add(Must(Leaf.Create(id: "r2", midId: "r2", db: port)));
                        db.SaveChanges();
                    }

                    var deltaAdapter = new DeltaCounterAccessAdapter(deltaOptions);
                    var gammaHandler = new GammaObserveBEventHandler(gammaOptions);
                    var betaDispatcher = new BetaMidSeenEventDispatcher {
                        GammaObserveBHandler = envelope => gammaHandler.Handle(envelope),
                    };
                    var betaBridge = new BetaObserveAEventHandler(betaOptions, deltaAdapter, betaDispatcher);
                    var alphaDispatcher = new AlphaAFinishedEventDispatcher {
                        BetaObserveAHandler = envelope => betaBridge.Handle(envelope),
                        BetaObserveAHandlerAsync = (envelope, ct) => betaBridge.HandleAsync(envelope, ct),
                    };

                    DomainResult finished;
                    using (var db = new AlphaDbContext(alphaOptions))
                        finished = await new RunActions(db, alphaDispatcher).FinishAsync("r1", "done", CancellationToken.None);
                    Check(finished.IsSuccess, "nested event chain failed: " + finished.ErrorMessage);
                    using (var db = new AlphaDbContext(alphaOptions))
                        Check(db.Set<Run>().Single(row => row.Id == "r1").Done, "alpha write did not commit");
                    using (var db = new DeltaDbContext(deltaOptions))
                        Check(db.Set<Counter>().Single(row => row.Id == "r1").Hits == 1, "nested direct call did not commit");
                    using (var db = new BetaDbContext(betaOptions))
                        Check(db.Set<Mid>().Single(row => row.Id == "r1").CurrentStage == MidStage.Observed, "beta stage did not advance");
                    using (var db = new GammaDbContext(gammaOptions))
                        Check(db.Set<Leaf>().Single(row => row.Id == "r1").Hit, "nested event subscriber did not run");

                    var unwiredBridge = new BetaObserveAEventHandler(betaOptions, deltaAdapter);
                    var unwiredDispatcher = new AlphaAFinishedEventDispatcher {
                        BetaObserveAHandler = envelope => unwiredBridge.Handle(envelope),
                        BetaObserveAHandlerAsync = (envelope, ct) => unwiredBridge.HandleAsync(envelope, ct),
                    };
                    DomainResult missing;
                    using (var db = new AlphaDbContext(alphaOptions))
                        missing = await new RunActions(db, unwiredDispatcher).FinishAsync("r2", "done", CancellationToken.None);
                    Check(!missing.IsSuccess && missing.Error?.Kind == DomainFailureKind.MissingHandler,
                        $"unwired nested event handler did not fail MissingHandler: ok={missing.IsSuccess} kind={missing.Error?.Kind}");
                    using (var db = new AlphaDbContext(alphaOptions))
                        Check(!db.Set<Run>().Single(row => row.Id == "r2").Done, "failed chain persisted alpha write");
                    using (var db = new DeltaDbContext(deltaOptions))
                        Check(db.Set<Counter>().Single(row => row.Id == "r2").Hits == 0, "failed chain persisted nested direct call");
                    using (var db = new BetaDbContext(betaOptions))
                        Check(db.Set<Mid>().Single(row => row.Id == "r2").CurrentStage == MidStage.Waiting, "failed chain advanced beta stage");
                    using (var db = new GammaDbContext(gammaOptions))
                        Check(!db.Set<Leaf>().Single(row => row.Id == "r2").Hit, "failed chain persisted gamma write");
                    Console.WriteLine("ok");
                }
                finally {
                    try { Directory.Delete(directory, recursive: true); }
                    catch (IOException) { }
                }
            }
        }
        """;
}
