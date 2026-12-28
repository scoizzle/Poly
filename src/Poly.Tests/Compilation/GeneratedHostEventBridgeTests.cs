using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Generated Host event bridges build minimal internal propagation DTOs and invoke the generated
/// consumer handlers: a stateful handler hydrates only subscriber rows whose derived stored key
/// matches the event's producer aggregate key through its direct relationship, and zero related
/// rows is a successful no-op.
/// </summary>
public sealed class GeneratedHostEventBridgeTests {
    private const string Producer = """
        domain Producer
        uses sqlite

        public value DraftRecordedPayload {
          Id: Text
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
          run: DecompositionRun optional
          draftRecorded: Boolean default(false)
          Rejectable: policy { draftRecorded }
          OnDraftRecorded: action (request: DraftRecordedPayload)
            require request.Id == Id
          {
            assign draftRecorded to true
          }
          OnDraftRejected: action (request: DraftRecordedPayload)
            require request.Id == Id
            require Rejectable
          {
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
    public async Task HostEventBridge_EmitsConsumerActionsPersistence_AndDirectRelationshipPredicate() {
        var compiled = Compile();
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        var contracts = plan.Files.Single(file => file.RelativePath == "Contracts/Contracts.cs").Text;
        var internalEvents = plan.Files.Single(file => file.RelativePath == "Contracts/InternalEvents.cs").Text;
        var handlers = CompileWorkspaceAssembly(compiled).Files.Single(file => file.Key == "Consumer/ConsumerHandlers.cs").Value;

        await Assert.That(internalEvents).Contains("public sealed record ConsumerObserveDraftRecordedInternalEvent");
        await Assert.That(internalEvents).Contains("public required string Id { get; init; }");
        await Assert.That(internalEvents).DoesNotContain("Reason");
        await Assert.That(integration).DoesNotContain("private readonly global::Consumer.ProjectionResult _target");
        await Assert.That(integration).Contains(
            "public ConsumerObserveDraftRecordedEventHandler(Func<global::Consumer.ConsumerDbContext> dbContextFactory)");
        await Assert.That(integration).Contains(
            "public ConsumerObserveDraftRecordedEventHandler(global::Microsoft.EntityFrameworkCore.DbContextOptions<global::Consumer.ConsumerDbContext> options)");
        await Assert.That(integration).Contains("using var db = _dbContextFactory();");
        await Assert.That(integration).Contains("new global::Consumer.ProjectionResultActions(db)");
        await Assert.That(integration).Contains(
            "var __internalEvent = new global::Poly.Generated.Internal.ConsumerObserveDraftRecordedInternalEvent");
        await Assert.That(integration).Contains("Id = envelope.Payload.Id,");
        await Assert.That(integration).Contains(
            "var result = await actions.__EventOnDraftRecordedAsync(__internalEvent, envelope.AggregateId, ct).ConfigureAwait(false);");
        await Assert.That(integration).Contains(
            "var result = actions.__EventOnDraftRecorded(payload, aggregateId);");
        await Assert.That(integration).Contains(
            "public async global::System.Threading.Tasks.Task<ContractCallResult> HandleAsync(EventEnvelope<DraftRecordedPayload> envelope, global::System.Threading.CancellationToken ct = default)");
        await Assert.That(integration).DoesNotContain(
            "__EventOnDraftRecordedAsync(__internalEvent, global::System.Threading.CancellationToken.None)");
        await Assert.That(integration).DoesNotContain("__EventOnDraftRecordedAsync(envelope.AggregateId,");
        await Assert.That(integration).DoesNotContain("GetAwaiter().GetResult()");
        await Assert.That(contracts).Contains("string AggregateId = \"\"");
        await Assert.That(handlers).Contains("public sealed class ProjectionResultActions");
        await Assert.That(handlers).Contains("x.RunId == aggregateId");
        await Assert.That(handlers).Contains("string aggregateId");
        await Assert.That(handlers).Contains("public async Task<DomainResult> OnDraftRecordedAsync(string id, DraftRecordedPayload request, CancellationToken ct = default)");
    }

    [Test]
    public async Task HostEventBridge_PersistsConsumer_ByDirectRelationship_ReloadsAndFailsClosed_SimulatorParity() {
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
                            seed.Set<ProjectionResult>().Add(Must(ProjectionResult.Create(id, seed, runId: id)));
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

                    // Zero related consumer rows is a successful no-op; the producer still persists.
                    using (var producerDb = new ProducerDbContext(producerOptions))
                    {
                        var run = producerDb.Set<DecompositionRun>().Single(entity => entity.Id == "p3");
                        var missing = run.PublishDraft("draft", dispatcher);
                        if (!missing.IsSuccess)
                            return $"zero-related dispatch did not succeed: {missing.ErrorMessage}";
                        producerDb.SaveChanges();
                    }
                    using (var verifyProducer = new ProducerDbContext(producerOptions))
                    {
                        if (!verifyProducer.Set<DecompositionRun>().Single(entity => entity.Id == "p3").Published)
                            return "zero-related dispatch did not persist producer state";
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

        // Simulator parity: the direct relationship hydrates only the related receiver row.
        var simulator = new WorkspaceSimulator(compiled);
        var p1 = simulator.Create("producer", "DecompositionRun", new Dictionary<string, object?> { ["Id"] = "p1" });
        var p2 = simulator.Create("producer", "DecompositionRun", new Dictionary<string, object?> { ["Id"] = "p2" });
        var c1 = simulator.Create("consumer", "ProjectionResult", new Dictionary<string, object?> { ["Id"] = "p1", ["runId"] = "p1" });
        var c2 = simulator.Create("consumer", "ProjectionResult", new Dictionary<string, object?> { ["Id"] = "p2", ["runId"] = "p2" });
        var unrelated = simulator.Create("consumer", "ProjectionResult", new Dictionary<string, object?> { ["Id"] = "p4", ["runId"] = "other" });
        await Assert.That(p1.Succeeded && p2.Succeeded && c1.Succeeded && c2.Succeeded && unrelated.Succeeded).IsTrue();

        var publishP1 = simulator.Invoke("producer", p1.InstanceId!, "PublishDraft", new Dictionary<string, object?> { ["reason"] = "draft" });
        await Assert.That(publishP1.Succeeded).IsTrue().Because(publishP1.Message ?? "");
        await Assert.That(publishP1.Deliveries.Count).IsEqualTo(1);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", c1.InstanceId!)!.Properties["draftRecorded"])).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", c2.InstanceId!)!.Properties["draftRecorded"])).IsFalse();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", unrelated.InstanceId!)!.Properties["draftRecorded"])).IsFalse();

        var publishP2 = simulator.Invoke("producer", p2.InstanceId!, "PublishDraft", new Dictionary<string, object?> { ["reason"] = "draft" });
        await Assert.That(publishP2.Succeeded).IsTrue().Because(publishP2.Message ?? "");
        await Assert.That(publishP2.Deliveries.Count).IsEqualTo(1);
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
        public value APayload { Id: Text reason: Text }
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
          run: Run optional
          Waiting: stage {
            OnA: action (request: APayload) require request.Id == Id { transition to Observed }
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
          mid: Mid optional
          Hit: Boolean default(false)
          OnB: action (request: BPayload) require request.Id == Id { assign Hit to true }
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
          account: Account optional
          Done: Boolean default(false)
          OnP: action (request: Signal) require request.Id == Id {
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
          run: Run optional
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
          run: Run optional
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
                            seed.Set<Mid>().Add(Must(Mid.Create(id, seed, runId: id)));
                        seed.SaveChanges();
                    }
                    using (var seed = new GammaDbContext(gammaOptions))
                    {
                        seed.Database.EnsureCreated();
                        foreach (var id in new[] { "r1", "r2" })
                            seed.Set<Leaf>().Add(Must(Leaf.Create(id, seed, midId: id)));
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
        var mid = simulator.Create("beta", "Mid", new Dictionary<string, object?> { ["Id"] = "r1", ["runId"] = "r1" });
        var leaf = simulator.Create("gamma", "Leaf", new Dictionary<string, object?> { ["Id"] = "r1", ["midId"] = "r1" });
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
                            seed.Set<Item>().Add(Must(Item.Create(id, seed, accountId: id)));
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
                    if (failed.Succeeded || failed.ErrorKind != DomainFailureKind.MissingHandler)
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
    public async Task HostEventBridge_ShadowKeyRelationship_UpdatesOnlyRelatedRows_ZeroRelatedNoOp_SimulatorParity() {
        var compiled = Compile(("producer.poly", BadIdProducer), ("consumer.poly", BadIdConsumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains(
            "var result = await actions.__EventOnPAsync(default!, envelope.AggregateId, ct).ConfigureAwait(false);");
        await Assert.That(integration).Contains("var result = actions.__EventOnP(payload, aggregateId);");
        await Assert.That(integration).DoesNotContain("int.TryParse(envelope.AggregateId");
        await Assert.That(integration).DoesNotContain(
            "__EventOnPAsync(__internalEvent, global::System.Threading.CancellationToken.None)");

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

                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<Item>().Add(Must(Item.Create(runId: "run_abc")));
                        seed.Set<Item>().Add(Must(Item.Create(runId: "other")));
                        seed.SaveChanges();
                    }
                    using (var seed = new ProducerDbContext(producerOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<global::Producer.Run>().Add(Must(global::Producer.Run.Create("run_abc", seed)));
                        seed.SaveChanges();
                    }

                    var handler = new ConsumerObserveEventHandler(consumerOptions);
                    var dispatcher = new ProducerPFinishedEventDispatcher
                    {
                        ConsumerObserveHandler = handler.Handle,
                    };
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(db, dispatcher);
                        var fired = actions.FinishAsync("run_abc", "ok", System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                        if (!fired.IsSuccess)
                            return $"shadow-key relationship dispatch failed: {fired.ErrorMessage}";
                    }
                    using (var verify = new ProducerDbContext(producerOptions))
                    {
                        if (!verify.Set<global::Producer.Run>().Single(run => run.Id == "run_abc").Done)
                            return "shadow-key dispatch did not persist producer state";
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var items = verify.Set<Item>().OrderBy(item => EF.Property<int>(item, "Id")).ToList();
                        if (items.Count != 2)
                            return "shadow-key dispatch changed consumer row count";
                        if (!items.Single(item => item.RunId == "run_abc").Done)
                            return "shadow-key dispatch did not update the related row";
                        if (items.Single(item => item.RunId == "other").Done)
                            return "shadow-key dispatch updated an unrelated row";
                    }

                    var noop = handler.Handle(new EventEnvelope<P>(
                        "e0", "producer", "PFinished", "k0", new P { Reason = "ok" }, "not-an-int"));
                    if (!noop.Succeeded)
                        return $"zero-related dispatch did not succeed: {noop.ErrorMessage}";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "run_abc" });
        await Assert.That(run.Succeeded).IsTrue().Because(run.Message ?? "");
        var related = simulator.Create("consumer", "Item", new Dictionary<string, object?> { ["runId"] = "run_abc" });
        var unrelated = simulator.Create("consumer", "Item", new Dictionary<string, object?> { ["runId"] = "other" });
        await Assert.That(related.Succeeded && unrelated.Succeeded).IsTrue();
        var finish = simulator.Invoke("producer", run.InstanceId!, "Finish",
            new Dictionary<string, object?> { ["reason"] = "ok" });
        await Assert.That(finish.Succeeded).IsTrue().Because(finish.Message ?? "");
        await Assert.That(finish.Deliveries.Count).IsEqualTo(1);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", related.InstanceId!)!.Properties["done"])).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", unrelated.InstanceId!)!.Properties["done"])).IsFalse();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", run.InstanceId!)!.Properties["Done"])).IsTrue();

        simulator.Reset();
        var emptyRun = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "empty" });
        await Assert.That(emptyRun.Succeeded).IsTrue();
        var noop = simulator.Invoke("producer", emptyRun.InstanceId!, "Finish",
            new Dictionary<string, object?> { ["reason"] = "none" });
        await Assert.That(noop.Succeeded).IsTrue().Because(noop.Message ?? "");
        await Assert.That(noop.Deliveries.Count).IsEqualTo(1);
        await Assert.That(noop.Deliveries.Single().Succeeded).IsTrue();
        await Assert.That(noop.Deliveries.Single().InstanceId).IsNull();
    }

    [Test]
    public async Task HostEventBridge_UuidKeyedEntity_UsesRelationshipCompanionNotParsedAggregateId_SimulatorParity() {
        var compiled = Compile(("producer.poly", BadIdProducer), ("consumer.poly", BadGuidConsumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).DoesNotContain("global::System.Guid.TryParse(envelope.AggregateId");
        await Assert.That(integration).DoesNotContain("global::System.Guid.Parse(envelope.AggregateId)");
        await Assert.That(integration).Contains(
            "var result = await actions.__EventOnPAsync(default!, envelope.AggregateId, ct).ConfigureAwait(false);");
        await Assert.That(integration).Contains("var result = actions.__EventOnP(payload, aggregateId);");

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
                    var id = Guid.Parse("11111111-1111-1111-1111-111111111111");
                    var other = Guid.Parse("22222222-2222-2222-2222-222222222222");
                    using (var seed = new ProducerDbContext(producerOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<global::Producer.Run>().Add(Must(global::Producer.Run.Create("run_abc", seed)));
                        seed.SaveChanges();
                    }
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<Item>().Add(Must(Item.Create(id, seed, runId: "run_abc")));
                        seed.Set<Item>().Add(Must(Item.Create(other, seed, runId: "other")));
                        seed.SaveChanges();
                    }
                    var handler = new ConsumerObserveEventHandler(consumerOptions);
                    var dispatcher = new ProducerPFinishedEventDispatcher
                    {
                        ConsumerObserveHandler = handler.Handle,
                    };
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(db, dispatcher);
                        var fired = actions.FinishAsync("run_abc", "ok", System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                        if (!fired.IsSuccess)
                            return $"uuid relationship dispatch failed: {fired.ErrorMessage}";
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        if (!verify.Set<Item>().Single(item => item.Id == id).Done)
                            return "uuid relationship dispatch did not update the related row";
                        if (verify.Set<Item>().Single(item => item.Id == other).Done)
                            return "uuid relationship dispatch updated an unrelated row";
                    }
                    var noop = handler.Handle(new EventEnvelope<P>(
                        "e1", "producer", "PFinished", "k1", new P { Reason = "bad" }, "not-a-guid"));
                    if (!noop.Succeeded)
                        return $"unparseable aggregate id failed: {noop.ErrorMessage}";
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        if (verify.Set<Item>().Single(item => item.Id == other).Done)
                            return "zero-related dispatch mutated an unrelated row";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "run_abc" });
        await Assert.That(run.Succeeded).IsTrue().Because(run.Message ?? "");
        var related = simulator.Create("consumer", "Item", new Dictionary<string, object?> {
            ["Id"] = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
            ["runId"] = "run_abc",
        });
        var unrelated = simulator.Create("consumer", "Item", new Dictionary<string, object?> {
            ["Id"] = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
            ["runId"] = "other",
        });
        await Assert.That(related.Succeeded && unrelated.Succeeded).IsTrue()
            .Because($"{related.Message} {unrelated.Message}");
        var finish = simulator.Invoke("producer", run.InstanceId!, "Finish",
            new Dictionary<string, object?> { ["reason"] = "ok" });
        await Assert.That(finish.Succeeded).IsTrue().Because(finish.Message ?? "");
        await Assert.That(finish.Deliveries.Count).IsEqualTo(1);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", related.InstanceId!)!.Properties["done"])).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", unrelated.InstanceId!)!.Properties["done"])).IsFalse();
    }

    [Test]
    public async Task HostEventBridge_RelationshipZeroRelatedRows_IsSuccessfulNoOp_SimulatorParity() {
        var compiled = Compile(("producer.poly", Producer), ("consumer.poly", Consumer));
        var consumer = compiled.Documents.Single(document => document.DomainName == "Consumer");
        var entity = consumer.Files.Single(file => file.FileName == "ProjectionResult.cs").Source;
        var dbContext = consumer.Files.Single(file => file.FileName == "ConsumerDbContext.cs").Source;
        var handlers = consumer.Files.Single(file => file.FileName == "ConsumerHandlers.cs").Source;
        await Assert.That(entity).Contains("public string? RunId { get; private set; }");
        await Assert.That(entity).Contains("string? runId = default");
        await Assert.That(entity).DoesNotContain("'runId' is required.");
        await Assert.That(dbContext).Contains("b.Property(x => x.RunId).HasColumnType(\"TEXT\");");
        await Assert.That(dbContext).DoesNotContain("b.Property(x => x.RunId).HasColumnType(\"TEXT\").IsRequired()");
        await Assert.That(dbContext).Contains("b.HasIndex(x => x.RunId);");
        await Assert.That(handlers).Contains("x.RunId == aggregateId");
        await Assert.That(handlers).Contains("string aggregateId");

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
                    using var consumerConnection = new SqliteConnection("Data Source=:memory:");
                    consumerConnection.Open();
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(consumerConnection).Options;
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<ProjectionResult>().Add(Must(ProjectionResult.Create("p1", seed, runId: "p1")));
                        seed.Set<ProjectionResult>().Add(Must(ProjectionResult.Create("p9", seed, runId: "other")));
                        seed.SaveChanges();
                    }

                    var handler = new ConsumerObserveDraftRecordedEventHandler(consumerOptions);
                    var missing = handler.Handle(new EventEnvelope<DraftRecordedPayload>(
                        "e0", "producer", "DraftRecorded", "k0",
                        new DraftRecordedPayload { Id = "p2", Reason = "missing" }, "p2"));
                    if (!missing.Succeeded)
                        return $"zero-related dispatch did not succeed: {missing.ErrorMessage}";
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var rows = verify.Set<ProjectionResult>().OrderBy(row => row.Id).ToList();
                        if (rows.Count != 2 || rows.Any(row => row.DraftRecorded))
                            return "zero-related dispatch mutated a row";
                    }

                    var matched = handler.Handle(new EventEnvelope<DraftRecordedPayload>(
                        "e1", "producer", "DraftRecorded", "k1",
                        new DraftRecordedPayload { Id = "p1", Reason = "match" }, "p1"));
                    if (!matched.Succeeded)
                        return $"related dispatch failed: {matched.ErrorMessage}";
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        if (!verify.Set<ProjectionResult>().Single(row => row.Id == "p1").DraftRecorded)
                            return "related row was not updated";
                        if (verify.Set<ProjectionResult>().Single(row => row.Id == "p9").DraftRecorded)
                            return "unrelated row was updated";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var row = simulator.Create("consumer", "ProjectionResult", new Dictionary<string, object?> {
            ["Id"] = "p1",
            ["runId"] = "p1",
        });
        var unrelated = simulator.Create("consumer", "ProjectionResult", new Dictionary<string, object?> {
            ["Id"] = "p9",
            ["runId"] = "other",
        });
        await Assert.That(row.Succeeded && unrelated.Succeeded).IsTrue()
            .Because($"{row.Message} {unrelated.Message}");
        var missingRun = simulator.Create("producer", "DecompositionRun", new Dictionary<string, object?> { ["Id"] = "p2" });
        await Assert.That(missingRun.Succeeded).IsTrue().Because(missingRun.Message ?? "");
        var noop = simulator.Invoke("producer", missingRun.InstanceId!, "PublishDraft", new Dictionary<string, object?> {
            ["reason"] = "missing",
        });
        await Assert.That(noop.Succeeded).IsTrue().Because(noop.Message ?? "");
        await Assert.That(noop.Deliveries.Count).IsEqualTo(1);
        await Assert.That(noop.Deliveries.Single().Succeeded).IsTrue();
        await Assert.That(noop.Deliveries.Single().InstanceId).IsNull();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", missingRun.InstanceId!)!.Properties["published"])).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", row.InstanceId!)!.Properties["draftRecorded"])).IsFalse();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", unrelated.InstanceId!)!.Properties["draftRecorded"])).IsFalse();

        var relatedRun = simulator.Create("producer", "DecompositionRun", new Dictionary<string, object?> { ["Id"] = "p1" });
        await Assert.That(relatedRun.Succeeded).IsTrue().Because(relatedRun.Message ?? "");
        var matched = simulator.Invoke("producer", relatedRun.InstanceId!, "PublishDraft", new Dictionary<string, object?> {
            ["reason"] = "match",
        });
        await Assert.That(matched.Succeeded).IsTrue().Because(matched.Message ?? "");
        await Assert.That(matched.Deliveries.Count).IsEqualTo(1);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", row.InstanceId!)!.Properties["draftRecorded"])).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", unrelated.InstanceId!)!.Properties["draftRecorded"])).IsFalse();
    }


    [Test]
    public async Task HostEventBridge_StatefulAsyncPath_AwaitsDomainHandler_AndDispatchesEndToEnd() {
        var compiled = Compile();
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).DoesNotContain("GetAwaiter().GetResult()");
        await Assert.That(integration).Contains(
            "public async global::System.Threading.Tasks.Task<ContractCallResult> HandleAsync(EventEnvelope<DraftRecordedPayload> envelope, global::System.Threading.CancellationToken ct = default)");
        await Assert.That(integration).Contains(
            "var result = await actions.__EventOnDraftRecordedAsync(__internalEvent, envelope.AggregateId, ct).ConfigureAwait(false);");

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
            using Producer;

            namespace EventBridgeProbe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    using var consumerConnection = new SqliteConnection("Data Source=:memory:");
                    consumerConnection.Open();
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(consumerConnection).Options;
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<ProjectionResult>().Add(Must(ProjectionResult.Create("p1", seed, runId: "p1")));
                        seed.Set<ProjectionResult>().Add(Must(ProjectionResult.Create("p9", seed, runId: "p9")));
                        seed.SaveChanges();
                    }

                    var bridge = new ConsumerObserveDraftRecordedEventHandler(consumerOptions);
                    var dispatcher = new ProducerDraftRecordedEventDispatcher
                    {
                        ConsumerObserveDraftRecordedHandler = _ =>
                            throw new InvalidOperationException("synchronous bridge should not be used on the async path"),
                        ConsumerObserveDraftRecordedHandlerAsync = bridge.HandleAsync,
                    };
                    var dispatched = dispatcher.HandleAsync(
                        "p1", 1, "p1", "reason", System.Threading.CancellationToken.None)
                        .GetAwaiter().GetResult();
                    if (!dispatched.IsSuccess)
                        return $"async dispatch failed: {dispatched.ErrorMessage}";
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        if (!verify.Set<ProjectionResult>().Single(row => row.Id == "p1").DraftRecorded)
                            return "async dispatch did not update the related row";
                        if (verify.Set<ProjectionResult>().Single(row => row.Id == "p9").DraftRecorded)
                            return "async dispatch updated an unrelated row";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
    }

    private const string RequiredConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        ProjectionResult: entity key(Id) {
          Id: Text unique prefixed("proj_")
          run: DecompositionRun
          draftRecorded: Boolean default(false)
          OnDraftRecorded: action (request: DraftRecordedPayload) {
            assign draftRecorded to true
          }
        }

        ObserveDraftRecorded: bind Producer DraftRecorded to OnDraftRecorded request
        """;

    [Test]
    public async Task HostEventBridge_RequiredRelationship_GeneratedCreateRequiresRunIdAndColumnIsRequired() {
        var compiled = Compile(("producer.poly", Producer), ("consumer.poly", RequiredConsumer));
        var consumer = compiled.Documents.Single(document => document.DomainName == "Consumer");
        var entity = consumer.Files.Single(file => file.FileName == "ProjectionResult.cs").Source;
        var dbContext = consumer.Files.Single(file => file.FileName == "ConsumerDbContext.cs").Source;
        var handlers = consumer.Files.Single(file => file.FileName == "ConsumerHandlers.cs").Source;
        await Assert.That(entity).Contains("public string RunId { get; private set; } = default!;");
        await Assert.That(entity).Contains("Create(string runId)");
        await Assert.That(entity).Contains("DomainFailure.Required(\"'runId' is required.\", \"ProjectionResult.runId\")");
        await Assert.That(entity).DoesNotContain("string? RunId");
        await Assert.That(dbContext).Contains("b.Property(x => x.RunId).HasColumnType(\"TEXT\").IsRequired();");
        await Assert.That(dbContext).Contains("b.HasIndex(x => x.RunId);");
        await Assert.That(handlers).Contains("x.RunId == aggregateId");
    }

    private const string BulkEventConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        ProjectionResult: entity key(Id) {
          Id: Text
          run: DecompositionRun optional
          draftRecorded: Boolean default(false)
          OnDraftRecorded: action (request: DraftRecordedPayload) {
            assign draftRecorded to true
          }
        }

        ObserveDraftRecorded: bind Producer DraftRecorded to OnDraftRecorded request
        """;

    [Test]
    public async Task HostEventBridge_StatefulScalarAssign_UsesBulkUpdateWithVersionBump_AndSimulatorParity() {
        var compiled = Compile(("producer.poly", Producer), ("consumer.poly", BulkEventConsumer));
        var tests = CompileWorkspaceAssembly(compiled);
        var handlers = tests.Files.Single(file => file.Key == "Consumer/ConsumerHandlers.cs").Value;
        var eventStart = handlers.IndexOf("__EventOnDraftRecordedAsync", StringComparison.Ordinal);
        await Assert.That(eventStart).IsGreaterThan(-1);
        var eventTail = handlers[eventStart..];
        var nextMethod = eventTail.IndexOf("\n    public ", 1, StringComparison.Ordinal);
        var eventMethod = nextMethod > 0 ? eventTail[..nextMethod] : eventTail;
        await Assert.That(eventMethod).Contains("if (_db.Database.IsRelational())");
        await Assert.That(eventMethod).Contains(".ExecuteUpdateAsync(");
        await Assert.That(eventMethod).Contains("SetProperty(x => x.DraftRecorded, true)");
        await Assert.That(eventMethod).Contains("Microsoft.EntityFrameworkCore.EF.Property<long>(x, \"Version\")");
        await Assert.That(eventMethod).Contains("+ 1L)");
        await Assert.That(eventMethod).Contains("x.RunId == aggregateId && x.DraftRecorded != true");
        var fallbackAt = eventMethod.IndexOf("var entities = await", StringComparison.Ordinal);
        await Assert.That(fallbackAt).IsGreaterThan(0);
        var relationalBranch = eventMethod[..fallbackAt];
        await Assert.That(relationalBranch).DoesNotContain("ToListAsync");
        await Assert.That(relationalBranch).DoesNotContain("foreach");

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
                    using var consumerConnection = new SqliteConnection("Data Source=:memory:");
                    consumerConnection.Open();
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(consumerConnection).Options;
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<ProjectionResult>().Add(Must(ProjectionResult.Create("p1", seed, runId: "p1")));
                        seed.Set<ProjectionResult>().Add(Must(ProjectionResult.Create("p2", seed, runId: "p2")));
                        seed.Set<ProjectionResult>().Add(Must(ProjectionResult.Create("p4", seed, runId: "other")));
                        seed.SaveChanges();
                    }

                    var handler = new ConsumerObserveDraftRecordedEventHandler(consumerOptions);
                    var envelope = new EventEnvelope<DraftRecordedPayload>(
                        "e1", "producer", "DraftRecorded", "k1", new DraftRecordedPayload { Id = "p1", Reason = "x" }, "p1");
                    var first = handler.Handle(envelope);
                    if (!first.Succeeded)
                        return $"first dispatch failed: {first.ErrorMessage}";
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var rows = verify.Set<ProjectionResult>().OrderBy(row => row.Id).ToList();
                        var p1 = rows.Single(row => row.Id == "p1");
                        var p2 = rows.Single(row => row.Id == "p2");
                        var p4 = rows.Single(row => row.Id == "p4");
                        if (!p1.DraftRecorded || p2.DraftRecorded || p4.DraftRecorded)
                            return "bulk dispatch persisted wrong flag";
                        if (verify.Entry(p1).Property<long>("Version").CurrentValue != 1
                            || verify.Entry(p2).Property<long>("Version").CurrentValue != 0
                            || verify.Entry(p4).Property<long>("Version").CurrentValue != 0)
                            return "bulk dispatch did not bump only changed rows' Version";
                    }

                    var repeat = handler.Handle(envelope);
                    if (!repeat.Succeeded)
                        return $"repeat dispatch failed: {repeat.ErrorMessage}";
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var p1 = verify.Set<ProjectionResult>().Single(row => row.Id == "p1");
                        if (verify.Entry(p1).Property<long>("Version").CurrentValue != 1)
                            return "idempotent repeat dispatch bumped Version";
                    }

                    var missing = handler.Handle(new EventEnvelope<DraftRecordedPayload>(
                        "e0", "producer", "DraftRecorded", "k0",
                        new DraftRecordedPayload { Id = "p3", Reason = "missing" }, "p3"));
                    if (!missing.Succeeded)
                        return $"zero-related dispatch failed: {missing.ErrorMessage}";
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        if (verify.Set<ProjectionResult>().Count() != 3
                            || verify.Set<ProjectionResult>().Any(row => row.DraftRecorded && row.Id != "p1"))
                            return "zero-related dispatch mutated a row";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "DecompositionRun", new Dictionary<string, object?> { ["Id"] = "p1" });
        await Assert.That(run.Succeeded).IsTrue().Because(run.Message ?? "");
        var related = simulator.Create("consumer", "ProjectionResult", new Dictionary<string, object?> {
            ["Id"] = "p1",
            ["runId"] = "p1",
        });
        var unrelated = simulator.Create("consumer", "ProjectionResult", new Dictionary<string, object?> {
            ["Id"] = "p4",
            ["runId"] = "other",
        });
        await Assert.That(related.Succeeded && unrelated.Succeeded).IsTrue()
            .Because($"{related.Message} {unrelated.Message}");
        var published = simulator.Invoke("producer", run.InstanceId!, "PublishDraft",
            new Dictionary<string, object?> { ["reason"] = "x" });
        await Assert.That(published.Succeeded).IsTrue().Because(published.Message ?? "");
        await Assert.That(published.Deliveries.Count).IsEqualTo(1);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", related.InstanceId!)!.Properties["draftRecorded"])).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", unrelated.InstanceId!)!.Properties["draftRecorded"])).IsFalse();
    }
}
