using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Wave 6A regressions: construction-invariant policies enforced through both Create factories
/// while plain predicates stay predicate methods, unreachable child-creation diagnostics, and
/// global unique keys on children created through parent actions (in-memory generated code and
/// the workspace simulator).
/// </summary>
public sealed class WorkspaceCodegenWave6Tests {
    private const string Invariants = """
        domain Invariants

        Mode: enum { Alpha, Beta }

        RuleSet: entity key(Id) {
          Id: Text default("rule")
          startLine: Number range(1,)
          endLine: Number range(1,)
          sha: Text
          flag: Boolean default(false)
          value: Text optional
          mode: Mode default(Alpha)
          other: Mode default(Alpha)
          done: Boolean default(false)

          LinesOrdered: policy { startLine <= endLine }
          ShaLength: policy { Length(sha) == 40 or Length(sha) == 64 }
          FlagImpliesValue: policy { not flag or value is not null }
          Pair: policy { mode is Alpha and other is Alpha }
          Available: policy { done }

          Complete: action { assign done to true }
        }

        Bundle: entity key(Id) {
          Id: Text default("bundle")
          items: many Item
          AddItem: action (startLine: Number, endLine: Number, sha: Text) -> Item
          {
            create in items { startLine: startLine  endLine: endLine  sha: sha }
          }
        }

        Item: entity key(Id) {
          Id: Text default("item")
          startLine: Number
          endLine: Number
          sha: Text
          done: Boolean default(false)
          bundle: Bundle

          LinesOrdered: policy { startLine <= endLine }
          ShaLength: policy { Length(sha) == 40 or Length(sha) == 64 }
          Available: policy { done }

          Finish: action { assign done to true }
        }
        """;

    private const string Shards = """
        domain Shards

        Shard: entity key(Id) {
          Id: Text unique prefixed("shrd_")
          documents: many ShardDocument
          AddDocument: action (documentIdText: Text) -> ShardDocument
            require Length(documentIdText) > 0
          {
            create in documents { documentId: documentIdText }
          }
        }

        ShardDocument: entity key(Id) {
          Id: Text unique prefixed("doc_")
          documentId: Text unique length(1, 128)
          formatVersion: Number range(1,) default(1)
          blocked: Boolean default(false)
          blockedReason: Text length(0, 1024) default("")
          shard: Shard

          Block: action (reasonText: Text) {
            assign blocked to true
            assign blockedReason to reasonText
          }
        }
        """;

    private const string CreatableAuthoring = """
        domain Authoring

        Tenant: entity key(Id) {
          Id: Text unique prefixed("ten_")
          Name: Text
          projects: many Project
          OpenProject: action (nameText: Text) -> Project
          {
            create in projects { Name: nameText }
          }
        }

        Project: entity key(Id) {
          Id: Text unique prefixed("proj_")
          Name: Text
          tenant: Tenant
        }
        """;

    private const string UncreatableAuthoring = """
        domain Authoring

        Tenant: entity key(Id) {
          Id: Text unique prefixed("ten_")
          Name: Text
          projects: many Project
        }

        Project: entity key(Id) {
          Id: Text unique prefixed("proj_")
          Name: Text
          tenant: Tenant
        }
        """;

    private static WorkspaceCompiler Workspace() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = Workspace().Compile(
            [.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(diagnostic => diagnostic.IsError).Select(d => $"{d.Code}: {d.Message}")));
        return compiled;
    }

    private static string FileOf(WorkspaceCompileResult compiled, string domain, string fileName) =>
        compiled.Documents.Single(unit => unit.DomainName == domain)
            .Files.Single(file => file.FileName == fileName).Source;

    private static (Assembly Assembly, Dictionary<string, string> Files) CompileWorkspaceAssembly(
        WorkspaceCompileResult compiled, string probeSource) {
        var directory = HostingTestSupport.TempDir();
        var aliasesByDomain = WorkspaceCSharpGenerator.ContractAliasesByDomain(compiled.Documents);
        var files = new List<(string FileName, string Source)>();
        var mergedAliases = new Dictionary<string, string>(StringComparer.Ordinal);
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
        files.Add(("Wave6Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static async Task<string> RunProbe(Assembly assembly) {
        var result = assembly.GetType("Wave6Probe.Probe")!.GetMethod("Run")!.Invoke(null, null);
        if (result is Task<string> pending)
            return await pending;
        return result as string ?? "";
    }

    [Test]
    public async Task ConstructionInvariants_EnforcedInBothCreateFactories_WhilePredicatesStayQueries() {
        var compiled = Compile(("invariants.poly", Invariants));
        var ruleSet = FileOf(compiled, "Invariants", "RuleSet.cs");
        await Assert.That(ruleSet.Split("blocked by policy 'LinesOrdered'").Length - 1).IsEqualTo(1);
        await Assert.That(ruleSet).DoesNotContain("__CreateWithState");
        await Assert.That(ruleSet).Contains("blocked by policy 'ShaLength'");
        await Assert.That(ruleSet).Contains("blocked by policy 'FlagImpliesValue'");
        await Assert.That(ruleSet).Contains("blocked by policy 'Pair'");
        await Assert.That(ruleSet).Contains("public bool Available()");
        await Assert.That(ruleSet).DoesNotContain("blocked by policy 'Available'");

        const string probe = """
            using System;
            using Invariants;
            using Poly.Runtime;

            namespace Wave6Probe;
            public static class Probe
            {
                private sealed class Port : IStoragePort
                {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static string ExpectFailure<T>(DomainResult<T> result, string policy)
                {
                    if (result.IsSuccess)
                        return $"expected {policy} failure";
                    if (result.Error?.Kind != DomainFailureKind.Policy || result.Error.Guard != policy)
                        return $"wrong failure: kind={result.Error?.Kind} guard={result.Error?.Guard}";
                    return "";
                }

                public static string Run()
                {
                    var port = new Port();
                    var sha40 = new string('a', 40);
                    var sha41 = new string('a', 41);
                    var valid = RuleSet.Create(startLine: 1L, endLine: 2L, sha: sha40, db: port);
                    if (!valid.IsSuccess)
                        return "valid RuleSet rejected: " + valid.ErrorMessage;

                    var lineFailure = RuleSet.Create(startLine: 5L, endLine: 1L, sha: sha40, db: port);
                    var e1 = ExpectFailure(lineFailure, "LinesOrdered");
                    if (e1.Length > 0) return "lines: " + e1;

                    var shaFailure = RuleSet.Create(startLine: 1L, endLine: 2L, sha: sha41, db: port);
                    var e2 = ExpectFailure(shaFailure, "ShaLength");
                    if (e2.Length > 0) return "sha: " + e2;

                    var implicationFailure = RuleSet.Create(startLine: 1L, endLine: 2L, sha: sha40, flag: true, db: port);
                    var e3 = ExpectFailure(implicationFailure, "FlagImpliesValue");
                    if (e3.Length > 0) return "implication: " + e3;

                    var implicationOk = RuleSet.Create(startLine: 1L, endLine: 2L, sha: sha40, flag: true, value: "x", db: port);
                    if (!implicationOk.IsSuccess)
                        return "valid flag/value rejected: " + implicationOk.ErrorMessage;

                    var pairFailure = RuleSet.Create(startLine: 1L, endLine: 2L, sha: sha40, mode: Mode.Beta, db: port);
                    var e4 = ExpectFailure(pairFailure, "Pair");
                    if (e4.Length > 0) return "pair: " + e4;

                    var bundle = Bundle.Create(id: "b1", db: port);
                    if (!bundle.IsSuccess)
                        return "bundle create failed: " + bundle.ErrorMessage;
                    var goodItem = bundle.Value.AddItem(1L, 2L, sha40, db: port);
                    if (!goodItem.IsSuccess)
                        return "predicate wrongly blocked action create: " + goodItem.ErrorMessage;
                    var badItem = bundle.Value.AddItem(5L, 1L, sha40, db: port);
                    if (badItem.IsSuccess || badItem.Error?.Kind != DomainFailureKind.Policy
                        || badItem.Error.Guard != "LinesOrdered")
                        return $"action create policy failure wrong: {badItem.Error?.Kind}/{badItem.Error?.Guard}";
                    var badSha = bundle.Value.AddItem(1L, 2L, sha41, db: port);
                    if (badSha.IsSuccess || badSha.Error?.Kind != DomainFailureKind.Policy
                        || badSha.Error.Guard != "ShaLength")
                        return $"action create sha failure wrong: {badSha.Error?.Kind}/{badSha.Error?.Guard}";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(await RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["Invariants/Item.cs"]).Contains("blocked by policy 'LinesOrdered'");
        await Assert.That(files["Invariants/Item.cs"]).DoesNotContain("blocked by policy 'Available'");
    }

    [Test]
    public async Task UncreatableChild_WarnsOnlyWithoutCreatingAction_AndClearsWithCreateInAction() {
        var broken = Compile(("authoring.poly", UncreatableAuthoring));
        var warning = broken.Diagnostics.Single(diagnostic => diagnostic.Code == "DMSTR012");
        await Assert.That(warning.Severity).IsEqualTo(Severities.Warning);
        await Assert.That(warning.Message).Contains("Project");
        await Assert.That(warning.Message).Contains("Tenant");

        var fixedCompiled = Compile(("authoring.poly", CreatableAuthoring));
        await Assert.That(fixedCompiled.Diagnostics.Any(diagnostic => diagnostic.Code == "DMSTR012")).IsFalse();
    }

    [Test]
    public async Task ChildUniqueKey_IsEnforcedAtActionStateFactory_InMemoryAndSimulator() {
        var compiled = Compile(("shards.poly", Shards));
        var documentSource = FileOf(compiled, "Shards", "ShardDocument.cs");
        await Assert.That(documentSource).Contains("DomainResult<ShardDocument> CreateWithState(");
        await Assert.That(documentSource.Split("ExistsWithDocumentId(").Length - 1).IsEqualTo(3);
        await Assert.That(documentSource).DoesNotContain("ActionScope");

        const string probe = """
            using System;
            using Poly.Runtime;
            using Shards;

            namespace Wave6Probe;
            public static class Probe
            {
                private static string ExpectDuplicate<T>(DomainResult<T> result)
                {
                    if (result.IsSuccess)
                        return "duplicate child key accepted";
                    if (result.Error?.Kind != DomainFailureKind.Unique)
                        return $"wrong failure: kind={result.Error?.Kind} message={result.ErrorMessage}";
                    return "";
                }

                private sealed class ProbePort : IStoragePort
                {
                    private readonly System.Collections.Generic.HashSet<(string, string, string)> _taken = new();
                    public bool Exists(string entity, string property, string value)
                    {
                        // Mimic the database unique index: the first probe is free and the write
                        // stores the key; later probes for the same value collide.
                        return !_taken.Add((entity, property, value));
                    }
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                public static string Run()
                {
                    var port = new ProbePort();
                    var first = Shard.Create();
                    var second = Shard.Create();
                    if (!first.IsSuccess || !second.IsSuccess)
                        return $"shard create failed: {first.ErrorMessage}/{second.ErrorMessage}";
                    var created = first.Value.AddDocument("doc-global", port);
                    if (!created.IsSuccess)
                        return "first child create failed: " + created.ErrorMessage;
                    var duplicate = second.Value.AddDocument("doc-global", port);
                    var failure = ExpectDuplicate(duplicate);
                    if (failure.Length > 0)
                        return failure;
                    if (second.Value.Documents.Count != 0)
                        return "duplicate child stayed attached";
                    var sameParentDuplicate = first.Value.AddDocument("doc-global", port);
                    var sameParentFailure = ExpectDuplicate(sameParentDuplicate);
                    return sameParentFailure.Length == 0 ? "ok" : sameParentFailure;
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(await RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var firstShard = simulator.Create("shards", "Shard");
        var secondShard = simulator.Create("shards", "Shard");
        await Assert.That(firstShard.Succeeded).IsTrue();
        await Assert.That(secondShard.Succeeded).IsTrue();
        var args = new Dictionary<string, object?> { ["documentIdText"] = "doc-sim" };
        var createdStep = simulator.Invoke("shards", firstShard.InstanceId!, "AddDocument", args);
        await Assert.That(createdStep.Succeeded).IsTrue().Because(createdStep.Message ?? "");
        var duplicateStep = simulator.Invoke("shards", secondShard.InstanceId!, "AddDocument", args);
        await Assert.That(duplicateStep.Succeeded).IsFalse();
        await Assert.That(duplicateStep.Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Unique);
    }
}

/// <summary>
/// Wave 6B workspace contract-port/handler hardening (#1564 / Audit H2): cross-domain seams are
/// compile-time method parameters threaded through callers, never public mutable properties on
/// generated EF entities; unwired null ports/handlers still fail closed and roll back.
/// </summary>
public sealed class WorkspaceCodegenWave6ContractTests {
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
          entitlement: Entitlement optional
          DelegateUsage: action (quantity: Number) {
            invoke entitlement.CheckUsage(quantity: quantity)
          }
        }
        """;

    private const string Authoring = """
        domain Authoring

        public value AcceptedPayload {
          id: Text
        }

        public entity Proposal key(Id) {
          Id: Text
          Accepted: Boolean default(false)
          Open: stage {
            public action Accept (request: AcceptedPayload) {
              assign Accepted to true
              transition to Done
            }
          }
          Done: stage { }
        }

        Accepted: event AcceptedPayload on Proposal.Done
        """;

    private const string Realtime = """
        domain Realtime
        uses authoring

        DocumentFeed: entity {
          Id: Text
          Accepted: action (request: AcceptedPayload) { }
        }

        ObserveAccepted: bind Authoring Accepted to Accepted request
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
            files.Add(("Wave6Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static async Task<string> RunProbe(Assembly assembly, string typeName = "Wave6Probe.Probe") {
        var result = assembly.GetType(typeName)!.GetMethod("Run")!.Invoke(null, null);
        if (result is Task<string> pending)
            return await pending;
        return result as string ?? "";
    }

    [Test]
    public async Task EntitiesCarryNoPublicMutablePortOrHandlerProperties_AndParameterThreadedCallsFailClosed() {
        var compiled = Compile(
            ("billing.poly", Billing),
            ("mcp.poly", Mcp),
            ("authoring.poly", Authoring),
            ("realtime.poly", Realtime));
        const string probe = """
            using System;
            using System.Linq;
            using System.Reflection;
            using System.Threading;
            using System.Threading.Tasks;
            using Authoring;
            using Billing;
            using Mcp;
            using Poly.Generated.Billing;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            namespace Wave6Probe;
            public static class Probe
            {
                private sealed class Port : IStoragePort
                {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private sealed class Access : IBillingEntitlementAccess
                {
                    public Task<DomainResult> CheckUsageAsync(string Id, long quantity, CancellationToken ct = default) =>
                        Task.FromResult(DomainResult.Success());
                    public Task<DomainResult<string>> ReadIdAsync(string Id, CancellationToken ct = default) =>
                        Task.FromResult(DomainResult<string>.Success(Id));
                    public Task<DomainResult<long>> ReadLimitAsync(string Id, CancellationToken ct = default) =>
                        Task.FromResult(DomainResult<long>.Success(10));
                    public Task<DomainResult<long>> ReadUsedAsync(string Id, CancellationToken ct = default) =>
                        Task.FromResult(DomainResult<long>.Success(1));
                    public Task<DomainResult<bool>> CheckWithinLimitAsync(string Id, CancellationToken ct = default) =>
                        Task.FromResult(DomainResult<bool>.Success(true));
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static async Task<string> Run()
                {
                    var port = new Port();
                    var entities = typeof(Probe).Assembly.GetTypes()
                        .Where(type => type.IsClass && !type.IsAbstract && !type.Name.EndsWith("Actions", StringComparison.Ordinal)
                            && !type.Name.EndsWith("Queries", StringComparison.Ordinal) && !type.Name.EndsWith("Handlers", StringComparison.Ordinal)
                            && type.Namespace is "Authoring" or "Billing" or "Mcp" or "Realtime")
                        .ToList();
                    foreach (var type in entities) {
                        var mutable = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                            .Where(property => property.SetMethod is { IsPublic: true })
                            .Select(property => property.Name)
                            .ToList();
                        if (mutable.Count > 0)
                            return $"{type.Name} still has public mutable properties: {string.Join(",", mutable)}";
                    }
                    foreach (var dispatcher in typeof(Probe).Assembly.GetTypes()
                        .Where(type => type.Name.EndsWith("EventDispatcher", StringComparison.Ordinal))) {
                        if (dispatcher.GetMethod("AttachTo", BindingFlags.Public | BindingFlags.Instance) is not null)
                            return $"{dispatcher.Name} still has AttachTo";
                    }

                    var quota = Must(QuotaMeter.Create(id: "q1", entitlementId: "e1"));
                    var proposed = Must(Proposal.Create(id: "p1", db: port));
                    var unwiredEvent = proposed.Accept(new AcceptedPayload { Id = "p1" }, null);
                    if (unwiredEvent.IsSuccess || unwiredEvent.Error?.Kind != DomainFailureKind.MissingHandler)
                        return "unwired event handler did not fail closed";

                    _ = Must(Entitlement.Create(id: "e1", limit: 4, used: 1, db: port));
                    var allowed = await quota.DelegateUsageAsync(2, new Access());
                    if (!allowed.IsSuccess)
                        return $"threaded access interface failed: {allowed.ErrorMessage}";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(await RunProbe(assembly)).IsEqualTo("ok");
        var mcpHandlers = files["Mcp/McpHandlers.cs"];
        await Assert.That(mcpHandlers).Contains("private readonly IBillingEntitlementAccess _billingEntitlementAccess;");
        await Assert.That(mcpHandlers).Contains("public QuotaMeterActions(McpDbContext db, IBillingEntitlementAccess billingEntitlementAccess)");
        await Assert.That(mcpHandlers).Contains("ArgumentNullException.ThrowIfNull(billingEntitlementAccess);");
        await Assert.That(mcpHandlers).Contains("DelegateUsageAsync(");
        await Assert.That(mcpHandlers).Contains("entity.DelegateUsageAsync(quantity, _billingEntitlementAccess, ct)");
        var authoringHandlers = files["Authoring/AuthoringHandlers.cs"];
        await Assert.That(authoringHandlers).Contains("public ProposalActions(AuthoringDbContext db, IAcceptedHandler? acceptedHandler = null)");
        await Assert.That(authoringHandlers).Contains("public async Task<DomainResult> AcceptAsync(");
        await Assert.That(authoringHandlers).Contains("entity.Accept(request, _acceptedHandler)");
        await Assert.That(files["Mcp/QuotaMeter.cs"]).Contains("IBillingEntitlementAccess billingEntitlementAccess");
        await Assert.That(files["Mcp/QuotaMeter.cs"]).DoesNotContain("BillingEntitlementAccess { get; set; }");
        await Assert.That(files["Authoring/Proposal.cs"]).Contains("IAcceptedHandler? acceptedHandler");
        await Assert.That(files["Authoring/Proposal.cs"]).DoesNotContain("AcceptedHandler { get; set; }");
        await Assert.That(files["Host/WorkspaceIntegration.cs"]).DoesNotContain("AttachTo");
    }
}
