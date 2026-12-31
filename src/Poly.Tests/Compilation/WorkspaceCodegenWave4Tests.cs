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

        Entitlement: public entity key(Id) {
          Id: Text
          Limit: Number
          Used: Number
          WithinLimit: policy { Used <= Limit }
          CheckUsage: public action (quantity: Number) require WithinLimit { }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses billing
        uses persistence

        QuotaMeter: entity {
          Id: Text
          entitlement: Entitlement optional
          DelegateUsage: action (quantity: Number) {
            invoke entitlement.CheckUsage(quantity: quantity)
          }
        }
        """;

    private const string Cutover = """
        domain Cutover

        CutoverPlan: public entity key(Id) {
          Id: Text
          Ready: Boolean
          IsReady: policy { Ready }
          CheckReady: public action (sliceNameText: Text) require IsReady { }
        }
        """;

    private const string Deployment = """
        domain Deployment
        uses cutover
        uses persistence

        DeploymentProfile: entity key(Id) {
          Id: Text unique
          cutover: CutoverPlan optional
          AskCutover: action (request: Text) {
            invoke cutover.CheckReady(sliceNameText: request)
          }
        }
        """;

    private const string Limits = """
        domain Limits

        ResourceLimits: public entity key(Id) {
          Id: Text
          MaxEntities: Number
          CheckCaps: public action (entityCount: Number) require entityCount <= MaxEntities { }
        }
        """;

    private const string Decomposition = """
        domain Decomposition
        uses limits
        uses persistence

        DecompositionWorkspace: entity {
          Id: Text
          limits: ResourceLimits optional
          CheckLimits: action (request: Number) {
            invoke limits.CheckCaps(entityCount: request)
          }
        }
        """;

    private const string StorageBilling = """
        domain Billing
        Tenant: entity key(Id) {
          Id: Text unique
          Code: Text unique length(1, 32)
          Rename: action (nextCode: Text) { assign Code to nextCode }
        }
        """;

    private const string StorageMcp = """
        domain Mcp
        Tenant: entity key(Id) {
          Id: Text unique
          Code: Text unique length(1, 32)
          Rename: action (nextCode: Text) { assign Code to nextCode }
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

    private static async Task<string> RunProbe(Assembly assembly, string typeName = "Wave4Probe.Probe") {
        var result = assembly.GetType(typeName)!.GetMethod("Run")!.Invoke(null, null);
        if (result is Task<string> pending)
            return await pending;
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
            using System.Threading.Tasks;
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
                private sealed class Port : IStoragePort
                {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static async Task<string> Run()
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

                    using var entitlementConnection = new SqliteConnection("Data Source=:memory:");
                    entitlementConnection.Open();
                    var entitlementOptions = new DbContextOptionsBuilder<BillingDbContext>().UseSqlite(entitlementConnection).Options;
                    using (var seed = new BillingDbContext(entitlementOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<Entitlement>().Add(Must(Entitlement.Create(id: "e1", limit: 10, used: 1)));
                        seed.SaveChanges();
                    }
                    using var quotaConnection = new SqliteConnection("Data Source=:memory:");
                    quotaConnection.Open();
                    var options = new DbContextOptionsBuilder<McpDbContext>().UseSqlite(quotaConnection).Options;
                    using (var seed = new McpDbContext(options))
                    {
                        seed.Database.EnsureCreated();
                        seed.QuotaMeters.Add(Must(QuotaMeter.Create(id: "q1", entitlementId: "e1")));
                        seed.QuotaMeters.Add(Must(QuotaMeter.Create(id: "q2", entitlementId: "missing")));
                        seed.SaveChanges();
                    }
                    using (var verify = new McpDbContext(options))
                    {
                        var loaded = verify.QuotaMeters.Single(entity => entity.Id == "q1");
                        var entityType = verify.Model.FindEntityType(typeof(QuotaMeter))!;
                        if (entityType.FindProperty("BillingOperations") is not null
                            || entityType.FindProperty("BillingEntitlementAccess") is not null)
                            return "injected access port was mapped as a column";
                        var adapter = new BillingEntitlementAccessAdapter(entitlementOptions);
                        var wired = await loaded.DelegateUsageAsync(2, adapter);
                        if (!wired.IsSuccess)
                            return $"wired DelegateUsage failed: {wired.ErrorMessage}";
                        var missing = await verify.QuotaMeters.Single(entity => entity.Id == "q2")
                            .DelegateUsageAsync(1, adapter);
                        if (missing.IsSuccess || missing.Error?.Kind != DomainFailureKind.MissingTarget)
                            return $"missing target was not MissingTarget: {missing.Error?.Kind}";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(await RunProbe(assembly)).IsEqualTo("ok");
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
            using System.Collections.Generic;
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

                    // Standard unit of work: the database unique index is the authority. Create emits
                    // no probe, so both creates succeed and only SaveChanges refuses the duplicate.
                    var first = Billing.Tenant.Create(id: "ten_rb", code: "c1");
                    if (!first.IsSuccess)
                        return $"first create failed: {first.ErrorMessage}";
                    db.Tenants.Add(first.Value);
                    db.SaveChanges();

                    using (var failing = new BillingDbContext(options))
                    {
                        var pending = Billing.Tenant.Create(id: "ten_fail", code: "c2");
                        if (!pending.IsSuccess)
                            return $"sync pending create failed: {pending.ErrorMessage}";
                        using (var other = new BillingDbContext(options))
                        {
                            var blocker = Billing.Tenant.Create(id: "ten_fail", code: "c3");
                            if (!blocker.IsSuccess)
                                return $"sync blocker create failed: {blocker.ErrorMessage}";
                            other.Tenants.Add(blocker.Value);
                            other.SaveChanges();
                        }
                        failing.Tenants.Add(pending.Value);
                        var failed = false;
                        try { failing.SaveChanges(); }
                        catch (DbUpdateException) { failed = true; }
                        if (!failed)
                            return "SaveChanges did not fail on the unique index";
                    }
                    using (var retry = new BillingDbContext(options))
                    {
                        var pending = Billing.Tenant.Create(id: "ten_fail", code: "c4");
                        if (!pending.IsSuccess)
                            return $"retry create failed: {pending.ErrorMessage}";
                        retry.Tenants.Add(pending.Value);
                        var failed = false;
                        try { retry.SaveChanges(); }
                        catch (DbUpdateException) { failed = true; }
                        if (!failed)
                            return "saved duplicate accepted on save";
                    }

                    // create no longer probes the port; assign-time unique still probes the domain's entity name.
                    var registryPort = new ProbePort((entity, property, value) =>
                        entity == "Registry.Widget" && property == "Code" && value == "X");
                    var duplicateCreate = Registry.Widget.Create(code: "X");
                    if (!duplicateCreate.IsSuccess)
                        return "printed create still probed the storage port";
                    if (registryPort.Calls.Count != 0)
                        return "printed create called the storage port";
                    var created = Registry.Widget.Create(code: "Y");
                    if (!created.IsSuccess)
                        return $"registry create failed: {created.ErrorMessage}";
                    if (created.Value.Relabel(code: "X", db: registryPort).IsSuccess)
                        return "printed relabel ignored the existing unique key";
                    if (!created.Value.Relabel(code: "Z", db: registryPort).IsSuccess)
                        return "printed relabel to a free key failed";

                    // Same-named entities in different domains probe distinct domain-qualified keys on assign.
                    var shared = new ProbePort((entity, property, value) =>
                        entity == "Billing.Tenant" && property == "Code" && value == "shared_1");
                    var billing = Billing.Tenant.Create(id: "b1", code: "c5");
                    var mcp = Mcp.Tenant.Create(id: "m1", code: "c6");
                    if (!billing.IsSuccess || !mcp.IsSuccess)
                        return "tenant create failed";
                    if (billing.Value.Rename(nextCode: "shared_1", db: shared).IsSuccess)
                        return "Billing.Tenant duplicate was accepted";
                    if (!mcp.Value.Rename(nextCode: "shared_1", db: shared).IsSuccess)
                        return "Mcp.Tenant collided with Billing.Tenant";
                    if (!shared.Calls.Contains(("Billing.Tenant", "Code", "shared_1"))
                        || !shared.Calls.Contains(("Mcp.Tenant", "Code", "shared_1")))
                        return "domain-qualified unique probes missing";

                    return "ok";
                }

                private sealed class ProbePort : IStoragePort
                {
                    private readonly Func<string, string, string, bool> _exists;
                    public ProbePort(Func<string, string, string, bool> exists) => _exists = exists;
                    public List<(string, string, string)> Calls { get; } = new();
                    public bool Exists(string entity, string property, string value)
                    {
                        Calls.Add((entity, property, value));
                        return _exists(entity, property, value);
                    }
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(await RunProbe(assembly)).IsEqualTo("ok");

        // #1589: a prefixed identity or default(Guid) is minted by Poly and cannot collide; no ExistsWithId probe is emitted.
        var item = files["Mint/Item.cs"];
        await Assert.That(item).DoesNotContain("ExistsWithId");
        await Assert.That(item).DoesNotContain("db.Exists(");
        await Assert.That(item).DoesNotContain("db.TrackKey(");
        await Assert.That(item).DoesNotContain("db.UntrackKey(");
        var token = files["Mint/Token.cs"];
        await Assert.That(token).DoesNotContain("ExistsWithId");
        await Assert.That(token).DoesNotContain("db.Exists(");
        await Assert.That(token).DoesNotContain("db.TrackKey(");
        await Assert.That(token).DoesNotContain("db.UntrackKey(");

        // The simulator still enforces domain-qualified uniqueness and rolls back duplicates.
        var simulator = new WorkspaceSimulator(compiled);
        var billingTenant = simulator.Create("billing", "Tenant", new Dictionary<string, object?> { ["id"] = "shared_1", ["code"] = "c1" });
        await Assert.That(billingTenant.Succeeded).IsTrue();
        var billingDuplicate = simulator.Create("billing", "Tenant", new Dictionary<string, object?> { ["id"] = "shared_1", ["code"] = "c2" });
        await Assert.That(billingDuplicate.Succeeded).IsFalse();
        var mcpTenant = simulator.Create("mcp", "Tenant", new Dictionary<string, object?> { ["id"] = "shared_1", ["code"] = "c3" });
        await Assert.That(mcpTenant.Succeeded).IsTrue();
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
        await Assert.That(await RunProbe(assembly)).IsEqualTo("ok");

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
