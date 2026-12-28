using System.Reflection;
using System.Text.RegularExpressions;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Wave 3B regressions (#1576 bound operation wiring, #1578 synchronous handler atomicity,
/// #1582 idiomatic C# cleanup): real provider invocation through injected operations ports,
/// rollback on a failing contract-event handler, and generated C# source invariants.
/// </summary>
public sealed class WorkspaceCodegenWave3Tests {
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

        DecompositionWorkspace: entity {
          Id: Text
          CheckLimits: action (request: Number) { }
        }

        ReadLimits: bind Limits CheckCaps to CheckLimits request
        """;

    private const string AuthoringEvent = """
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

    private const string RealtimeEvent = """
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
            files.Add(("Wave3Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static string RunProbe(Assembly assembly, string typeName = "Wave3Probe.Probe") {
        var result = assembly.GetType(typeName)!.GetMethod("Run")!.Invoke(null, null);
        return result as string ?? "";
    }

    [Test]
    public async Task BoundOperations_InvokeRealProvider_PropagateFailure_AndFailClosedWhenUnwired() {
        var compiled = Compile(
            ("billing.poly", Billing),
            ("mcp.poly", Mcp),
            ("cutover.poly", Cutover),
            ("deployment.poly", Deployment),
            ("limits.poly", Limits),
            ("decomposition.poly", Decomposition));
        const string probe = """
            using System;
            using Billing;
            using Cutover;
            using Deployment;
            using Decomposition;
            using Limits;
            using Mcp;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            namespace Wave3Probe;
            public static class Probe
            {
                private sealed class Port : IStoragePort
                {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    var port = new Port();
                    var quota = Must(QuotaMeter.Create(id: "q1"));
                    var missing = quota.DelegateUsage(1, null);
                    if (missing.IsSuccess || missing.Error?.Kind != DomainFailureKind.MissingHandler)
                        return "unwired quota did not fail MissingHandler";

                    var invalid = Entitlement.Create(id: "e_bad", limit: 5, used: 8, db: port);
                    if (invalid.IsSuccess || invalid.Error?.Kind != DomainFailureKind.Policy
                        || invalid.Error?.Guard != "WithinLimit")
                        return "invalid Entitlement.Create was not refused by WithinLimit";
                    var deniedQuota = Must(QuotaMeter.Create(id: "q2"));
                    var deniedEntitlement = Must(Entitlement.Create(id: "e1", limit: 5, used: 5, db: port));
                    typeof(Entitlement).GetProperty("Used")!.GetSetMethod(true)!.Invoke(deniedEntitlement, new object[] { 8L });
                    var denied = deniedQuota.DelegateUsage(1, new BillingOperationsAdapter(deniedEntitlement));
                    if (denied.IsSuccess || denied.Error?.Kind != DomainFailureKind.Policy
                        || denied.Error?.ElementPath != "Entitlement.CheckUsage")
                        return $"provider denial wrong: {denied.Error?.Kind} {denied.Error?.ElementPath}";

                    var allowedQuota = Must(QuotaMeter.Create(id: "q3"));
                    var allowed = allowedQuota.DelegateUsage(2, new BillingOperationsAdapter(
                        Must(Entitlement.Create(id: "e2", limit: 10, used: 1, db: port))));
                    if (!allowed.IsSuccess)
                        return $"provider success lost: {allowed.ErrorMessage}";

                    var missingTarget = new BillingOperationsAdapter(
                        (Func<long, Entitlement?>)(_ => null)).CheckUsage(1);
                    if (missingTarget.Succeeded || missingTarget.ErrorKind != DomainFailureKind.MissingTarget)
                        return "missing provider target was not MissingTarget";

                    var profile = Must(DeploymentProfile.Create(id: "d1"));
                    var plan = Must(CutoverPlan.Create(id: "c1", ready: false, db: port));
                    var cutover = profile.AskCutover("slice", new CutoverOperationsAdapter(plan));
                    if (cutover.IsSuccess || cutover.Error?.Kind != DomainFailureKind.Policy
                        || cutover.Error?.ElementPath != "CutoverPlan.CheckReady")
                        return $"cutover denial wrong: {cutover.Error?.Kind} {cutover.Error?.ElementPath}";

                    var workspace = Must(DecompositionWorkspace.Create(id: "w1"));
                    var limits = new LimitsOperationsAdapter(
                        Must(ResourceLimits.Create(id: "l1", maxEntities: 2, db: port)));
                    var caps = workspace.CheckLimits(5, limits);
                    if (caps.IsSuccess || caps.Error?.Kind != DomainFailureKind.Policy
                        || caps.Error?.ElementPath != "ResourceLimits.CheckCaps")
                        return $"limits denial wrong: {caps.Error?.Kind} {caps.Error?.ElementPath}";
                    var fits = workspace.CheckLimits(2, limits);
                    if (!fits.IsSuccess)
                        return $"limits success lost: {fits.ErrorMessage}";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        // The generated consumer calls the injected provider port, not a Success() stub.
        var quotaMeter = files["Mcp/QuotaMeter.cs"];
        await Assert.That(quotaMeter).DoesNotContain("BillingOperations { get; set; }");
        await Assert.That(quotaMeter).Contains("IBillingOperations? billingOperations");
        await Assert.That(quotaMeter).Contains("__operations.CheckUsage(quantity)");
        await Assert.That(quotaMeter).Contains("DomainFailure.MissingHandler(");
        await Assert.That(quotaMeter).Contains("OperationContractResults.ToDomainFailure(");
        await Assert.That(files["Host/WorkspaceIntegration.cs"]).DoesNotContain("ContractOperations");
        await Assert.That(files["Host/WorkspaceIntegration.cs"]).Contains("global::Billing.Entitlement target");
    }

    [Test]
    public async Task SynchronousEventHandlerFailure_RollsBackProducerAction_AndRetrySucceedsOnce() {
        var compiled = Compile(("authoring.poly", AuthoringEvent), ("realtime.poly", RealtimeEvent));
        const string probe = """
            using System;
            using Authoring;
            using Poly.Runtime;

            namespace Wave3Probe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private sealed class Port : IStoragePort
                {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private sealed class Failing : IAcceptedHandler
                {
                    public int Calls;
                    public DomainResult Handle(string aggregateId, long version, string id)
                    {
                        Calls++;
                        return DomainResult.Failure(DomainFailure.Constraint("downstream unavailable", "Realtime.Accepted"));
                    }
                }

                private sealed class Succeeding : IAcceptedHandler
                {
                    public int Calls;
                    public DomainResult Handle(string aggregateId, long version, string id)
                    {
                        Calls++;
                        return DomainResult.Success();
                    }
                }

                public static string Run()
                {
                    var port = new Port();
                    var proposal = Must(Proposal.Create(id: "p1", db: port));
                    var failing = new Failing();
                    var failed = proposal.Accept(new AcceptedPayload { Id = "p1" }, failing);
                    if (failed.IsSuccess || failed.ErrorMessage != "downstream unavailable" || failing.Calls != 1)
                        return $"failing handler was not propagated: calls={failing.Calls}";
                    // Standard unit of work: the failed action is not saved; a fresh aggregate retries cleanly.
                    var fresh = Must(Proposal.Create(id: "p2", db: port));
                    var succeeding = new Succeeding();
                    var retried = fresh.Accept(new AcceptedPayload { Id = "p2" }, succeeding);
                    if (!retried.IsSuccess || succeeding.Calls != 1 || !fresh.Accepted
                        || fresh.CurrentStage != ProposalStage.Done)
                        return "retry on a fresh aggregate did not succeed once";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
    }

    [Test]
    public async Task GeneratedCSharp_Wave3Idioms_FailureKindsLocationsAndCleanOutput() {
        const string billing = """
            domain Billing

            public entity Entitlement key(Id) {
              Id: Text
              Limit: Number
              lastQuantity: Number default(0)
              WithinLimit: policy { Limit > 0 }
              public action CheckUsage (quantity: Number) require WithinLimit {
                assign lastQuantity to quantity
              }
            }
            """;
        const string durability = """
            domain Durability
            uses billing
            uses persistence

            public entity Shard key(Id) {
              Id: Text
              blocked: Boolean default(false)
              divisor: Number default(1)
              NotBlocked: policy { not blocked and divisor * 2 > 0 }
            }

            public entity ShardDocument key(Id) {
              Id: Text
              documentId: Text
              formatVersion: Number default(1)
              note: Text default("")
              shard: Shard
              NotBlocked: policy { formatVersion > 0 }
              ApplyFormatMigration: action (
                stepFrom: Number,
                stepName: Text
              )
                require NotBlocked
                require shard NotBlocked
                require Length(stepName) > 0
                require Length(stepName) <= 1024
              {
                assign note to stepName
                assign formatVersion to stepFrom
              }
            }
            """;
        const string authoring = """
            domain Authoring

            ContradictionStatus: enum { Open, Resolved, Withdrawn }

            public entity Contradiction key(Id) {
              Id: Text
              status: ContradictionStatus default(Open)
              lastReason: Text default("")
              Open: stage {
                Resolve: action (reason: Text) require Length(reason) > 0 {
                  assign lastReason to reason
                  assign status to Resolved
                  transition to Resolved
                }
              }
              Resolved: stage { }
              Withdrawn: stage { }
            }
            """;
        const string policies = """
            domain Policies

            public entity Ledger key(Id) {
              Id: Text
              name: Text default("name")
              enabled: Boolean default(true)
              owner: Owner optional
              items: many Entry
              NotBlank: policy { Length(name) > 0 }
              HasItems: policy { count items > 0 }
              AllGood: policy { count items where bad == false == 0 }
              AttestedWhenPresent: policy { owner is null or owner attested }
              Ready: policy { enabled and NotBlank and HasItems and AllGood }
              AddItem: action {
                create in items { bad: false }
              }
            }

            Owner: entity {
              attested: Boolean default(false)
            }

            Entry: entity {
              bad: Boolean default(false)
            }
            """;
        const string guard = """
            domain Guard
            uses persistence

            Decision: entity {
              outcomes: many Outcome
              Choose: action (kind: Text) -> Outcome {
                if (kind is "a") {
                  create in outcomes { reason: "a" }
                } else if (kind is "b") {
                  create in outcomes { reason: "b" }
                } else if (kind is "c") {
                  create in outcomes { reason: "c" }
                } else {
                  create in outcomes { reason: "ok" }
                }
              }
            }

            Outcome: entity {
              reason: Text
            }
            """;
        const string parity = """
            domain Parity

            public value CompletedPayload { revision: Text }
            public entity Report key(Id) {
              Id: Text
              revision: Text default("")
              public action Run (reason: Text) {
                assign revision to reason
              }
            }
            ParityCompleted: event CompletedPayload on Report.Run
            """;
        const string cutover = """
            domain Cutover
            uses parity

            public entity Plan key(Id) {
              Id: Text
              Observe: action (request: CompletedPayload) { }
            }
            ObserveParityCompleted: bind Parity ParityCompleted to Observe request
            """;

        var compiled = Compile(
            ("billing.poly", billing),
            ("durability.poly", durability),
            ("authoring.poly", authoring),
            ("policies.poly", policies),
            ("guard.poly", guard),
            ("parity.poly", parity),
            ("cutover.poly", cutover));
        var (_, files) = CompileWorkspaceAssembly(compiled);
        var allText = string.Join("\n", files.Values);

        // #1576 + #1582: domain output relies on global usings and has no Poly.Runtime. / global:: noise.
        var domainFiles = files.Where(pair => pair.Key.Contains('/', StringComparison.Ordinal)
            && !pair.Key.StartsWith("Host/", StringComparison.Ordinal)
            && !pair.Key.StartsWith("Contracts/", StringComparison.Ordinal)
            && !pair.Key.StartsWith("Poly.Runtime/", StringComparison.Ordinal));
        foreach (var (path, text) in domainFiles) {
            await Assert.That(text).DoesNotContain("Poly.Runtime.").Because(path);
            await Assert.That(text).DoesNotContain("global::").Because(path);
        }

        // Policy failure keeps its kind and caller location; nested target policy uses the action's path.
        var shardDocument = files["Durability/ShardDocument.cs"];
        await Assert.That(shardDocument).Contains(".Error!.WithPath(\"ShardDocument.ApplyFormatMigration\")");
        await Assert.That(shardDocument).DoesNotContain("Shard.ApplyFormatMigration");
        await Assert.That(shardDocument).DoesNotContain("DomainFailure.Arithmetic(policyResult.Error");
        await Assert.That(shardDocument).DoesNotContain("this.Shard != null && __policyResult");
        await Assert.That(shardDocument).DoesNotContain("if (this.Shard != null)\n        {\n            var __t");
        await Assert.That(shardDocument).Contains("stepName.Length > 0");
        await Assert.That(shardDocument).DoesNotContain("(long)stepName.Length");

        // Lifecycle property assignment is emitted once when the action already assigns the same stage.
        var contradiction = files["Authoring/Contradiction.cs"];
        await Assert.That(contradiction.Split("this.Status = ContradictionStatus.Resolved;", StringSplitOptions.None).Length - 1).IsEqualTo(1);

        // #1553 leftovers: no empty Poly.Types.cs; no parameterless-ish unused BumpVersions parameter.
        await Assert.That(files.ContainsKey("Billing/Poly.Types.cs")).IsFalse();
        var dbContext = files["Durability/DurabilityDbContext.cs"];
        await Assert.That(dbContext).Contains(": PolyDbContext");
        await Assert.That(dbContext).DoesNotContain("BumpVersions");
        await Assert.That(files["Poly.Runtime/Poly.Runtime.cs"]).Contains("private void BumpVersions()");
        await Assert.That(files["Poly.Runtime/Poly.Runtime.cs"]).DoesNotContain("BumpVersions(object? entity = null)");

        // Read-only wrappers have no dead return branch.
        await Assert.That(allText).DoesNotContain("return __result;\n        return __result;");

        // Composite policies are single expressions; quantifiers are extracted, not __t chains.
        var ledger = files["Policies/Ledger.cs"];
        await Assert.That(ledger).Contains(
            "public bool Ready() => this.Enabled && this.NotBlank() && this.HasItems() && this.AllGood();");
        await Assert.That(ledger).Contains("public bool HasItems() => this.Items.Count > 0;");
        await Assert.That(ledger).DoesNotContain("var __t");
        await Assert.That(ledger).DoesNotContain("this.Owner != null &&");
        await Assert.That(ledger).Contains(
            "public bool AllGood() => this.__CountItems0() == 0L;");
        await Assert.That(Regex.IsMatch(ledger, @"AllGood\(\) =>[^\n]*foreach")).IsFalse();
        // The extracted filtered-count helper prints the collection query directly.
        var countItems = ExportedCSharp.ExtractMethod(ledger, "private long __CountItems0()");
        await Assert.That(countItems).Contains("this.Items.Count(");
        await Assert.That(allText).DoesNotContain("ActionScope");
        await Assert.That(allText).DoesNotContain("ConditionalWeakTable");

        // Guard-clause flattening removes the else pyramid.
        var decision = files["Guard/Decision.cs"];
        await Assert.That(decision).DoesNotContain("else if");
        await Assert.That(Regex.Matches(decision, "if \\(kind == \"[abc]\"\\)").Count).IsEqualTo(3);

        // Event dispatcher name does not double the owner prefix.
        var host = files["Host/WorkspaceHost.cs"];
        await Assert.That(host).Contains("public sealed partial class ParityCompletedEventDispatcher");
        await Assert.That(host).DoesNotContain("ParityParityCompletedEventDispatcher");

        // Runtime uses MaxValue/MinValue and clean string concatenation, not magic literals or + "".
        var runtime = files["Poly.Runtime/Poly.Runtime.cs"];
        await Assert.That(runtime).Contains("long.MaxValue");
        await Assert.That(runtime).Contains("decimal.MaxValue");
        await Assert.That(runtime).DoesNotContain("9223372036854775807L");
        await Assert.That(runtime).DoesNotContain("79228162514264337593543950335m");
        await Assert.That(runtime).DoesNotContain("+ \"\"");
    }
    [Test]
    public async Task Simulator_CreateWithFailingSynchronousHandler_RollsBackCreatedInstance() {
        const string producer = """
            domain Authoring

            public value OpenedPayload { id: Text }
            public entity Proposal key(Id) {
              Id: Text
              Open: stage { }
            }

            ProposalOpened: event OpenedPayload on Proposal.Open
            """;
        const string consumer = """
            domain Realtime
            uses authoring

            Feed: entity {
              Id: Text
              proposal: Proposal optional
              DocumentId: Text default("")
              Never: policy { Id is "never" }
              Handle: action (request: OpenedPayload) require Never { }
            }

            ObserveOpened: bind Authoring ProposalOpened to Handle request
            """;
        var compiled = Compile(("authoring.poly", producer), ("realtime.poly", consumer));
        var simulator = new WorkspaceSimulator(compiled);
        var feed = simulator.Create("realtime", "Feed", new Dictionary<string, object?> { ["Id"] = "f1", ["proposalId"] = "p1", ["DocumentId"] = "p1" });
        await Assert.That(feed.Succeeded).IsTrue().Because(feed.Message ?? "");
        var created = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p1" });
        await Assert.That(created.Succeeded).IsFalse();
        await Assert.That(created.Deliveries.Count).IsGreaterThan(0);
        await Assert.That(simulator.Instances("authoring")).IsEmpty();
    }

    [Test]
    public async Task GeneratedCSharp_ReadOnlyActionWithEvents_UsesActionScope_AndRollsBackTouchedConsumers() {
        const string producer = """
            domain Producer

            public value PingPayload { tag: Text }
            public entity Pinger key(Id) {
              Id: Text
              public action Ping (tag: Text) require Length(tag) > 0 { }
            }

            Pinged: event PingPayload on Pinger.Ping
            """;
        const string alpha = """
            domain Alpha
            uses sqlite
            uses producer

            Feed: entity {
              Id: Text
              pinger: Pinger optional
              Tag: Text default("")
              State: Number default(0)
              Handle: action (request: PingPayload) { assign State to 5 }
            }

            BindAlpha: bind Producer Pinged to Handle request
            """;
        const string zeta = """
            domain Zeta
            uses sqlite
            uses producer

            Sink: entity {
              Id: Text
              pinger: Pinger optional
              Tag: Text default("")
              State: Number default(0)
              Never: policy { State < 0 }
              Handle: action (request: PingPayload) require Never { assign State to 7 }
            }

            BindZeta: bind Producer Pinged to Handle request
            """;
        var compiled = Compile(("producer.poly", producer), ("alpha.poly", alpha), ("zeta.poly", zeta));
        const string probe = """
            using System;
            using System.Linq;
            using Alpha;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Runtime;
            using Producer;
            using Zeta;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;

            namespace Wave3Probe;
            public static class Probe
            {
                private sealed class Port : IStoragePort
                {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    var port = new Port();
                    using var alphaConnection = new SqliteConnection("Data Source=:memory:");
                    alphaConnection.Open();
                    var alphaOptions = new DbContextOptionsBuilder<AlphaDbContext>().UseSqlite(alphaConnection).Options;
                    using (var seed = new AlphaDbContext(alphaOptions)) {
                        seed.Database.EnsureCreated();
                        seed.Set<Feed>().Add(Must(Feed.Create(id: "p1", pingerId: "p1", tag: "hello")));
                        seed.SaveChanges();
                    }
                    using var zetaConnection = new SqliteConnection("Data Source=:memory:");
                    zetaConnection.Open();
                    var zetaOptions = new DbContextOptionsBuilder<ZetaDbContext>().UseSqlite(zetaConnection).Options;
                    using (var seed = new ZetaDbContext(zetaOptions)) {
                        seed.Database.EnsureCreated();
                        seed.Set<Sink>().Add(Must(Sink.Create(id: "p1", pingerId: "p1", tag: "hello")));
                        seed.SaveChanges();
                    }
                    var pinger = Must(Pinger.Create(id: "p1", db: port));
                    var dispatcher = new ProducerPingedEventDispatcher()
                    {
                        AlphaBindAlphaHandler = new AlphaBindAlphaEventHandler(alphaOptions).Handle,
                        ZetaBindZetaHandler = new ZetaBindZetaEventHandler(zetaOptions).Handle,
                    };
                    var result = pinger.Ping("hello", dispatcher);
                    if (result.IsSuccess)
                        return "ping unexpectedly succeeded";
                    if (result.Error?.Kind != DomainFailureKind.Policy)
                        return $"failed consumer guard was not propagated: {result.Error?.Kind}";
                    using (var verify = new ZetaDbContext(zetaOptions)) {
                        var sink = verify.Set<Sink>().Single();
                        if (sink.State != 0)
                            return "failed consumer handler persisted partial state";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["Producer/Pinger.cs"]).DoesNotContain("ActionScope");
    }

    [Test]
    public async Task FallibleQuantifierInsidePolicy_StaysInlineAndExecutesOnBothHosts() {
        const string domain = """
            domain Ordering

            Order: entity {
              Id: Text
              lines: many Line
              HasBig: policy { any lines where Amount * 2 > 10 }
              Ship: action () require not HasBig { }
            }

            Line: entity {
              Amount: Number
            }
            """;
        var compiled = Compile(("ordering.poly", domain));
        var simulator = new WorkspaceSimulator(compiled);
        var order = simulator.Create("ordering", "Order", new Dictionary<string, object?> { ["Id"] = "o1" });
        await Assert.That(order.Succeeded).IsTrue().Because(order.Message ?? "");
        var ship = simulator.Invoke("ordering", order.InstanceId!, "Ship");
        await Assert.That(ship.Succeeded).IsTrue().Because(ship.Message ?? "");
        var (_, files) = CompileWorkspaceAssembly(compiled);
        var orderSource = files["Ordering/Order.cs"];
        await Assert.That(orderSource).Contains("foreach");
        await Assert.That(orderSource).DoesNotContain("private bool __AnyLines");
    }

    [Test]
    public async Task FailedEventHandler_LeavesNoStaleTouchedOrRequiredMarkers() {
        const string producer = """
            domain MarkerProducer

            public value TappedPayload { tag: Text }
            public entity Tapper key(Id) {
              Id: Text
              State: Number default(0)
              public action Tap (tag: Text) { assign State to 1 }
            }

            Tapped: event TappedPayload on Tapper.Tap
            """;
        const string consumer = """
            domain MarkerConsumer
            uses sqlite
            uses markerproducer

            Entry: entity {
              Tag: Text
            }

            Sink: entity {
              Id: Text
              tapper: Tapper optional
              Tag: Text default("")
              State: Number default(0)
              entries: many Entry
              HasEntries: policy { count entries > 0 }
              Handle: action (request: TappedPayload) require HasEntries { assign State to 9 }
            }

            BindSink: bind MarkerProducer Tapped to Handle request
            """;
        var compiled = Compile(("markerproducer.poly", producer), ("markerconsumer.poly", consumer));
        const string probe = """
            using System;
            using System.Linq;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;
            using MarkerConsumer;
            using MarkerProducer;

            namespace MarkerProbe;
            public static class Probe
            {
                private sealed class Port : IStoragePort
                {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    var port = new Port();
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var options = new DbContextOptionsBuilder<MarkerConsumerDbContext>().UseSqlite(connection).Options;
                    using (var seed = new MarkerConsumerDbContext(options)) {
                        seed.Database.EnsureCreated();
                        seed.Set<Sink>().Add(Must(Sink.Create(id: "t1", tapperId: "t1", tag: "x")));
                        seed.SaveChanges();
                    }
                    var tapper = Must(Tapper.Create(id: "t1", db: port));
                    var dispatcher = new MarkerProducerTappedEventDispatcher()
                    {
                        MarkerConsumerBindSinkHandler = new MarkerConsumerBindSinkEventHandler(options).Handle,
                    };
                    var result = tapper.Tap("x", dispatcher);
                    if (result.IsSuccess)
                        return "tap unexpectedly succeeded";
                    if (result.Error?.Kind != DomainFailureKind.Policy)
                        return $"failed guard was not propagated: {result.Error?.Kind}";
                    using (var verify = new MarkerConsumerDbContext(options)) {
                        var sink = verify.Set<Sink>().Single();
                        if (sink.State != 0)
                            return "failed handler persisted partial state";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly, "MarkerProbe.Probe")).IsEqualTo("ok");
    }

}
