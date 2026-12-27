using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1647: generated Host event bridges route by aggregateId to the consumer's generated
/// <c>*Actions</c> persistence handler and commit through its unit of work, instead of mutating a
/// fixed consumer entity in memory.
/// </summary>
public sealed class GeneratedHostEventBridgeTests {
    private const string Producer = """
        domain Producer
        uses sqlite

        public value DraftRecordedPayload {
          reason: Text
        }

        public entity DecompositionRun key(Id) {
          Id: Text
          published: Boolean default(false)
          public action PublishDraft (reason: Text) require not published {
            assign published to true
          }
          public action RejectDraft (reason: Text) require not published {
            assign published to true
          }
        }

        DraftRecorded: event DraftRecordedPayload on DecompositionRun.PublishDraft
        DraftRejected: event DraftRecordedPayload on DecompositionRun.RejectDraft
        """;

    private const string Consumer = """
        domain Consumer
        uses sqlite
        uses producer

        ProjectionResult: entity key(Id) {
          Id: Text
          draftRecorded: Boolean default(false)
          Rejectable: policy { draftRecorded }
          OnDraftRecorded: action (request: DraftRecordedPayload) {
            assign draftRecorded to true
          }
          OnDraftRejected: action (request: DraftRecordedPayload) require Rejectable {
            assign draftRecorded to true
          }
        }

        ObserveDraftRecorded: bind Producer DraftRecorded to OnDraftRecorded request
        ObserveDraftRejected: bind Producer DraftRejected to OnDraftRejected request
        """;

    private static WorkspaceCompileResult Compile() =>
        Compile(("producer.poly", Producer), ("consumer.poly", Consumer));

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);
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
            files.Add(("EventBridgeProbe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static string RunProbe(Assembly assembly, string typeName = "EventBridgeProbe.Probe") {
        var result = assembly.GetType(typeName)!.GetMethod("Run")!.Invoke(null, null);
        return result as string ?? "";
    }

    [Test]
    public async Task HostEventBridge_EmitsConsumerActionsPersistence_AndDeclaredKeyRouting() {
        var compiled = Compile();
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        var contracts = plan.Files.Single(file => file.RelativePath == "Contracts/Contracts.cs").Text;
        var handlers = CompileWorkspaceAssembly(compiled).Files.Single(file => file.Key == "Consumer/ConsumerHandlers.cs").Value;

        await Assert.That(integration).DoesNotContain("private readonly global::Consumer.ProjectionResult _target");
        await Assert.That(integration).Contains(
            "public ConsumerObserveDraftRecordedEventHandler(Func<global::Consumer.ConsumerDbContext> dbContextFactory)");
        await Assert.That(integration).Contains(
            "public ConsumerObserveDraftRecordedEventHandler(global::Microsoft.EntityFrameworkCore.DbContextOptions<global::Consumer.ConsumerDbContext> options)");
        await Assert.That(integration).Contains("using var db = _dbContextFactory();");
        await Assert.That(integration).Contains("new global::Consumer.ProjectionResultActions(db)");
        await Assert.That(integration).Contains(
            "actions.__EventOnDraftRecordedAsync(envelope.AggregateId, envelope.Payload, global::System.Threading.CancellationToken.None)");
        await Assert.That(contracts).Contains("string AggregateId = \"\"");
        await Assert.That(handlers).Contains("public sealed class ProjectionResultActions");
        await Assert.That(handlers).Contains("public async Task<DomainResult> OnDraftRecordedAsync(string id, DraftRecordedPayload request, CancellationToken ct = default)");
    }

    [Test]
    public async Task HostEventBridge_PersistsConsumer_ByAggregateId_ReloadsAndFailsClosed_SimulatorParity() {
        var compiled = Compile();
        const string probe = """
            using System;
            using System.Linq;
            using Consumer;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;
            using Producer;

            namespace EventBridgeProbe;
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
                    using var producerConnection = new SqliteConnection("Data Source=:memory:");
                    producerConnection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(producerConnection).Options;
                    using var consumerConnection = new SqliteConnection("Data Source=:memory:");
                    consumerConnection.Open();
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(consumerConnection).Options;

                    using (var seed = new ProducerDbContext(producerOptions))
                    {
                        seed.Database.EnsureCreated();
                        foreach (var id in new[] { "p1", "p2", "p3", "p4" })
                            seed.Set<DecompositionRun>().Add(Must(DecompositionRun.Create(id, seed)));
                        seed.SaveChanges();
                    }
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        seed.Database.EnsureCreated();
                        foreach (var id in new[] { "p1", "p2", "p4" })
                            seed.Set<ProjectionResult>().Add(Must(ProjectionResult.Create(id, seed)));
                        seed.SaveChanges();
                    }

                    var dispatcher = new ProducerDraftRecordedEventDispatcher
                    {
                        ConsumerObserveDraftRecordedHandler = new ConsumerObserveDraftRecordedEventHandler(consumerOptions).Handle,
                    };
                    foreach (var id in new[] { "p1", "p2" })
                    {
                        using var producerDb = new ProducerDbContext(producerOptions);
                        var run = producerDb.Set<DecompositionRun>().Single(entity => entity.Id == id);
                        var published = run.PublishDraft("draft", dispatcher);
                        if (!published.IsSuccess)
                            return $"publish {id} failed: {published.ErrorMessage}";
                        producerDb.SaveChanges();
                        // The consumer write is committed synchronously on its own DbContext before the producer saves.
                        using var consumerDb = new ConsumerDbContext(consumerOptions);
                        if (!consumerDb.Set<ProjectionResult>().Single(entity => entity.Id == id).DraftRecorded)
                            return $"consumer {id} was not persisted";
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var results = verify.Set<ProjectionResult>().OrderBy(entity => entity.Id).ToList();
                        if (results.Count != 3)
                            return "unexpected consumer rows";
                        if (!results.Single(entity => entity.Id == "p1").DraftRecorded
                            || !results.Single(entity => entity.Id == "p2").DraftRecorded
                            || results.Single(entity => entity.Id == "p4").DraftRecorded)
                            return "aggregate routing or persistence wrong";
                    }
                    using (var verifyProducer = new ProducerDbContext(producerOptions))
                    {
                        if (!verifyProducer.Set<DecompositionRun>().Single(entity => entity.Id == "p1").Published
                            || !verifyProducer.Set<DecompositionRun>().Single(entity => entity.Id == "p2").Published)
                            return "producer state was not persisted";
                    }

                    // Missing consumer aggregate fails closed with MissingTarget and leaves the producer unchanged.
                    using (var producerDb = new ProducerDbContext(producerOptions))
                    {
                        var run = producerDb.Set<DecompositionRun>().Single(entity => entity.Id == "p3");
                        var missing = run.PublishDraft("draft", dispatcher);
                        if (missing.IsSuccess || missing.Error?.Kind != DomainFailureKind.MissingTarget)
                            return $"missing consumer did not fail MissingTarget: {missing.Error?.Kind}";
                    }
                    using (var verifyProducer = new ProducerDbContext(producerOptions))
                    {
                        if (verifyProducer.Set<DecompositionRun>().Single(entity => entity.Id == "p3").Published)
                            return "failed dispatch persisted producer state";
                    }

                    // A failing consumer action fails closed with its domain failure and persists nothing.
                    var rejectedDispatcher = new ProducerDraftRejectedEventDispatcher
                    {
                        ConsumerObserveDraftRejectedHandler = new ConsumerObserveDraftRejectedEventHandler(consumerOptions).Handle,
                    };
                    using (var producerDb = new ProducerDbContext(producerOptions))
                    {
                        var run = producerDb.Set<DecompositionRun>().Single(entity => entity.Id == "p4");
                        var rejected = run.RejectDraft("reject", rejectedDispatcher);
                        if (rejected.IsSuccess || rejected.Error?.Kind != DomainFailureKind.Policy)
                            return $"failing consumer did not propagate Policy: {rejected.Error?.Kind}";
                    }
                    using (var verifyConsumer = new ConsumerDbContext(consumerOptions))
                    {
                        if (verifyConsumer.Set<ProjectionResult>().Single(entity => entity.Id == "p4").DraftRecorded)
                            return "failing consumer persisted partial state";
                    }
                    using (var verifyProducer = new ProducerDbContext(producerOptions))
                    {
                        if (verifyProducer.Set<DecompositionRun>().Single(entity => entity.Id == "p4").Published)
                            return "failing consumer persisted producer state";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        // Simulator parity: the handler declares no receiver filter, so it applies to every
        // ProjectionResult instance rather than the producer aggregate id, and zero instances is a no-op.
        var simulator = new WorkspaceSimulator(compiled);
        var p1 = simulator.Create("producer", "DecompositionRun", new Dictionary<string, object?> { ["Id"] = "p1" });
        var p2 = simulator.Create("producer", "DecompositionRun", new Dictionary<string, object?> { ["Id"] = "p2" });
        var c1 = simulator.Create("consumer", "ProjectionResult", new Dictionary<string, object?> { ["Id"] = "p1" });
        var c2 = simulator.Create("consumer", "ProjectionResult", new Dictionary<string, object?> { ["Id"] = "p2" });
        await Assert.That(p1.Succeeded && p2.Succeeded && c1.Succeeded && c2.Succeeded).IsTrue();

        var publishP1 = simulator.Invoke("producer", p1.InstanceId!, "PublishDraft", new Dictionary<string, object?> { ["reason"] = "draft" });
        await Assert.That(publishP1.Succeeded).IsTrue().Because(publishP1.Message ?? "");
        await Assert.That(publishP1.Deliveries.Count).IsEqualTo(2);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", c1.InstanceId!)!.Properties["draftRecorded"])).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", c2.InstanceId!)!.Properties["draftRecorded"])).IsTrue();

        var publishP2 = simulator.Invoke("producer", p2.InstanceId!, "PublishDraft", new Dictionary<string, object?> { ["reason"] = "draft" });
        await Assert.That(publishP2.Succeeded).IsTrue().Because(publishP2.Message ?? "");
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", c2.InstanceId!)!.Properties["draftRecorded"])).IsTrue();

        simulator.Reset();
        var empty = simulator.Create("producer", "DecompositionRun", new Dictionary<string, object?> { ["Id"] = "p3" });
        await Assert.That(empty.Succeeded).IsTrue();
        var publishP3 = simulator.Invoke("producer", empty.InstanceId!, "PublishDraft", new Dictionary<string, object?> { ["reason"] = "draft" });
        await Assert.That(publishP3.Succeeded).IsTrue().Because(publishP3.Message ?? "");
        await Assert.That(publishP3.Deliveries.Count).IsEqualTo(1);
        await Assert.That(publishP3.Deliveries.Single().Succeeded).IsTrue();
        await Assert.That(publishP3.Deliveries.Single().InstanceId).IsNull();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", empty.InstanceId!)!.Properties["published"])).IsTrue();
    }
    private const string ChainAlpha = """
        domain Alpha
        uses sqlite
        public value APayload { reason: Text }
        public entity Run key(Id) {
          Id: Text
          Done: Boolean default(false)
          public action Finish (reason: Text) { assign Done to true }
        }
        AFinished: event APayload on Run.Finish
        """;

    private const string ChainBeta = """
        domain Beta
        uses sqlite
        uses alpha
        public value BPayload { Id: Text }
        public entity Mid key(Id) {
          Id: Text
          Waiting: stage {
            OnA: action (request: APayload) { transition to Observed }
          }
          Observed: stage { }
        }
        MidSeen: event BPayload on Mid.Observed
        ObserveA: bind Alpha AFinished to OnA request
        """;

    private const string ChainGamma = """
        domain Gamma
        uses sqlite
        uses beta
        Leaf: entity key(Id) {
          Id: Text
          Hit: Boolean default(false)
          OnB: action (request: BPayload) { assign Hit to true }
        }
        ObserveB: bind Beta MidSeen to OnB request
        """;

    private static readonly string[] ChainDocs = ["alpha.poly", "beta.poly", "gamma.poly"];

    private static WorkspaceCompileResult CompileChain() =>
        Compile((ChainDocs[0], ChainAlpha), (ChainDocs[1], ChainBeta), (ChainDocs[2], ChainGamma));

    private const string PortProvider = """
        domain Provider
        uses sqlite
        public value Signal { Id: Text }
        public entity Account key(Id) {
          Id: Text
          public action Publish (request: Signal) { }
          public action CheckUsage (quantity: Number) { }
        }
        SignalPublished: event Signal on Account.Publish
        """;

    private const string PortConsumer = """
        domain Consumer
        uses sqlite
        uses provider
        Item: entity key(Id) {
          Id: Text
          Done: Boolean default(false)
          OnP: action (request: Signal) {
            assign Done to true
            invoke Check(quantity: 1)
          }
          Check: action (quantity: Number) { }
        }
        Observe: bind Provider SignalPublished to OnP request
        CallUsage: bind Provider CheckUsage to Check quantity
        """;

    private const string BadIdProducer = """
        domain Producer
        uses sqlite
        public value P { reason: Text }
        public entity Run key(Id) {
          Id: Text
          Done: Boolean default(false)
          public action Finish (reason: Text) { assign Done to true }
        }
        PFinished: event P on Run.Finish
        """;

    private const string BadIdConsumer = """
        domain Consumer
        uses sqlite
        uses producer
        Item: entity {
          done: Boolean default(false)
          OnP: action (request: P) { assign done to true }
        }
        Observe: bind Producer PFinished to OnP request
        """;


    private const string BadGuidConsumer = """
        domain Consumer
        uses sqlite
        uses producer
        Item: entity key(Id) {
          Id: Uuid
          done: Boolean default(false)
          OnP: action (request: P) { assign done to true }
        }
        Observe: bind Producer PFinished to OnP request
        """;

    [Test]
    public async Task HostEventBridge_ChainedEvents_SupplyConsumerDependencies_AndFailClosedWhenMissing() {
        var compiled = CompileChain();
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains(
            "Func<global::Beta.BetaDbContext, global::Beta.MidActions> actionsFactory");
        await Assert.That(integration).Contains("var actions = _actionsFactory(db);");

        const string probe = """
            using System;
            using System.Linq;
            using System.Threading;
            using Alpha;
            using Beta;
            using Gamma;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Beta;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            namespace EventBridgeProbe;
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
                    using var betaConnection = new SqliteConnection("Data Source=:memory:");
                    betaConnection.Open();
                    var betaOptions = new DbContextOptionsBuilder<BetaDbContext>().UseSqlite(betaConnection).Options;
                    using var gammaConnection = new SqliteConnection("Data Source=:memory:");
                    gammaConnection.Open();
                    var gammaOptions = new DbContextOptionsBuilder<GammaDbContext>().UseSqlite(gammaConnection).Options;

                    using (var seed = new AlphaDbContext(alphaOptions))
                    {
                        seed.Database.EnsureCreated();
                        foreach (var id in new[] { "r1", "r2" })
                            seed.Set<global::Alpha.Run>().Add(Must(global::Alpha.Run.Create(id, seed)));
                        seed.SaveChanges();
                    }
                    using (var seed = new BetaDbContext(betaOptions))
                    {
                        seed.Database.EnsureCreated();
                        foreach (var id in new[] { "r1", "r2" })
                            seed.Set<Mid>().Add(Must(Mid.Create(id, seed)));
                        seed.SaveChanges();
                    }
                    using (var seed = new GammaDbContext(gammaOptions))
                    {
                        seed.Database.EnsureCreated();
                        foreach (var id in new[] { "r1", "r2" })
                            seed.Set<Leaf>().Add(Must(Leaf.Create(id, seed)));
                        seed.SaveChanges();
                    }

                    var gammaBridge = new GammaObserveBEventHandler(gammaOptions);
                    var betaDispatcher = new BetaMidSeenEventDispatcher
                    {
                        GammaObserveBHandler = gammaBridge.Handle,
                    };
                    var betaBridge = new BetaObserveAEventHandler(
                        betaOptions,
                        db => new MidActions(db, betaDispatcher));
                    var dispatcher = new AlphaAFinishedEventDispatcher
                    {
                        BetaObserveAHandler = betaBridge.Handle,
                    };
                    using (var alphaDb = new AlphaDbContext(alphaOptions))
                    {
                        var actions = new RunActions(alphaDb, dispatcher);
                        var finished = actions.FinishAsync("r1", "done", CancellationToken.None).GetAwaiter().GetResult();
                        if (!finished.IsSuccess)
                            return "chained finish failed: " + finished.ErrorMessage;
                    }
                    using (var alphaDb = new AlphaDbContext(alphaOptions))
                    {
                        if (!alphaDb.Set<global::Alpha.Run>().Single(run => run.Id == "r1").Done)
                            return "chained producer state was not persisted";
                    }
                    using (var betaDb = new BetaDbContext(betaOptions))
                    {
                        if (betaDb.Set<Mid>().Single(mid => mid.Id == "r1").CurrentStage != MidStage.Observed)
                            return "chained intermediate consumer state was not persisted";
                    }
                    using (var gammaDb = new GammaDbContext(gammaOptions))
                    {
                        if (!gammaDb.Set<Leaf>().Single(leaf => leaf.Id == "r1").Hit)
                            return "chained final consumer state was not persisted";
                    }

                    var unwiredBridge = new BetaObserveAEventHandler(betaOptions);
                    var unwiredDispatcher = new AlphaAFinishedEventDispatcher
                    {
                        BetaObserveAHandler = unwiredBridge.Handle,
                    };
                    using (var alphaDb = new AlphaDbContext(alphaOptions))
                    {
                        var actions = new RunActions(alphaDb, unwiredDispatcher);
                        var failed = actions.FinishAsync("r2", "done", CancellationToken.None).GetAwaiter().GetResult();
                        if (failed.IsSuccess || failed.Error?.Kind != DomainFailureKind.MissingHandler)
                            return $"missing chained dependency did not fail MissingHandler: {failed.Error?.Kind}";
                    }
                    using (var alphaDb = new AlphaDbContext(alphaOptions))
                    {
                        if (alphaDb.Set<global::Alpha.Run>().Single(run => run.Id == "r2").Done)
                            return "missing dependency persisted producer state";
                    }
                    using (var betaDb = new BetaDbContext(betaOptions))
                    {
                        if (betaDb.Set<Mid>().Single(mid => mid.Id == "r2").CurrentStage != MidStage.Waiting)
                            return "missing dependency persisted intermediate state";
                    }
                    using (var gammaDb = new GammaDbContext(gammaOptions))
                    {
                        if (gammaDb.Set<Leaf>().Single(leaf => leaf.Id == "r2").Hit)
                            return "missing dependency persisted final state";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("alpha", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var mid = simulator.Create("beta", "Mid", new Dictionary<string, object?> { ["Id"] = "r1" });
        var leaf = simulator.Create("gamma", "Leaf", new Dictionary<string, object?> { ["Id"] = "r1" });
        await Assert.That(run.Succeeded && mid.Succeeded && leaf.Succeeded).IsTrue();
        var finish = simulator.Invoke("alpha", run.InstanceId!, "Finish",
            new Dictionary<string, object?> { ["reason"] = "done" });
        await Assert.That(finish.Succeeded).IsTrue().Because(finish.Message ?? "");
        await Assert.That(finish.Deliveries.Count).IsEqualTo(2);
        await Assert.That(finish.Deliveries.All(delivery => delivery.Succeeded)).IsTrue();
        await Assert.That(simulator.FindInstance("beta", mid.InstanceId!)!.Stage).IsEqualTo("Observed");
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("gamma", leaf.InstanceId!)!.Properties["Hit"])).IsTrue();
    }

    [Test]
    public async Task HostEventBridge_OperationPortDependency_IsSuppliedByActionsFactory_AndMissingFailsClosed() {
        var compiled = Compile(("provider.poly", PortProvider), ("consumer.poly", PortConsumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains(
            "Func<global::Consumer.ConsumerDbContext, global::Consumer.ItemActions> actionsFactory");

        const string probe = """
            using System;
            using System.Linq;
            using System.Threading;
            using Consumer;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Generated.Provider;
            using Poly.Runtime;
            using Provider;

            namespace EventBridgeProbe;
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
                    using var providerConnection = new SqliteConnection("Data Source=:memory:");
                    providerConnection.Open();
                    var providerOptions = new DbContextOptionsBuilder<ProviderDbContext>().UseSqlite(providerConnection).Options;
                    using var consumerConnection = new SqliteConnection("Data Source=:memory:");
                    consumerConnection.Open();
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(consumerConnection).Options;

                    Account account;
                    using (var seed = new ProviderDbContext(providerOptions))
                    {
                        seed.Database.EnsureCreated();
                        account = Must(Account.Create("a1", seed));
                        seed.Set<Account>().Add(account);
                        seed.SaveChanges();
                    }
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        seed.Database.EnsureCreated();
                        foreach (var id in new[] { "a1", "a2" })
                            seed.Set<Item>().Add(Must(Item.Create(id, seed)));
                        seed.SaveChanges();
                    }

                    var operations = new ProviderOperationsAdapter(account);
                    var bridge = new ConsumerObserveEventHandler(
                        consumerOptions,
                        db => new ItemActions(db, operations));
                    var dispatcher = new ProviderSignalPublishedEventDispatcher
                    {
                        ConsumerObserveHandler = bridge.Handle,
                    };
                    using (var providerDb = new ProviderDbContext(providerOptions))
                    {
                        var actions = new AccountActions(providerDb, dispatcher);
                        var published = actions.PublishAsync("a1", new Signal { Id = "a1" }, CancellationToken.None).GetAwaiter().GetResult();
                        if (!published.IsSuccess)
                            return "operation-port publish failed: " + published.ErrorMessage;
                    }
                    using (var consumerDb = new ConsumerDbContext(consumerOptions))
                    {
                        var item = consumerDb.Set<Item>().Single(entity => entity.Id == "a1");
                        if (!item.Done)
                            return "operation-port consumer state was not persisted";
                    }

                    var unwired = new ConsumerObserveEventHandler(consumerOptions);
                    var envelope = new EventEnvelope<Signal>(
                        "e1", "provider", "SignalPublished", "k1", new Signal { Id = "a2" }, "a2");
                    var failed = unwired.Handle(envelope);
                    if (failed.Succeeded || failed.ErrorKind != ContractErrorKind.MissingHandler)
                        return $"missing operation port did not fail MissingHandler: {failed.ErrorKind}";
                    using (var consumerDb = new ConsumerDbContext(consumerOptions))
                    {
                        if (consumerDb.Set<Item>().Single(entity => entity.Id == "a2").Done)
                            return "missing operation port persisted consumer state";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
    }

    [Test]
    public async Task HostEventBridge_BadAggregateId_FailsClosedMissingTarget_WithoutThrowingOrPersisting() {
        var compiled = Compile(("producer.poly", BadIdProducer), ("consumer.poly", BadIdConsumer));

        const string probe = """
            using System;
            using System.Globalization;
            using System.Linq;
            using Producer;
            using Consumer;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Generated.Producer;
            using Poly.Runtime;

            namespace EventBridgeProbe;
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
                    using var producerConnection = new SqliteConnection("Data Source=:memory:");
                    producerConnection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(producerConnection).Options;
                    using var consumerConnection = new SqliteConnection("Data Source=:memory:");
                    consumerConnection.Open();
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(consumerConnection).Options;

                    using (var seed = new ProducerDbContext(producerOptions))
                    {
                        seed.Database.EnsureCreated();
                        foreach (var id in new[] { "run_abc", "run_2" })
                            seed.Set<global::Producer.Run>().Add(Must(global::Producer.Run.Create(id, seed)));
                        seed.SaveChanges();
                    }
                    int shadowKey;
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        seed.Database.EnsureCreated();
                        var first = Must(Item.Create());
                        seed.Set<Item>().Add(first);
                        seed.SaveChanges();
                        shadowKey = seed.Entry(first).Property<int>("Id").CurrentValue;
                        seed.Set<Item>().Add(Must(Item.Create()));
                        seed.SaveChanges();
                    }

                    var handler = new ConsumerObserveEventHandler(consumerOptions);
                    var valid = handler.Handle(new EventEnvelope<P>(
                        "e0", "producer", "PFinished", "k0", new P { Reason = "ok" },
                        shadowKey.ToString(CultureInfo.InvariantCulture)));
                    if (!valid.Succeeded)
                        return "valid numeric aggregate id did not route: " + valid.ErrorMessage;

                    var bad = handler.Handle(new EventEnvelope<P>(
                        "e1", "producer", "PFinished", "k1", new P { Reason = "bad" }, "run_abc"));
                    if (bad.Succeeded || bad.ErrorKind != ContractErrorKind.MissingTarget)
                        return $"bad aggregate id did not fail MissingTarget: {bad.ErrorKind}";

                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var items = verify.Set<Item>().OrderBy(item => EF.Property<int>(item, "Id")).ToList();
                        if (items.Count != 2)
                            return "bad aggregate id changed consumer row count";
                        if (!items[0].Done)
                            return "valid numeric routing did not persist";
                        if (items[1].Done)
                            return "bad aggregate id persisted consumer state";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "run_abc" });
        var item = simulator.Create("consumer", "Item");
        await Assert.That(run.Succeeded && item.Succeeded).IsTrue();
        var finish = simulator.Invoke("producer", run.InstanceId!, "Finish",
            new Dictionary<string, object?> { ["reason"] = "bad" });
        await Assert.That(finish.Succeeded).IsTrue().Because(finish.Message ?? "");
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", item.InstanceId!)!.Properties["done"])).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", run.InstanceId!)!.Properties["Done"])).IsTrue();

        var numericSimulator = new WorkspaceSimulator(compiled);
        var numericRun = numericSimulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "1" });
        var numericItem = numericSimulator.Create("consumer", "Item");
        await Assert.That(numericRun.Succeeded && numericItem.Succeeded).IsTrue();
        var numericFinish = numericSimulator.Invoke("producer", numericRun.InstanceId!, "Finish",
            new Dictionary<string, object?> { ["reason"] = "ok" });
        await Assert.That(numericFinish.Succeeded).IsTrue().Because(numericFinish.Message ?? "");
        await Assert.That(Convert.ToBoolean(numericSimulator.FindInstance("consumer", numericItem.InstanceId!)!.Properties["done"])).IsTrue();
    }

    [Test]
    public async Task HostEventBridge_BadGuidAggregateId_FailsClosedMissingTarget_AndValidGuidRoutes() {
        var compiled = Compile(("producer.poly", BadIdProducer), ("consumer.poly", BadGuidConsumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains("global::System.Guid.TryParse(envelope.AggregateId, out __aggregateKey)");
        await Assert.That(integration).DoesNotContain("global::System.Guid.Parse(envelope.AggregateId)");

        const string probe = """
            using System;
            using System.Linq;
            using Consumer;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Generated.Producer;
            using Poly.Runtime;

            namespace EventBridgeProbe;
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
                    using var consumerConnection = new SqliteConnection("Data Source=:memory:");
                    consumerConnection.Open();
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(consumerConnection).Options;
                    var id = Guid.Parse("11111111-1111-1111-1111-111111111111");
                    var other = Guid.Parse("22222222-2222-2222-2222-222222222222");
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<Item>().Add(Must(Item.Create(id, seed)));
                        seed.Set<Item>().Add(Must(Item.Create(other, seed)));
                        seed.SaveChanges();
                    }
                    var handler = new ConsumerObserveEventHandler(consumerOptions);
                    var valid = handler.Handle(new EventEnvelope<P>(
                        "e0", "producer", "PFinished", "k0", new P { Reason = "ok" }, id.ToString()));
                    if (!valid.Succeeded)
                        return "valid Guid aggregate id did not route: " + valid.ErrorMessage;
                    var bad = handler.Handle(new EventEnvelope<P>(
                        "e1", "producer", "PFinished", "k1", new P { Reason = "bad" }, "not-a-guid"));
                    if (bad.Succeeded || bad.ErrorKind != ContractErrorKind.MissingTarget)
                        return $"bad Guid aggregate id did not fail MissingTarget: {bad.ErrorKind}";
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        if (!verify.Set<Item>().Single(item => item.Id == id).Done)
                            return "valid Guid routing did not persist";
                        if (verify.Set<Item>().Single(item => item.Id == other).Done)
                            return "bad Guid aggregate id persisted consumer state";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
    }

}