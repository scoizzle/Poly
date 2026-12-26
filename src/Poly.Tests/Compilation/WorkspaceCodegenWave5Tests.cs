using System.Reflection;

using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Wave 5A regressions (#1596 aggregate encapsulation and create policy invariants, #1598 explicit
/// IActionScoped snapshot shape, #1599 unwired contract event handlers fail closed) exercised through
/// real EF Core SQLite contexts and the generated workspace assembly.
/// </summary>
public sealed class WorkspaceCodegenWave5Tests {
    private const string Mcp = """
        domain Mcp

        Meter: enum { Documents, Writes }
        PrincipalKind: enum { Human, AgentService }
        Role: enum { Owner, Viewer }
        AuthorizationAction: enum { List, Apply }
        DenyReason: enum { None, InvalidInput, TenantMismatch }

        Tenant: entity key(Id) {
          Id: Text
          principals: many Principal
          quotaMeters: many QuotaMeter

          OpenQuotaMeter: action (
            meterKind: Meter,
            limitValue: Number,
            periodStartAt: DateTime,
            periodEndAt: DateTime
          ) -> QuotaMeter
            require limitValue >= 0
            require periodStartAt < periodEndAt
            require none quotaMeters where meter == meterKind
          {
            create in quotaMeters {
              meter: meterKind
              limit: limitValue
              periodStart: periodStartAt
              periodEnd: periodEndAt
            }
          }
        }

        Principal: entity key(Id) {
          Id: Text
          kind: PrincipalKind
          role: Role
          tenant: Tenant

          decisions: many AuthDecision

          Authorize: action (actionKind: AuthorizationAction, resourceTenant: Tenant) -> AuthDecision
          {
            if (tenant Id != resourceTenant Id) {
              create in decisions {
                actionKind: actionKind
                allowed: false
                reason: TenantMismatch
                resourceTenant: resourceTenant
              }
            } else {
              create in decisions {
                actionKind: actionKind
                allowed: true
                reason: None
                resourceTenant: resourceTenant
              }
            }
          }
        }

        AuthDecision: entity key(Id) {
          Id: Text unique prefixed("auth_")
          actionKind: AuthorizationAction
          allowed: Boolean default(false)
          reason: DenyReason default(InvalidInput)
          resourceTenant: Tenant
          principal: Principal
        }

        QuotaMeter: entity key(Id) {
          Id: Text unique prefixed("qm_")
          meter: Meter
          limit: Number range(0, )
          used: Number range(0, ) default(0)
          seeded: Boolean default(false)
          periodStart: DateTime
          periodEnd: DateTime
          tenant: Tenant

          PeriodOrdered: policy { periodStart < periodEnd }
          WithinLimit: policy { used <= limit }
          SeedOnce: policy { not seeded }

          SeedDocuments: action (documentCount: Number)
            require SeedOnce
            require meter is Documents
            require documentCount >= 0
            require used == 0
          {
            assign used to documentCount
            assign seeded to true
          }
        }

        RunStore: entity key(Id) {
          Id: Text
          capacity: Number range(1, ) default(10000)
          runs: many PolyRun

          Mint: action (producerText: Text) -> PolyRun
            require Length(producerText) > 0
            require count runs < capacity
          {
            create in runs {
              producer: producerText
              attested: true
            }
          }
        }

        PolyRun: entity key(Id) {
          Id: Text unique prefixed("run_")
          producer: Text
          attested: Boolean default(false)
          store: RunStore
          IsAttested: policy { attested }
        }

        Report: entity key(Id) {
          Id: Text
          completed: Boolean default(false)
          Complete: action () require not completed { assign completed to true }
        }

        Booking: entity key(Id) {
          Id: Text
          capacity: Number range(1,)
          booked: Number range(0,) default(0)
          Full: policy { booked >= capacity }
          Book: action () require not Full { assign booked to booked + 1 }
        }

        Coupon: entity key(Id) {
          Id: Text
          issuedTo: Text optional
          HasIssuer: policy { issuedTo is not null }
        }
        """;

    private const string Authoring = """
        domain Authoring

        public value ProposalAcceptedPayload {
          documentId: Text
        }

        public entity Proposal key(Id) {
          Id: Text
          accepted: Boolean default(false)
          Open: stage {
            public action Accept (request: ProposalAcceptedPayload) {
              assign accepted to true
              transition to Accepted
            }
          }
          Accepted: stage { }
        }

        ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accepted
        """;

    private const string Decomposition = """
        domain Decomposition

        public value DraftRecordedPayload {
          reason: Text
        }

        public entity DecompositionRun key(Id) {
          Id: Text
          published: Boolean default(false)
          public action PublishDraft (reason: Text) require not published {
            assign published to true
          }
        }

        DraftRecorded: event DraftRecordedPayload on DecompositionRun.PublishDraft
        """;

    private const string Parity = """
        domain Parity

        public value ParityCompletedPayload {
          revision: Text
        }

        public entity ParityReport key(Id) {
          Id: Text
          completed: Boolean default(false)
          public action Complete (revision: Text) require not completed {
            assign completed to true
          }
        }

        ParityCompleted: event ParityCompletedPayload on ParityReport.Complete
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
            files.Add(("Wave5Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static string RunProbe(Assembly assembly, string typeName = "Wave5Probe.Probe") {
        var result = assembly.GetType(typeName)!.GetMethod("Run")!.Invoke(null, null);
        return result as string ?? "";
    }

    [Test]
    public async Task CreateEncapsulation_ChildFactoriesInternal_ActionStateNotInputs_PoliciesEnforced_AndSimulatorMatches() {
        var compiled = Compile(("mcp.poly", Mcp));
        const string probe = """
            using System;
            using System.Linq;
            using System.Reflection;
            using Mcp;
            using Poly.Runtime;

            namespace Wave5Probe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private static MethodInfo CreateMethod(Type type, bool publicOnly) =>
                    type.GetMethods((publicOnly ? BindingFlags.Public : BindingFlags.NonPublic) | BindingFlags.Static)
                        .Single(m => m.Name == "Create");

                private static bool HasPublicCreate(Type type) =>
                    type.GetMethods(BindingFlags.Public | BindingFlags.Static).Any(m => m.Name == "Create");

                private static (bool Success, string? Kind, string? Guard) InvokeInternalCreate(
                    Type type, params (string Name, object? Value)[] values) {
                    var method = CreateMethod(type, publicOnly: false);
                    var parameters = method.GetParameters();
                    var args = parameters.Select(p => {
                        var match = values.FirstOrDefault(v => string.Equals(v.Name, p.Name, StringComparison.OrdinalIgnoreCase));
                        return match.Name is not null ? match.Value : p.HasDefaultValue ? p.DefaultValue : null;
                    }).ToArray();
                    var result = method.Invoke(null, args)!;
                    var success = (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;
                    var error = result.GetType().GetProperty("Error")!.GetValue(result);
                    return (success,
                        error?.GetType().GetProperty("Kind")?.GetValue(error)?.ToString(),
                        error?.GetType().GetProperty("Guard")?.GetValue(error)?.ToString());
                }

                public static string Run()
                {
                    // #1596: every child factory that links into an owning aggregate is internal.
                    foreach (var type in new[] { typeof(AuthDecision), typeof(QuotaMeter), typeof(PolyRun) })
                    {
                        if (HasPublicCreate(type))
                            return $"{type.Name}.Create is still public";
                    }
                    if (!CreateMethod(typeof(Tenant), publicOnly: true).IsPublic)
                        return "root Tenant.Create should stay public";

                    // #1596: action-assigned defaulted properties are not Create inputs at all.
                    var quotaCreate = CreateMethod(typeof(QuotaMeter), publicOnly: false);
                    var quotaParams = quotaCreate.GetParameters().Select(p => p.Name).ToList();
                    if (quotaParams.Contains("used") || quotaParams.Contains("seeded"))
                        return "QuotaMeter.Create still accepts used/seeded: " + string.Join(",", quotaParams);

                    var port = new InMemoryStoragePort();
                    var tenant = Must(Tenant.Create(id: "ten_a"));
                    var other = Must(Tenant.Create(id: "ten_b"));
                    var principal = Must(Principal.Create(id: "prin_1", kind: PrincipalKind.Human, role: Role.Owner, tenant: tenant));

                    // #1596: cross-tenant authorization cannot be forged; the action's denial is the only path.
                    var denied = Must(principal.Authorize(AuthorizationAction.Apply, other, port));
                    if (denied.Allowed || denied.Reason != DenyReason.TenantMismatch)
                        return $"cross-tenant decision was allowed={denied.Allowed} reason={denied.Reason}";
                    if (principal.Decisions.Count != 1)
                        return "Anchor decision count mismatch";
                    var allowed = Must(principal.Authorize(AuthorizationAction.List, tenant, port));
                    if (!allowed.Allowed || allowed.Reason != DenyReason.None)
                        return "same-tenant decision was not allowed";

                    // #1596: QuotaMeter used/seeded stay at their declared defaults; unordered periods fail PeriodOrdered.
                    var start = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc);
                    var end = new DateTime(2026, 1, 11, 0, 0, 0, DateTimeKind.Utc);
                    var unordered = InvokeInternalCreate(typeof(QuotaMeter),
                        ("meter", Meter.Documents), ("limit", 10L), ("periodStart", end), ("periodEnd", start),
                        ("tenant", tenant), ("db", port));
                    if (unordered.Success || unordered.Kind != "Policy" || unordered.Guard != "PeriodOrdered")
                        return $"unordered QuotaMeter was not refused by PeriodOrdered: {unordered.Kind}/{unordered.Guard}";
                    var opened = Must(tenant.OpenQuotaMeter(Meter.Documents, 10L, start, end, port));
                    if (opened.Used != 0L || opened.Seeded)
                        return $"action-created QuotaMeter had forged state used={opened.Used} seeded={opened.Seeded}";

                    // #1596: PolyRun is minted only through RunStore.Mint, which enforces capacity and attests.
                    var store = Must(RunStore.Create(id: "rs1", capacity: 1L));
                    var first = Must(store.Mint("p1", port));
                    if (!first.Attested || store.Runs.Count != 1)
                        return "Mint did not attest the first run";
                    var second = store.Mint("p2", port);
                    if (second.IsSuccess || store.Runs.Count != 1)
                        return "Mint bypassed the run capacity guard";

                    // #1596: a root action-assigned defaulted property is not a public Create input either.
                    var reportParams = typeof(Report).CreateParameters();
                    if (reportParams.Contains("completed"))
                        return "Report.Create still accepts completed";

                    // Predicate policies stay predicates: `require not Full` must not refuse a valid new Booking,
                    // and a bare null-presence policy must not refuse a valid Coupon.
                    var booking = Must(Booking.Create(id: "b1", capacity: 2L));
                    if (!booking.Book().IsSuccess || !booking.Book().IsSuccess)
                        return "Booking.Book failed before capacity";
                    var full = booking.Book();
                    if (full.IsSuccess || full.Error?.Guard != "Full")
                        return "Booking.Book did not stop at capacity";
                    _ = Must(Coupon.Create(id: "c1"));

                    return "ok";
                }

                private static string[] CreateParameters(this Type type) =>
                    type.GetMethod("Create", BindingFlags.Public | BindingFlags.Static)!
                        .GetParameters().Select(p => p.Name).ToArray()!;
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        // The simulator's create door matches the generated public Create: child entities are action-created only,
        // and aliased action-assigned state cannot be supplied as an initial property.
        var simulator = new WorkspaceSimulator(compiled);
        var tenantStep = simulator.Create("mcp", "Tenant", new Dictionary<string, object?> { ["Id"] = "ten_a" });
        await Assert.That(tenantStep.Succeeded).IsTrue().Because(tenantStep.Message ?? "");
        var forgedChild = simulator.Create("mcp", "AuthDecision", new Dictionary<string, object?> {
            ["actionKind"] = "Apply", ["allowed"] = true, ["reason"] = "None",
            ["resourceTenant"] = tenantStep.InstanceId!, ["principal"] = tenantStep.InstanceId!,
        });
        await Assert.That(forgedChild.Succeeded).IsFalse();
        await Assert.That(forgedChild.Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Argument);
        var forgedState = simulator.Create("mcp", "Report", new Dictionary<string, object?> {
            ["Id"] = "r1", ["completed"] = true,
        });
        await Assert.That(forgedState.Succeeded).IsFalse();
        await Assert.That(forgedState.Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Argument);
    }

    [Test]
    public async Task ActionScoped_SnapshotRestoreAreExplicitAndTyped_NoPublicStateMutator() {
        var compiled = Compile(("mcp.poly", Mcp));
        const string probe = """
            using System;
            using System.Linq;
            using System.Reflection;
            using Mcp;
            using Poly.Runtime;

            namespace Wave5Probe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    var entities = typeof(Probe).Assembly.GetTypes()
                        .Where(t => !t.IsAbstract && typeof(IActionScoped).IsAssignableFrom(t))
                        .ToList();
                    if (entities.Count == 0)
                        return "no generated entities found";
                    foreach (var type in entities)
                    {
                        if (type.GetMethod("__Restore", BindingFlags.Public | BindingFlags.Instance) is not null)
                            return $"{type.Name}.__Restore is public";
                        if (type.GetMethod("__Snapshot", BindingFlags.Public | BindingFlags.Instance) is not null)
                            return $"{type.Name}.__Snapshot is public";
                        var snapshotType = type.GetNestedTypes(BindingFlags.NonPublic)
                            .FirstOrDefault(t => t.IsNestedPrivate && t.Name.EndsWith("SnapshotState", StringComparison.Ordinal));
                        if (snapshotType is null || !snapshotType.IsSealed)
                            return $"{type.Name} has no private sealed snapshot state";
                    }

                    var tenant = Must(Tenant.Create(id: "ten_a"));
                    var principal = Must(Principal.Create(id: "prin_1", kind: PrincipalKind.Human, role: Role.Viewer, tenant: tenant));
                    var scopedInterface = typeof(IActionScoped);
                    var scopedSnapshot = scopedInterface.GetMethod("__Snapshot")!.Invoke(principal, null);
                    if (scopedSnapshot is null)
                        return "snapshot returned null";
                    var restore = scopedInterface.GetMethod("__Restore")!;
                    try
                    {
                        restore.Invoke(principal, new object?[] { new object() });
                        return "foreign snapshot state was accepted";
                    }
                    catch (TargetInvocationException ex) when (ex.InnerException is InvalidCastException) { }
                    restore.Invoke(principal, new object?[] { scopedSnapshot });
                    if (principal.Role != Role.Viewer)
                        return "round-trip restore changed state";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        var entitySource = files["Mcp/Principal.cs"];
        await Assert.That(entitySource).Contains("object IActionScoped.__Snapshot()");
        await Assert.That(entitySource).DoesNotContain("public object __Snapshot");
        await Assert.That(entitySource).DoesNotContain("object?[]");
    }

    [Test]
    public async Task EfLoadedContractEventProducers_UnwiredFailMissingHandlerAndRollBack_WiredDeliver() {
        var compiled = Compile(
            ("authoring.poly", Authoring),
            ("decomposition.poly", Decomposition),
            ("parity.poly", Parity));
        const string probe = """
            using System;
            using System.Linq;
            using Authoring;
            using Decomposition;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Parity;
            using Poly.Runtime;

            namespace Wave5Probe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private sealed class AcceptHandler : IProposalAcceptedHandler
                {
                    public int Calls;
                    public string? Seen;
                    public DomainResult Handle(string documentId)
                    {
                        Calls++;
                        Seen = documentId;
                        return DomainResult.Success();
                    }
                }

                private sealed class DraftHandler : IDraftRecordedHandler
                {
                    public int Calls;
                    public string? Seen;
                    public DomainResult Handle(string reason)
                    {
                        Calls++;
                        Seen = reason;
                        return DomainResult.Success();
                    }
                }

                private sealed class ParityHandler : IParityCompletedHandler
                {
                    public int Calls;
                    public string? Seen;
                    public DomainResult Handle(string revision)
                    {
                        Calls++;
                        Seen = revision;
                        return DomainResult.Success();
                    }
                }

                private static (SqliteConnection Connection, DbContextOptions<TContext> Options, TContext Db) Open<TContext>(SqliteConnection connection)
                    where TContext : DbContext
                {
                    var builder = new DbContextOptionsBuilder<TContext>().UseSqlite(connection);
                    var options = builder.Options;
                    var db = (TContext)Activator.CreateInstance(typeof(TContext), options)!;
                    db.Database.EnsureCreated();
                    return (connection, options, db);
                }

                public static string Run()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var authoringOptions = new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite(connection).Options;
                    using (var seed = new AuthoringDbContext(authoringOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<Proposal>().Add(Must(Proposal.Create(id: "p1")));
                        seed.SaveChanges();
                    }
                    using (var db = new AuthoringDbContext(authoringOptions))
                    {
                        var loaded = db.Set<Proposal>().Single();
                        var unwired = loaded.Accept(new ProposalAcceptedPayload { DocumentId = "doc_1" });
                        if (unwired.IsSuccess || unwired.Error?.Kind != DomainFailureKind.MissingHandler)
                            return $"unwired Proposal.Accept did not fail MissingHandler: {unwired.Error?.Kind}";
                        if (loaded.Accepted || loaded.CurrentStage != ProposalStage.Open)
                            return "unwired Proposal.Accept did not roll back";
                        db.SaveChanges();
                    }
                    using (var verify = new AuthoringDbContext(authoringOptions))
                    {
                        var reloaded = verify.Set<Proposal>().Single();
                        if (reloaded.Accepted || reloaded.CurrentStage != ProposalStage.Open)
                            return "unwired Proposal.Accept was persisted";
                        var handler = new AcceptHandler();
                        reloaded.ProposalAcceptedHandler = handler;
                        var wired = reloaded.Accept(new ProposalAcceptedPayload { DocumentId = "doc_1" });
                        if (!wired.IsSuccess)
                            return $"wired Proposal.Accept failed: {wired.ErrorMessage}";
                        if (handler.Calls != 1 || handler.Seen != "doc_1")
                            return $"wired Proposal.Accept did not deliver the event: calls={handler.Calls} seen={handler.Seen}";
                        if (!reloaded.Accepted || reloaded.CurrentStage != ProposalStage.Accepted)
                            return "wired Proposal.Accept did not commit";
                        verify.SaveChanges();
                    }

                    using var decompositionConnection = new SqliteConnection("Data Source=:memory:");
                    decompositionConnection.Open();
                    var decompositionOptions = new DbContextOptionsBuilder<DecompositionDbContext>().UseSqlite(decompositionConnection).Options;
                    using (var seed = new DecompositionDbContext(decompositionOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<DecompositionRun>().Add(Must(DecompositionRun.Create(id: "d1")));
                        seed.SaveChanges();
                    }
                    using (var db = new DecompositionDbContext(decompositionOptions))
                    {
                        var loaded = db.Set<DecompositionRun>().Single();
                        var unwired = loaded.PublishDraft("draft");
                        if (unwired.IsSuccess || unwired.Error?.Kind != DomainFailureKind.MissingHandler)
                            return $"unwired PublishDraft did not fail MissingHandler: {unwired.Error?.Kind}";
                        if (loaded.Published)
                            return "unwired PublishDraft did not roll back";
                        db.SaveChanges();
                    }
                    using (var verify = new DecompositionDbContext(decompositionOptions))
                    {
                        var reloaded = verify.Set<DecompositionRun>().Single();
                        if (reloaded.Published)
                            return "unwired PublishDraft was persisted";
                        var handler = new DraftHandler();
                        reloaded.DraftRecordedHandler = handler;
                        var wired = reloaded.PublishDraft("draft");
                        if (!wired.IsSuccess)
                            return $"wired PublishDraft failed: {wired.ErrorMessage}";
                        if (handler.Calls != 1 || handler.Seen != "draft" || !reloaded.Published)
                            return $"wired PublishDraft did not deliver/commit: calls={handler.Calls} seen={handler.Seen}";
                        verify.SaveChanges();
                    }

                    using var parityConnection = new SqliteConnection("Data Source=:memory:");
                    parityConnection.Open();
                    var parityOptions = new DbContextOptionsBuilder<ParityDbContext>().UseSqlite(parityConnection).Options;
                    using (var seed = new ParityDbContext(parityOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<ParityReport>().Add(Must(ParityReport.Create(id: "r1")));
                        seed.SaveChanges();
                    }
                    using (var db = new ParityDbContext(parityOptions))
                    {
                        var loaded = db.Set<ParityReport>().Single();
                        var unwired = loaded.Complete("r42");
                        if (unwired.IsSuccess || unwired.Error?.Kind != DomainFailureKind.MissingHandler)
                            return $"unwired Complete did not fail MissingHandler: {unwired.Error?.Kind}";
                        if (loaded.Completed)
                            return "unwired Complete did not roll back";
                        db.SaveChanges();
                    }
                    using (var verify = new ParityDbContext(parityOptions))
                    {
                        var reloaded = verify.Set<ParityReport>().Single();
                        if (reloaded.Completed)
                            return "unwired Complete was persisted";
                        var handler = new ParityHandler();
                        reloaded.ParityCompletedHandler = handler;
                        var wired = reloaded.Complete("r42");
                        if (!wired.IsSuccess)
                            return $"wired Complete failed: {wired.ErrorMessage}";
                        if (handler.Calls != 1 || handler.Seen != "r42" || !reloaded.Completed)
                            return $"wired Complete did not deliver/commit: calls={handler.Calls} seen={handler.Seen}";
                        verify.SaveChanges();
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["Authoring/Proposal.cs"]).Contains("DomainFailure.MissingHandler(");
        await Assert.That(files["Decomposition/DecompositionRun.cs"]).Contains("DomainFailure.MissingHandler(");
        await Assert.That(files["Parity/ParityReport.cs"]).Contains("DomainFailure.MissingHandler(");
    }

    private static string FileOf(WorkspaceCompileResult compiled, string domain, string fileName) =>
        compiled.Documents.Single(unit => unit.DomainName == domain)
            .Files.Single(file => file.FileName == fileName).Source;

    [Test]
    public async Task RequiredNavigation_IsNonNullable_AndGuardDoesNotNullCheckIt() {
        const string source = """
            domain Mcp

            Tenant: entity key(Id) {
              Id: Text unique length(1, 128)
            }

            Principal: entity key(Id) {
              Id: Text unique prefixed("prin_")
              tenant: Tenant
              roles: many RoleEntry
              SameTenant: policy { tenant Id == "t1" }
              Check: action () require SameTenant { }
            }

            RoleEntry: entity key(Id) {
              Id: Text unique prefixed("role_")
              label: Text
              principal: Principal
            }
            """;
        var compiled = Compile(("mcp.poly", source));
        var principal = FileOf(compiled, "Mcp", "Principal.cs");
        await Assert.That(principal).Contains("public Mcp.Tenant Tenant { get; private set; } = null!;");
        await Assert.That(principal).Contains("ActionScope.RequireVersion(this.Tenant);");
        await Assert.That(principal).Contains("return this.Tenant.Id == \"t1\";");
        await Assert.That(principal).DoesNotContain("this.Tenant != null");
        var role = FileOf(compiled, "Mcp", "RoleEntry.cs");
        await Assert.That(role).Contains("public Mcp.Principal Principal { get; private set; } = null!;");
    }

    [Test]
    public async Task LengthZeroLowerBound_EmitsNoTautologicalGuard_AndCollectionFieldsAreReadonlyWithAddRange() {
        const string source = """
            domain Audit

            AuditLog: entity key(Id) {
              Id: Text unique prefixed("alog_")
              entries: many Entry
              Record: action (documentRef: Text) require Length(documentRef) >= 0 {
                create in entries { documentId: documentRef }
              }
            }

            Entry: entity key(Id) {
              Id: Text unique prefixed("ent_")
              documentId: Text
              log: AuditLog
            }
            """;
        var compiled = Compile(("audit.poly", source));
        var log = FileOf(compiled, "Audit", "AuditLog.cs");
        await Assert.That(log).DoesNotContain("documentRef.Length >= 0");
        await Assert.That(log).DoesNotContain("Length(documentRef) >= 0");
        await Assert.That(log).Contains("private readonly List<Entry> _entries = new List<Entry>();");
        await Assert.That(log).Contains("this._entries.Clear();");
        await Assert.That(log).Contains("this._entries.AddRange(__state.Slot1);");
        await Assert.That(log).DoesNotContain("foreach (var __item");
    }

    [Test]
    public async Task QuantifierReadingChildPolicy_TracksChildPropertyMutationOnOwner() {
        const string source = """
            domain Watch
            uses persistence

            Parent: entity key(Id) {
              Id: Text unique prefixed("par_")
              children: many Child
              Clean: policy { none children where IsBad }
            }

            Child: entity key(Id) {
              Id: Text unique prefixed("chi_")
              bad: Boolean default(false)
              parent: Parent
              IsBad: policy { bad }
              Break: action require not IsBad { assign bad to true }
            }
            """;
        var compiled = Compile(("watch.poly", source));
        var child = FileOf(compiled, "Watch", "Child.cs");
        await Assert.That(child).Contains("public DomainResult Break()");
        await Assert.That(child).Contains("ActionScope.RequireVersion(this.Parent);");
        await Assert.That(child).Contains("this.Bad = true;");
        var parent = FileOf(compiled, "Watch", "Parent.cs");
        await Assert.That(parent).Contains("internal DomainResult AttachChildren(Child child)");
        await Assert.That(parent).Contains("ActionScope.RequireVersion(this);");
    }

    [Test]
    public async Task PublicEnumOnlyDomain_OwnsNoEmptyProject_AndIsNotReferenced() {
        const string kernel = """
            domain Kernel

            public enum Role { Owner, Editor, Viewer }
            """;
        const string app = """
            domain App
            uses persistence

            Item: entity key(Id) {
              Id: Text unique prefixed("item_")
              Name: Text
            }
            """;
        var compiled = Compile(("kernel.poly", kernel), ("app.poly", app));
        var projectDomains = WorkspaceCSharpGenerator.ProjectDomainNames(compiled.Documents);
        await Assert.That(projectDomains).Contains("App");
        await Assert.That(projectDomains).DoesNotContain("Kernel");

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        await Assert.That(plan.Files.Select(file => file.RelativePath)).DoesNotContain("Kernel/Kernel.csproj");
        await Assert.That(plan.Files.Single(file => file.RelativePath == "PolyWorkspace.slnx").Text)
            .DoesNotContain("Kernel/Kernel.csproj");
        await Assert.That(plan.Files.Single(file => file.RelativePath == "Host/Host.csproj").Text)
            .DoesNotContain("../Kernel/Kernel.csproj");
        await Assert.That(plan.Files.Single(file => file.RelativePath == "Contracts/Kernel.cs").Text)
            .Contains("public enum Role");
    }

    [Test]
    public async Task RuntimeSource_UsesDecimalPlatformOperations_WithoutDeadRangeChecks() {
        var compiled = Compile(("orders.poly", "domain Orders\nOrder: entity { Name: Text }\n"));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var runtime = plan.Files.Single(file => file.RelativePath == "Poly.Runtime/Poly.Runtime.cs").Text;
        await Assert.That(runtime).Contains("decimal.Multiply(left, right);");
        await Assert.That(runtime).Contains("decimal.Divide(left, right);");
        await Assert.That(runtime).DoesNotContain("__product");
        await Assert.That(runtime).DoesNotContain("__quotient");
        await Assert.That(runtime).Contains("internal enum FrameState");
        await Assert.That(runtime).DoesNotContain("sealed public bool IsSuccess");
    }
}
