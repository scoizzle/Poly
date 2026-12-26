using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Wave 4A regressions: #1588 EF model build ignores injected operation ports, #1589 storage-port
/// reservation rollback and failed-save pending-key clearing, #1590 append-only action concurrency,
/// and #526 public Create boundary.
/// </summary>
public sealed class WorkspaceCodegenWave4Tests {
    private const string Billing = """
        domain Billing

        public entity Entitlement key(Id) {
          Id: Text
          Limit: Number
          Used: Number
          WithinLimit: policy { Used <= Limit }
          public action CheckUsage (quantity: Number) require WithinLimit { }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses billing
        uses persistence

        QuotaMeter: entity {
          Id: Text
          DelegateUsage: action (quantity: Number) { }
        }

        RecordMeterUsage: bind Billing CheckUsage to DelegateUsage quantity
        """;

    private const string Cutover = """
        domain Cutover

        public entity CutoverPlan key(Id) {
          Id: Text
          Ready: Boolean
          IsReady: policy { Ready }
          public action CheckReady (sliceNameText: Text) require IsReady { }
        }
        """;

    private const string Deployment = """
        domain Deployment
        uses cutover
        uses persistence

        DeploymentProfile: entity {
          Id: Text
          AskCutover: action (request: Text) { }
        }

        CheckCutoverReadiness: bind Cutover CheckReady to AskCutover request
        """;

    private const string Limits = """
        domain Limits

        public entity ResourceLimits key(Id) {
          Id: Text
          MaxEntities: Number
          public action CheckCaps (entityCount: Number) require entityCount <= MaxEntities { }
        }
        """;

    private const string Decomposition = """
        domain Decomposition
        uses limits
        uses persistence

        DecompositionWorkspace: entity {
          Id: Text
          CheckLimits: action (request: Number) { }
        }

        ReadLimits: bind Limits CheckCaps to CheckLimits request
        """;

    private const string StorageBilling = """
        domain Billing
        Tenant: entity key(Id) {
          Id: Text unique
        }
        """;

    private const string StorageMcp = """
        domain Mcp
        Tenant: entity key(Id) {
          Id: Text unique
        }
        """;

    private const string Mint = """
        domain Mint
        Item: entity key(Id) {
          Id: Text unique prefixed("itm_")
          Label: Text
        }
        Token: entity key(Id) {
          Id: Uuid unique default(Guid)
          Label: Text optional
        }
        """;

    private const string Registry = """
        domain Registry
        Widget: entity {
          Code: Text unique
          Relabel: action (code: Text) {
            assign Code to code
          }
        }
        """;

    private const string ClaimsDerivedInitializer = """
        domain Claims

        Claim: entity key(Id) {
          Id: Text prefixed("clm_")
          Amount: Number
          tier: Text optional
          Review: action (nextTier: Text) { assign tier to nextTier }
        }

        Contract: entity key(Id) {
          Id: Text prefixed("ctr_")
          claims: many Claim
          FileTiered: action (amount: Number, tierValue: Text) {
            create in claims {
              Amount: amount
              tier: tierValue
            }
          }
        }
        """;

    private const string Claims = """
        domain Claims

        Claim: entity key(Id) {
          Id: Text prefixed("clm_")
          Amount: Number range(1, 1000)
          tier: Text optional
          payments: many Payment
          Review: action (nextTier: Text) require Length(nextTier) > 0 {
            assign tier to nextTier
          }
          AddPayment: action (amount: Number) {
            create in payments { Amount: amount }
          }
        }

        Payment: entity {
          Amount: Number range(1, 1000)
        }

        Contract: entity key(Id) {
          Id: Text prefixed("ctr_")
          Limit: Number
          Paid: Number
          claims: many Claim
          HasRoom: policy { Paid < Limit }
          FileClaim: action (amount: Number) require HasRoom {
            create in claims { Amount: amount }
          }
        }
        """;

    private static WorkspaceCompiler Workspace() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = Workspace().Compile(
            [.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static (Assembly Assembly, Dictionary<string, string> Files) CompileWorkspaceAssembly(
        WorkspaceCompileResult compiled, string? probeSource = null) {
        var directory = HostingTestSupport.TempDir();
        var aliasesByDomain = WorkspaceCSharpGenerator.ContractAliasesByDomain(compiled.Documents);
        var mergedAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new List<(string FileName, string Source)>();
        foreach (var unit in compiled.Documents) {
            var domainName = unit.DomainName!;
            var aliases = aliasesByDomain[domainName];
            foreach (var (name, target) in aliases)
                mergedAliases.TryAdd(name, target);
            var plan = ProjectOutput.Plan(
                unit,
                directory,
                projectReferences: null,
                workspace: new WorkspaceDomainProjection(
                    ["../Poly.Runtime/Poly.Runtime.csproj", "../Contracts/Contracts.csproj"],
                    aliases.Keys.ToHashSet(StringComparer.Ordinal),
                    aliases));
            var output = plan switch {
                ProjectOutput planned => planned,
                ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
                _ => throw new InvalidOperationException("Unexpected output plan."),
            };
            output.Write();
            foreach (var path in output.WrittenFiles.Where(path =>
                path.EndsWith(".cs", StringComparison.Ordinal)
                && !string.Equals(Path.GetFileName(path), "GlobalUsings.cs", StringComparison.Ordinal)))
                files.Add(($"{domainName}/{Path.GetFileName(path)}", File.ReadAllText(path)));
        }
        if (mergedAliases.Count > 0)
            files.Add(("GlobalUsings.cs", WorkspaceCSharpGenerator.ContractAliasSource(mergedAliases)));
        var workspace = WorkspaceOutput.Plan(compiled.Documents, directory) switch {
            WorkspaceOutput planned => planned,
            WorkspaceOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
            _ => throw new InvalidOperationException("Unexpected workspace plan."),
        };
        workspace.Write();
        foreach (var path in workspace.WrittenFiles.Where(path => path.EndsWith(".cs", StringComparison.Ordinal)))
            files.Add((Path.GetRelativePath(directory, path), File.ReadAllText(path)));
        if (probeSource is not null)
            files.Add(("Wave4Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static string RunProbe(Assembly assembly, string typeName = "Wave4Probe.Probe") {
        var result = assembly.GetType(typeName)!.GetMethod("Run")!.Invoke(null, null);
        return result as string ?? "";
    }

    [Test]
    public async Task EveryGeneratedDbContext_BuildsAndEnsureCreated_AndQuotaMeterRoundTrips() {
        var compiled = Compile(
            ("billing.poly", Billing),
            ("mcp.poly", Mcp),
            ("cutover.poly", Cutover),
            ("deployment.poly", Deployment),
            ("limits.poly", Limits),
            ("decomposition.poly", Decomposition));
        const string probe = """
            using System;
            using System.Linq;
            using System.Reflection;
            using Billing;
            using Cutover;
            using Decomposition;
            using Deployment;
            using Limits;
            using Mcp;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            namespace Wave4Probe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    var contexts = typeof(Probe).Assembly.GetTypes()
                        .Where(t => !t.IsAbstract && typeof(DbContext).IsAssignableFrom(t))
                        .OrderBy(t => t.Name, StringComparer.Ordinal)
                        .ToList();
                    if (contexts.Count < 6)
                        return $"expected 6 DbContexts, found {contexts.Count}";
                    foreach (var contextType in contexts)
                    {
                        using var connection = new SqliteConnection("Data Source=:memory:");
                        connection.Open();
                        var builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType);
                        var builder = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
                        builder.UseSqlite(connection);
                        using var db = (DbContext)Activator.CreateInstance(contextType, builder.Options)!;
                        _ = db.Model;
                        db.Database.EnsureCreated();
                    }

                    using var quotaConnection = new SqliteConnection("Data Source=:memory:");
                    quotaConnection.Open();
                    var options = new DbContextOptionsBuilder<McpDbContext>().UseSqlite(quotaConnection).Options;
                    using (var seed = new McpDbContext(options))
                    {
                        seed.Database.EnsureCreated();
                        var quota = Must(QuotaMeter.Create(id: "q1"));
                        seed.QuotaMeters.Add(quota);
                        seed.SaveChanges();
                    }
                    using (var verify = new McpDbContext(options))
                    {
                        var loaded = verify.QuotaMeters.Single();
                        var unwired = loaded.DelegateUsage(1, null);
                        if (unwired.IsSuccess || unwired.Error?.Kind != DomainFailureKind.MissingHandler)
                            return $"unwired DelegateUsage did not fail MissingHandler: {unwired.Error?.Kind}";
                        if (verify.Model.FindEntityType(typeof(QuotaMeter))!.FindProperty("BillingOperations") is not null)
                            return "injected BillingOperations port was mapped as a column";
                        var wired = loaded.DelegateUsage(2, new BillingOperationsAdapter(
                            new WorkspaceExecutionContext(),
                            Must(Entitlement.Create(id: "e1", limit: 10, used: 1))));
                        if (!wired.IsSuccess)
                            return $"wired DelegateUsage failed: {wired.ErrorMessage}";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
    }

    [Test]
    public async Task StoragePort_RollbackFailedSaveUnknownKeysAndDomainQualifiedInMemoryKeys() {
        var compiled = Compile(
            ("billing.poly", StorageBilling),
            ("mcp.poly", StorageMcp),
            ("mint.poly", Mint),
            ("registry.poly", Registry));
        const string probe = """
            using System;
            using System.Linq;
            using Billing;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Registry;
            using Poly.Runtime;

            namespace Wave4Probe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var options = new DbContextOptionsBuilder<BillingDbContext>().UseSqlite(connection).Options;
                    using var db = new BillingDbContext(options);
                    db.Database.EnsureCreated();

                    // #1589: rollback releases the frame's unique-key reservation so a retry succeeds.
                    var rollback = ActionScope.Begin();
                    var first = Billing.Tenant.Create(id: "ten_rb", db: db);
                    if (!first.IsSuccess)
                        return $"first create failed: {first.ErrorMessage}";
                    ActionScope.Rollback(rollback);
                    var retry = Billing.Tenant.Create(id: "ten_rb", db: db);
                    if (!retry.IsSuccess)
                        return $"retry after rollback refused: {retry.ErrorMessage}";
                    db.Tenants.Add(retry.Value);
                    db.SaveChanges();

                    // #1589: failed SaveChanges preserves pending keys; retrying after the blocker clears succeeds.
                    var makePending = Billing.Tenant.Create(id: "ten_fail", db: db);
                    if (!makePending.IsSuccess)
                        return $"sync pending create failed: {makePending.ErrorMessage}";
                    var pending = makePending.Value;
                    using var other = new BillingDbContext(options);
                    var makeBlocker = Billing.Tenant.Create(id: "ten_fail", db: other);
                    if (!makeBlocker.IsSuccess)
                        return $"sync blocker create failed: {makeBlocker.ErrorMessage}";
                    var blocker = makeBlocker.Value;
                    other.Tenants.Add(blocker);
                    other.SaveChanges();
                    db.Tenants.Add(pending);
                    var failed = false;
                    try { db.SaveChanges(); }
                    catch (DbUpdateException) { failed = true; }
                    if (!failed)
                        return "SaveChanges did not fail";
                    if (Billing.Tenant.Create(id: "ten_fail", db: db).IsSuccess)
                        return "failed SaveChanges dropped the pending unique reservation";
                    other.Tenants.Remove(blocker);
                    other.SaveChanges();
                    db.SaveChanges();
                    db.ChangeTracker.Clear();
                    if (Billing.Tenant.Create(id: "ten_fail", db: db).IsSuccess)
                        return "saved duplicate bypassed the unique guard";

                    // #1589: failed SaveChangesAsync preserves pending keys too; retry succeeds after the blocker clears.
                    var makeAsyncPending = Billing.Tenant.Create(id: "ten_fail_async", db: db);
                    if (!makeAsyncPending.IsSuccess)
                        return $"async pending create failed: {makeAsyncPending.ErrorMessage}";
                    var asyncPending = makeAsyncPending.Value;
                    using var otherAsync = new BillingDbContext(options);
                    var makeAsyncBlocker = Billing.Tenant.Create(id: "ten_fail_async", db: otherAsync);
                    if (!makeAsyncBlocker.IsSuccess)
                        return $"async blocker create failed: {makeAsyncBlocker.ErrorMessage}";
                    var asyncBlocker = makeAsyncBlocker.Value;
                    otherAsync.Tenants.Add(asyncBlocker);
                    otherAsync.SaveChangesAsync().GetAwaiter().GetResult();
                    db.Tenants.Add(asyncPending);
                    var asyncFailed = false;
                    try { db.SaveChangesAsync().GetAwaiter().GetResult(); }
                    catch (DbUpdateException) { asyncFailed = true; }
                    if (!asyncFailed)
                        return "SaveChangesAsync did not fail";
                    if (Billing.Tenant.Create(id: "ten_fail_async", db: db).IsSuccess)
                        return "failed SaveChangesAsync dropped the pending unique reservation";
                    otherAsync.Tenants.Remove(asyncBlocker);
                    otherAsync.SaveChangesAsync().GetAwaiter().GetResult();
                    db.SaveChangesAsync().GetAwaiter().GetResult();
                    db.ChangeTracker.Clear();
                    if (Billing.Tenant.Create(id: "ten_fail_async", db: db).IsSuccess)
                        return "saved async duplicate bypassed the unique guard";

                    // #1589: unknown entity/property fails closed with ArgumentException and prints the runtime value.
                    foreach (var call in new Action[] {
                        () => db.Exists("Ghost", "Id", "x"),
                        () => db.Exists("Billing.Tenant", "Nope", "x"),
                        () => db.Exists("Tenant", "Id", "x"),
                        () => db.Record("Ghost", "Id", "x"),
                        () => db.Record("Billing.Tenant", "Nope", "x"),
                        () => db.Release("Ghost", "Id", "x"),
                        () => db.TryReserve("Tenant", "Id", "x"),
                    })
                    {
                        try { call(); return "unknown key call did not throw ArgumentException"; }
                        catch (ArgumentException) { }
                    }
                    try { db.Exists("Ghost", "Id", "x"); }
                    catch (ArgumentException ex) {
                        if (!ex.Message.Contains("Ghost", StringComparison.Ordinal))
                            return $"unknown entity message lost its value: {ex.Message}";
                    }
                    try { db.Record("Billing.Tenant", "Nope", "x"); }
                    catch (ArgumentException ex) {
                        if (!ex.Message.Contains("Nope", StringComparison.Ordinal))
                            return $"unknown property message lost its value: {ex.Message}";
                    }

                    // #1589: TryReserve is atomic against pending keys and uses the qualified entity key.
                    if (!db.TryReserve("Billing.Tenant", "Id", "ten_tr"))
                        return "TryReserve refused a fresh key";
                    if (db.TryReserve("Billing.Tenant", "Id", "ten_tr"))
                        return "TryReserve accepted an already-reserved key";

                    // #1589: a frame release followed by a re-record of the same key must not delete the port key on rollback.
                    var registryPort = new InMemoryStoragePort();
                    var original = Registry.Widget.Create(code: "X", db: registryPort);
                    if (!original.IsSuccess)
                        return $"registry create failed: {original.ErrorMessage}";
                    var registryToken = ActionScope.Begin();
                    var renamed = original.Value.Relabel(code: "Y", db: registryPort);
                    if (!renamed.IsSuccess)
                        return $"registry rename failed: {renamed.ErrorMessage}";
                    var inFrameDuplicate = Registry.Widget.Create(code: "X", db: registryPort);
                    if (!inFrameDuplicate.IsSuccess)
                        return $"in-frame reuse failed: {inFrameDuplicate.ErrorMessage}";
                    ActionScope.Rollback(registryToken);
                    if (Registry.Widget.Create(code: "X", db: registryPort).IsSuccess)
                        return "rollback deleted a committed InMemoryStoragePort key";

                    // #1589: the shared InMemoryStoragePort distinguishes same-named entities by domain.
                    var shared = new InMemoryStoragePort();
                    if (!Billing.Tenant.Create(id: "shared_1", db: shared).IsSuccess)
                        return "Billing.Tenant create failed on shared port";
                    if (!Mcp.Tenant.Create(id: "shared_1", db: shared).IsSuccess)
                        return "Mcp.Tenant collided with Billing.Tenant on shared port";
                    if (Billing.Tenant.Create(id: "shared_1", db: shared).IsSuccess)
                        return "Billing.Tenant duplicate was accepted on shared port";

                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        // #1589: a prefixed identity or default(Guid) is minted by Poly and cannot collide; no ExistsWithId probe is emitted.
        var item = files["Mint/Item.cs"];
        await Assert.That(item).DoesNotContain("ExistsWithId");
        await Assert.That(item).DoesNotContain("ActionScope.Exists(");
        var token = files["Mint/Token.cs"];
        await Assert.That(token).DoesNotContain("ExistsWithId");
        await Assert.That(token).DoesNotContain("ActionScope.Exists(");
    }

    [Test]
    public async Task CreateInitializer_ForActionDerivedProperty_IsRefusedWithDiagnostic() {
        var compiled = Workspace().Compile([new WorkspaceDocument("claims.poly", ClaimsDerivedInitializer)]);
        await Assert.That(compiled.Succeeded).IsFalse();
        var diagnostic = compiled.Diagnostics.Single(d => d.Code == "DMEFF001" && d.IsError);
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Message).Contains("action-derived");
    }

    [Test]
    public async Task PublicCreate_DoesNotExposeDerivedStateOrCollections_CreateNavIsInternal_AndFileClaimGuardsHold() {
        var compiled = Compile(("claims.poly", Claims));
        const string probe = """
            using System;
            using Claims;
            using Poly.Runtime;

            namespace Wave4Probe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    var invalid = Contract.Create(limit: 1, paid: 1);
                    if (invalid.IsSuccess || invalid.Error?.Kind != DomainFailureKind.Policy
                        || invalid.Error?.Guard != "HasRoom")
                        return "full Contract.Create was not refused by HasRoom";
                    var full = Must(Contract.Create(limit: 1, paid: 0));
                    typeof(Contract).GetProperty("Paid")!.GetSetMethod(true)!.Invoke(full, new object[] { 1L });
                    if (full.FileClaim(5).IsSuccess)
                        return "FileClaim succeeded on a full contract";
                    if (full.Claims.Count != 0)
                        return "full contract received a claim";

                    var open = Must(Contract.Create(limit: 10, paid: 0));
                    if (!open.FileClaim(5).IsSuccess)
                        return "FileClaim failed on an open contract";
                    if (open.Claims.Count != 1)
                        return "open contract did not receive a claim";
                    var claim = open.Claims[0];
                    if (claim.Tier is not null)
                        return $"new claim already had tier '{claim.Tier}'";
                    if (!claim.Review("Auto").IsSuccess || claim.Tier != "Auto")
                        return "Review did not set the tier";
                    if (!claim.AddPayment(7).IsSuccess || claim.Payments.Count != 1)
                        return "AddPayment did not add a payment";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var contractType = assembly.GetType("Claims.Contract")!;
        var claimType = assembly.GetType("Claims.Claim")!;
        var contractCreate = contractType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == "Create");
        var claimCreate = claimType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == "Create");
        await Assert.That(contractCreate.GetParameters().Select(p => p.Name)).DoesNotContain("claims");
        await Assert.That(claimCreate.GetParameters().Select(p => p.Name)).DoesNotContain("tier");
        await Assert.That(claimCreate.GetParameters().Select(p => p.Name)).DoesNotContain("payments");

        var createClaims = contractType.GetMethod("CreateClaims",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        await Assert.That(createClaims).IsNotNull();
        await Assert.That(createClaims!.IsPublic).IsFalse()
            .Because("the generated create-in helper is internal (#526)");
    }
}
