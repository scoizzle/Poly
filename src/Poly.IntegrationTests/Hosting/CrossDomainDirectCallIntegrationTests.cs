using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// Direct cross-domain access end to end on both hosts: the VM simulator and the generated C# Host
/// over SQLite read fields/policies and read-only actions, persist mutating callee writes through a
/// shared transaction, roll back caller and producer on either side's failure, and reject non-public
/// targets or missing relationships at compile time.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public sealed class CrossDomainDirectCallIntegrationTests {
    private const string Billing = """
        domain Billing
        uses sqlite

        public value UsageCharge {
          Quantity: Number
        }

        public entity Entitlement key(Id) {
          Id: Text
          Title: Text
          Limit: Number
          Positive: policy { Limit > 0 }
          public action View (request: UsageCharge) require Positive { }
          public action Bump { assign Limit to Limit + 1 }
          public action Guarded require Positive { assign Limit to Limit + 1 }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses sqlite
        uses billing

        Quota: entity {
          Id: Text
          entitlement: Entitlement optional
          Last: Text default("")
          LimitCopy: Number default(0)
          Count: Number default(0)
          Flag: Boolean default(false)
          Never: policy { Count < 0 }
          ReadDot: action {
            assign Last to entitlement.Title
            assign LimitCopy to entitlement.Limit
            if (entitlement.Positive) { assign Flag to true }
          }
          ViewOnly: action (request: UsageCharge) {
            invoke entitlement.View(request: request)
          }
          BumpLink: action {
            assign Count to Count + 1
            invoke entitlement.Bump
          }
          BumpGuarded: action {
            assign Count to Count + 1
            invoke entitlement.Guarded
          }
          CalleeFails: action {
            assign Count to 7
            invoke entitlement.Guarded
          }
          Fail: action require Never { assign Count to 1 }
          FailLater: action {
            assign Count to 5
            invoke entitlement.Bump
            invoke Fail
          }
        }
        """;

    private static WorkspaceCompiler Compiler() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) =>
        Compiler().Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    private static Dictionary<string, object?> Props(params (string Name, object? Value)[] values) {
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in values)
            properties[name] = value;
        return properties;
    }

    private static object? Value(WorkspaceSimulator simulator, string domain, string instance, string property) =>
        simulator.FindInstance(domain, instance)!.Properties[property];

    private static WorkspaceSimStep InvokeView(WorkspaceSimulator simulator, string instanceId) =>
        simulator.Invoke("mcp", instanceId, "ViewOnly", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["Quantity"] = 1L },
        });

    [Test]
    [Timeout(600_000)]
    public async Task Simulator_ReadMutateRollbackParity_AndCompileRejections(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var compiled = Compile(("billing.poly", Billing), ("mcp.poly", Mcp));
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var simulator = new WorkspaceSimulator(compiled);
        var entitlement = simulator.Create("billing", "Entitlement",
            Props(("Id", "e1"), ("Title", "hello"), ("Limit", 5L)));
        var quota = simulator.Create("mcp", "Quota", Props(("Id", "q1"), ("entitlementId", "e1")));
        await Assert.That(entitlement.Succeeded && quota.Succeeded).IsTrue()
            .Because($"{entitlement.Message} {quota.Message}");

        var read = simulator.Invoke("mcp", quota.InstanceId!, "ReadDot");
        await Assert.That(read.Succeeded).IsTrue().Because(read.Message ?? "");
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "Last")).IsEqualTo("hello");
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "LimitCopy")).IsEqualTo(5L);
        await Assert.That((bool)Value(simulator, "mcp", quota.InstanceId!, "Flag")!).IsTrue();

        var viewOk = InvokeView(simulator, quota.InstanceId!);
        await Assert.That(viewOk.Succeeded).IsTrue().Because(viewOk.Message ?? "");

        var bump = simulator.Invoke("mcp", quota.InstanceId!, "BumpLink");
        await Assert.That(bump.Succeeded).IsTrue().Because(bump.Message ?? "");
        await Assert.That(Value(simulator, "billing", entitlement.InstanceId!, "Limit")).IsEqualTo(6L);
        await Assert.That(Value(simulator, "mcp", quota.InstanceId!, "Count")).IsEqualTo(1L);

        var zero = simulator.Create("billing", "Entitlement",
            Props(("Id", "e2"), ("Title", "zero"), ("Limit", 0L)));
        var zeroQuota = simulator.Create("mcp", "Quota", Props(("Id", "q2"), ("entitlementId", "e2")));
        await Assert.That(zero.Succeeded && zeroQuota.Succeeded).IsTrue();
        var viewDenied = InvokeView(simulator, zeroQuota.InstanceId!);
        await Assert.That(viewDenied.Succeeded).IsFalse();
        await Assert.That(viewDenied.Failure!.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Policy);
        var guardedDenied = simulator.Invoke("mcp", zeroQuota.InstanceId!, "BumpGuarded");
        await Assert.That(guardedDenied.Succeeded).IsFalse();
        await Assert.That(Value(simulator, "mcp", zeroQuota.InstanceId!, "Count")).IsEqualTo(0L);
        await Assert.That(Value(simulator, "billing", zero.InstanceId!, "Limit")).IsEqualTo(0L);
        var calleeFailed = simulator.Invoke("mcp", zeroQuota.InstanceId!, "CalleeFails");
        await Assert.That(calleeFailed.Succeeded).IsFalse();
        await Assert.That(calleeFailed.Failure!.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Policy);
        await Assert.That(Value(simulator, "mcp", zeroQuota.InstanceId!, "Count")).IsEqualTo(0L);
        await Assert.That(Value(simulator, "billing", zero.InstanceId!, "Limit")).IsEqualTo(0L);

        var later = simulator.Create("billing", "Entitlement",
            Props(("Id", "e3"), ("Title", "later"), ("Limit", 10L)));
        var laterQuota = simulator.Create("mcp", "Quota", Props(("Id", "q3"), ("entitlementId", "e3")));
        await Assert.That(later.Succeeded && laterQuota.Succeeded).IsTrue();
        var callerFailed = simulator.Invoke("mcp", laterQuota.InstanceId!, "FailLater");
        await Assert.That(callerFailed.Succeeded).IsFalse();
        await Assert.That(callerFailed.Failure!.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Policy);
        await Assert.That(Value(simulator, "billing", later.InstanceId!, "Limit")).IsEqualTo(10L);
        await Assert.That(Value(simulator, "mcp", laterQuota.InstanceId!, "Count")).IsEqualTo(0L);

        // Rejection at compile: non-public action target and missing relationship.
        const string hiddenBilling = """
            domain Billing
            public entity Entitlement key(Id) {
              Id: Text
              Hidden: action { }
            }
            """;
        const string hiddenMcp = """
            domain Mcp
            uses billing
            Quota: entity {
              Id: Text
              Link: Entitlement optional
              Go: action { invoke Link.Hidden }
            }
            """;
        var hiddenResult = Compile(("billing.poly", hiddenBilling), ("mcp.poly", hiddenMcp));
        await Assert.That(hiddenResult.Succeeded).IsFalse();
        var hiddenMcpDoc = hiddenResult.Documents.Single(document => Path.GetFileName(document.File) == "mcp.poly");
        await Assert.That(hiddenMcpDoc.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "DMCON028" && diagnostic.IsError
            && diagnostic.Message.Contains("Hidden") && diagnostic.Message.Contains("not a public action"))).IsTrue();

        const string touchBilling = """
            domain Billing
            public entity Entitlement key(Id) {
              Id: Text
              public action Touch { }
            }
            """;
        const string missingMcp = """
            domain Mcp
            uses billing
            Quota: entity {
              Id: Text
              Go: action { invoke run.Touch }
            }
            """;
        var missingResult = Compile(("billing.poly", touchBilling), ("mcp.poly", missingMcp));
        await Assert.That(missingResult.Succeeded).IsFalse();
        var missingMcpDoc = missingResult.Documents.Single(document => Path.GetFileName(document.File) == "mcp.poly");
        await Assert.That(missingMcpDoc.Diagnostics.Any(diagnostic =>
            diagnostic.IsError && diagnostic.Message.Contains("relationship")
            && diagnostic.Message.Contains("<Entity>Ref"))).IsTrue()
            .Because(Diagnostics(missingResult));
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_GeneratedHost_ReadMutateAndAtomicRollback_OnSharedSqliteFile(
        CancellationToken cancellationToken) {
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
        using System.Collections.Generic;
        using System.IO;
        using System.Linq;
        using System.Threading;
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

            private static Poly.Generated.Billing.UsageCharge Request() =>
                new Poly.Generated.Billing.UsageCharge { Quantity = 1 };

            private static async Task Main() {
                var directory = Path.Combine(Path.GetTempPath(), "polyws_direct_" + Guid.NewGuid().ToString("N"));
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
                        db.Set<Entitlement>().Add(Must(Entitlement.Create(id: "e1", title: "hello", limit: 5, db: port)));
                        db.Set<Entitlement>().Add(Must(Entitlement.Create(id: "e2", title: "zero", limit: 0, db: port)));
                        db.Set<Entitlement>().Add(Must(Entitlement.Create(id: "e3", title: "later", limit: 10, db: port)));
                        db.SaveChanges();
                    }
                    using (var db = new McpDbContext(mcpOptions)) {
                        db.Set<Quota>().Add(Must(Quota.Create(id: "q1", entitlementId: "e1")));
                        db.Set<Quota>().Add(Must(Quota.Create(id: "q2", entitlementId: "e2")));
                        db.Set<Quota>().Add(Must(Quota.Create(id: "q3", entitlementId: "e3")));
                        db.SaveChanges();
                    }

                    var adapter = new BillingEntitlementAccessAdapter(billingOptions);

                    DomainResult read;
                    using (var db = new McpDbContext(mcpOptions))
                        read = await new QuotaActions(db, adapter).ReadDotAsync("q1");
                    if (!read.IsSuccess)
                        throw new Exception("ReadDot failed: " + read.ErrorMessage);
                    using (var db = new McpDbContext(mcpOptions)) {
                        var q1 = db.Set<Quota>().Single(entity => entity.Id == "q1");
                        if (q1.Last != "hello" || q1.LimitCopy != 5 || !q1.Flag)
                            throw new Exception($"ReadDot wrong: Last={q1.Last} LimitCopy={q1.LimitCopy} Flag={q1.Flag}");
                    }

                    DomainResult viewOk;
                    using (var db = new McpDbContext(mcpOptions))
                        viewOk = await new QuotaActions(db, adapter).ViewOnlyAsync("q1", Request());
                    if (!viewOk.IsSuccess)
                        throw new Exception("ViewOnly failed: " + viewOk.ErrorMessage);

                    DomainResult bump;
                    using (var db = new McpDbContext(mcpOptions))
                        bump = await new QuotaActions(db, adapter).BumpLinkAsync("q1");
                    if (!bump.IsSuccess)
                        throw new Exception("BumpLink failed: " + bump.ErrorMessage);

                    DomainResult viewDenied;
                    using (var db = new McpDbContext(mcpOptions))
                        viewDenied = await new QuotaActions(db, adapter).ViewOnlyAsync("q2", Request());
                    if (viewDenied.IsSuccess || viewDenied.Error?.Kind != DomainFailureKind.Policy)
                        throw new Exception($"ViewOnly on non-positive producer did not fail Policy: {viewDenied.Error?.Kind}");

                    DomainResult guardedDenied;
                    using (var db = new McpDbContext(mcpOptions))
                        guardedDenied = await new QuotaActions(db, adapter).BumpGuardedAsync("q2");
                    if (guardedDenied.IsSuccess || guardedDenied.Error?.Kind != DomainFailureKind.Policy)
                        throw new Exception($"BumpGuarded did not fail Policy: {guardedDenied.Error?.Kind}");

                    DomainResult calleeFailed;
                    using (var db = new McpDbContext(mcpOptions))
                        calleeFailed = await new QuotaActions(db, adapter).CalleeFailsAsync("q2");
                    if (calleeFailed.IsSuccess || calleeFailed.Error?.Kind != DomainFailureKind.Policy)
                        throw new Exception($"CalleeFails did not fail Policy: {calleeFailed.Error?.Kind}");

                    DomainResult callerFailed;
                    using (var db = new McpDbContext(mcpOptions))
                        callerFailed = await new QuotaActions(db, adapter).FailLaterAsync("q3");
                    if (callerFailed.IsSuccess || callerFailed.Error?.Kind != DomainFailureKind.Policy)
                        throw new Exception($"FailLater did not fail Policy: {callerFailed.Error?.Kind}");

                    using (var db = new BillingDbContext(billingOptions)) {
                        var e1 = db.Set<Entitlement>().Single(entity => entity.Id == "e1");
                        var e2 = db.Set<Entitlement>().Single(entity => entity.Id == "e2");
                        var e3 = db.Set<Entitlement>().Single(entity => entity.Id == "e3");
                        if (e1.Limit != 6)
                            throw new Exception($"producer Bump did not persist: {e1.Limit}");
                        if (e2.Limit != 0)
                            throw new Exception($"guarded producer write was not rolled back: {e2.Limit}");
                        if (e3.Limit != 10)
                            throw new Exception($"producer write was not rolled back when caller failed: {e3.Limit}");
                    }
                    using (var db = new McpDbContext(mcpOptions)) {
                        var q1 = db.Set<Quota>().Single(entity => entity.Id == "q1");
                        var q2 = db.Set<Quota>().Single(entity => entity.Id == "q2");
                        var q3 = db.Set<Quota>().Single(entity => entity.Id == "q3");
                        if (q1.Count != 1)
                            throw new Exception($"caller mutation did not persist: {q1.Count}");
                        if (q2.Count != 0)
                            throw new Exception($"caller mutation was not rolled back after callee guard failure: {q2.Count}");
                        if (q3.Count != 0)
                            throw new Exception($"caller mutation was not rolled back after caller failure: {q3.Count}");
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
