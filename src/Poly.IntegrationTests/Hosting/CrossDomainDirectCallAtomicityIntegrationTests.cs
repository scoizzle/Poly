using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// Direct cross-domain mutations are atomic with the caller's group: a producer on another
/// storage target that cannot join the caller's transaction fails closed with a typed failure
/// before any write, rolls back earlier same-target direct writes in the group, and an adapter
/// entry point starts its own transaction so a nested cross-target mutation cannot leave a
/// partial producer commit.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public sealed class CrossDomainDirectCallAtomicityIntegrationTests {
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

        public entity Entitlement key(Id) {
          Id: Text
          Limit: Number default(0)
          account: Account optional
          Never: policy { Limit < 0 }
          public action Bump { assign Limit to Limit + 1 }
          public action BumpAccount {
            assign Limit to Limit + 2
            invoke account.Add
          }
          public action Fail require Never { assign Limit to Limit + 1 }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses sqlite
        uses billing
        uses ledger

        Quota: entity {
          Id: Text
          entitlement: Entitlement optional
          account: Account optional
          Count: Number default(0)
          Never: policy { Count < 0 }
          DifferentOnly: action {
            assign Count to 3
            invoke entitlement.Bump
          }
          NestedEntry: action { invoke entitlement.BumpAccount }
          SameThenDifferentFail: action {
            assign Count to 2
            invoke account.Add
            invoke entitlement.Bump
            invoke LocalFail
          }
          SameTargetOnly: action {
            assign Count to 4
            invoke account.Add
          }
          LocalFail: action require Never { assign Count to 1 }
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_GeneratedHost_DifferentTargetDirectMutation_FailsClosedAndRollsBackGroup(
        CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "ledger.poly"), Ledger);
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
                var directory = Path.Combine(Path.GetTempPath(), "polyws_atomic_direct_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                try {
                    var sharedPath = Path.Combine(directory, "shared.sqlite");
                    var billingPath = Path.Combine(directory, "billing.sqlite");
                    var sharedString = "Data Source=" + sharedPath;
                    var billingString = "Data Source=" + billingPath;
                    var ledgerOptions = new DbContextOptionsBuilder<LedgerDbContext>().UseSqlite(sharedString).Options;
                    var mcpOptions = new DbContextOptionsBuilder<McpDbContext>().UseSqlite(sharedString).Options;
                    var billingOptions = new DbContextOptionsBuilder<BillingDbContext>().UseSqlite(billingString).Options;
                    using (var connection = new SqliteConnection(sharedString)) {
                        connection.Open();
                        using (var ledger = new LedgerDbContext(ledgerOptions))
                            ExecuteScript(connection, ledger.Database.GenerateCreateScript());
                        using (var mcp = new McpDbContext(mcpOptions))
                            ExecuteScript(connection, mcp.Database.GenerateCreateScript());
                    }
                    using (var connection = new SqliteConnection(billingString)) {
                        connection.Open();
                        using (var billing = new BillingDbContext(billingOptions))
                            ExecuteScript(connection, billing.Database.GenerateCreateScript());
                    }

                    var port = new Port();
                    using (var db = new LedgerDbContext(ledgerOptions)) {
                        db.Set<Account>().Add(Must(Account.Create(id: "a1", db: port)));
                        db.SaveChanges();
                    }
                    using (var db = new BillingDbContext(billingOptions)) {
                        db.Set<Entitlement>().Add(Must(Entitlement.Create(id: "e1", accountId: "a1", db: port)));
                        db.SaveChanges();
                    }
                    using (var db = new McpDbContext(mcpOptions)) {
                        db.Set<Quota>().Add(Must(Quota.Create(id: "q1", entitlementId: "e1", accountId: "a1")));
                        db.SaveChanges();
                    }

                    var ledgerAdapter = new LedgerAccountAccessAdapter(ledgerOptions);
                    var billingAdapter = new BillingEntitlementAccessAdapter(billingOptions, ledgerAdapter);

                    DomainResult differentOnly;
                    using (var db = new McpDbContext(mcpOptions))
                        differentOnly = await new QuotaActions(db, billingAdapter, ledgerAdapter).DifferentOnlyAsync("q1");
                    Check(!differentOnly.IsSuccess && differentOnly.Error?.Kind == DomainFailureKind.Constraint,
                        $"DifferentOnly did not fail closed with Constraint: ok={differentOnly.IsSuccess} kind={differentOnly.Error?.Kind}");

                    DomainResult mixed;
                    using (var db = new McpDbContext(mcpOptions))
                        mixed = await new QuotaActions(db, billingAdapter, ledgerAdapter).SameThenDifferentFailAsync("q1");
                    Check(!mixed.IsSuccess && mixed.Error?.Kind == DomainFailureKind.Constraint,
                        $"SameThenDifferentFail did not fail closed with Constraint: ok={mixed.IsSuccess} kind={mixed.Error?.Kind}");

                    var entryPoint = await new BillingEntitlementAccessAdapter(billingOptions, ledgerAdapter).BumpAccountAsync("e1");
                    Check(!entryPoint.IsSuccess && entryPoint.Error?.Kind == DomainFailureKind.Constraint,
                        $"entry-point nested direct mutation did not fail closed: ok={entryPoint.IsSuccess} kind={entryPoint.Error?.Kind}");

                    using (var db = new LedgerDbContext(ledgerOptions)) {
                        var total = db.Set<Account>().Single(row => row.Id == "a1").Total;
                        Check(total == 0, $"same-target direct write was not rolled back with the group: Total={total}");
                    }
                    using (var db = new BillingDbContext(billingOptions)) {
                        var limit = db.Set<Entitlement>().Single(row => row.Id == "e1").Limit;
                        Check(limit == 0, $"producer write was not rolled back: Limit={limit}");
                    }
                    using (var db = new McpDbContext(mcpOptions)) {
                        var count = db.Set<Quota>().Single(row => row.Id == "q1").Count;
                        Check(count == 0, $"caller write was not rolled back: Count={count}");
                    }

                    DomainResult sameTarget;
                    using (var db = new McpDbContext(mcpOptions))
                        sameTarget = await new QuotaActions(db, billingAdapter, ledgerAdapter).SameTargetOnlyAsync("q1");
                    Check(sameTarget.IsSuccess, "same-target direct mutation failed: " + sameTarget.ErrorMessage);
                    using (var db = new LedgerDbContext(ledgerOptions)) {
                        var total = db.Set<Account>().Single(row => row.Id == "a1").Total;
                        Check(total == 1, $"same-target direct mutation did not commit: Total={total}");
                    }
                    using (var db = new McpDbContext(mcpOptions)) {
                        var count = db.Set<Quota>().Single(row => row.Id == "q1").Count;
                        Check(count == 4, $"same-target caller mutation did not commit: Count={count}");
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
