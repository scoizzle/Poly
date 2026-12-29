using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// A contract-event subscriber that makes a direct cross-domain call must work in the generated
/// Host through the async event bridge, and a failing subscriber must roll back both producer and
/// subscriber writes inside the shared transaction.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public sealed class CrossDomainDirectCallEventIntegrationTests {
    private const string Billing = """
        domain Billing
        uses sqlite

        public value Signal {
          Id: Text
        }

        public entity Entitlement key(Id) {
          Id: Text
          Limit: Number default(0)
          public action Publish (request: Signal) { }
          public action Bump { assign Limit to Limit + 2 }
        }

        Published: event Signal on Entitlement.Publish
        """;

    private const string Mcp = """
        domain Mcp
        uses sqlite
        uses billing

        Quota: entity key(Id) {
          Id: Text
          entitlement: Entitlement optional
          Done: Boolean default(false)
          OnP: action (request: Signal) require request.Id == Id {
            assign Done to true
            invoke entitlement.Bump
          }
        }
        Observe: bind Billing Published to OnP request
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_GeneratedHost_EventSubscriberDirectCall_AndRollback(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), Billing);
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
        using System.IO;
        using System.Linq;
        using System.Threading.Tasks;
        using Billing;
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

            private static async Task Main() {
                var directory = Path.Combine(Path.GetTempPath(), "polyws_event_direct_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                try {
                    var connectionString = "Data Source=" + Path.Combine(directory, "shared.sqlite");
                    var billingOptions = new DbContextOptionsBuilder<BillingDbContext>().UseSqlite(connectionString).Options;
                    var mcpOptions = new DbContextOptionsBuilder<McpDbContext>().UseSqlite(connectionString).Options;
                    using (var connection = new SqliteConnection(connectionString)) {
                        connection.Open();
                        using (var billing = new BillingDbContext(billingOptions))
                            ExecuteScript(connection, billing.Database.GenerateCreateScript());
                        using (var mcp = new McpDbContext(mcpOptions))
                            ExecuteScript(connection, mcp.Database.GenerateCreateScript());
                    }

                    var port = new Port();
                    using (var db = new BillingDbContext(billingOptions)) {
                        db.Set<Entitlement>().Add(Must(Entitlement.Create(id: "e1", db: port)));
                        db.Set<Entitlement>().Add(Must(Entitlement.Create(id: "e2", db: port)));
                        db.SaveChanges();
                    }
                    using (var db = new McpDbContext(mcpOptions)) {
                        db.Set<Quota>().Add(Must(Quota.Create(id: "q1", db: port, entitlementId: "e1")));
                        db.Set<Quota>().Add(Must(Quota.Create(id: "q2", db: port, entitlementId: "e2")));
                        db.SaveChanges();
                    }

                    var adapter = new BillingEntitlementAccessAdapter(billingOptions);
                    var handler = new McpObserveEventHandler(mcpOptions, db => new QuotaActions(db, adapter));
                    var dispatcher = new BillingPublishedEventDispatcher {
                        McpObserveHandler = envelope => handler.Handle(envelope),
                        McpObserveHandlerAsync = (envelope, ct) => handler.HandleAsync(envelope, ct),
                    };

                    DomainResult published;
                    using (var db = new BillingDbContext(billingOptions))
                        published = await new EntitlementActions(db, dispatcher).PublishAsync("e1", new Poly.Generated.Billing.Signal { Id = "q1" });
                    if (!published.IsSuccess)
                        throw new Exception("event direct call failed: " + published.ErrorMessage);

                    using (var db = new BillingDbContext(billingOptions)) {
                        var e1 = db.Set<Entitlement>().Single(entity => entity.Id == "e1");
                        if (e1.Limit != 2)
                            throw new Exception($"subscriber direct call did not commit: Limit={e1.Limit}");
                    }
                    using (var db = new McpDbContext(mcpOptions)) {
                        var q1 = db.Set<Quota>().Single(entity => entity.Id == "q1");
                        if (!q1.Done)
                            throw new Exception("subscriber direct call did not commit Done");
                    }

                    DomainResult rejected;
                    using (var db = new BillingDbContext(billingOptions))
                        rejected = await new EntitlementActions(db, dispatcher).PublishAsync("e2", new Poly.Generated.Billing.Signal { Id = "wrong" });
                    if (rejected.IsSuccess)
                        throw new Exception("failing subscriber did not fail the producer action");

                    using (var db = new BillingDbContext(billingOptions)) {
                        var e2 = db.Set<Entitlement>().Single(entity => entity.Id == "e2");
                        if (e2.Limit != 0)
                            throw new Exception($"producer write was not rolled back: Limit={e2.Limit}");
                    }
                    using (var db = new McpDbContext(mcpOptions)) {
                        var q2 = db.Set<Quota>().Single(entity => entity.Id == "q2");
                        if (q2.Done)
                            throw new Exception("failing subscriber write was not rolled back");
                    }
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
