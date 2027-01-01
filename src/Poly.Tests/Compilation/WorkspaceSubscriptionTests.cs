using System.Reflection;

using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

public sealed class WorkspaceSubscriptionTests {
    private const string Producer = """
        domain Producer
        uses sqlite

        Run: internal entity key(Id) {
          Id: Text unique
          Draft: stage {
            Publish: internal action { transition to Published }
          }
          Published: stage { }
        }
        """;

    private const string Consumer = """
        domain Consumer
        uses sqlite
        uses producer

        Tracker: entity key(Id) {
          Id: Text unique
          run: Run optional
          draftRecorded: Boolean default(false)
          when run Published { assign draftRecorded to true }
        }
        """;

    private static WorkspaceCompileResult Compile() {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", Producer),
                new WorkspaceDocument("consumer.poly", Consumer),
            ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        return compiled;
    }

    private static WorkspaceCompileResult CompileDocs(params (string File, string Source)[] documents) {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(d => d.IsError).Select(d => $"{d.Code}: {d.Message}")));
        return compiled;
    }

    private static bool BoolProperty(WorkspaceSimulator simulator, string domain, string instanceId, string property) =>
        Convert.ToBoolean(simulator.FindInstance(domain, instanceId)!.Properties[property]);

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
            files.Add(("SubscriptionProbe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    [Test]
    public async Task Compile_CrossDomainStageSubscription_GeneratesAsyncAdapterAndCompiles() {
        var compiled = Compile();
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains("SubscriberAdapter");
        await Assert.That(integration).Contains("HandleAsync(string aggregateId, long version");
        await Assert.That(integration).Contains(
            "public async global::System.Threading.Tasks.Task<DomainResult> HandleAsync(string aggregateId, long version, global::System.Threading.CancellationToken ct = default)");
        await Assert.That(integration).Contains(
            "return await actions.ApplyTrackerRunPublishedAsync(aggregateId, version, ct, checkTracked: !ownsDb).ConfigureAwait(false);");
        await Assert.That(integration).DoesNotContain("GetAwaiter().GetResult()");
        var (_, files) = CompileWorkspaceAssembly(compiled);
        var producerTypes = files["Producer/Poly.Types.cs"];
        await Assert.That(producerTypes).Contains(
            "Task<DomainResult> HandleAsync(string aggregateId, long version, CancellationToken ct = default);");
        await Assert.That(producerTypes).DoesNotContain("IHandler");
        await Assert.That(files["Producer/ProducerHandlers.cs"]).Contains("Subscriber");
        await Assert.That(files["Host/WorkspaceHost.cs"]).DoesNotContain("EventDispatcher");
        await Assert.That(integration).Contains("actions.ApplyTrackerRunPublishedAsync(aggregateId, version, ct, checkTracked: !ownsDb)");
    }


    [Test]
    public async Task GeneratedProducerAction_ForwardsCancellationTokenToHookAsync() {
        var compiled = Compile();
        const string probe = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Poly.Runtime;
            using Producer;

            namespace SubscriptionProbe;
            public sealed class RecordingHandler : ITrackerRunPublishedSubscriber
            {
                public CancellationToken Seen;
                public Task<DomainResult> HandleAsync(string aggregateId, long version, CancellationToken ct = default)
                {
                    Seen = ct;
                    return Task.FromResult(DomainResult.Success());
                }
            }
            public sealed class EmptyStorage : IStoragePort
            {
                public bool Exists(string entity, string property, string value) => false;
                public bool ExistsKey(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) => false;
            }
            public static class Probe
            {
                public static string Execute()
                {
                    using var cts = new CancellationTokenSource();
                    var created = Run.Create("r1");
                    if (!created.IsSuccess) return "create failed: " + created.ErrorMessage;
                    var handler = new RecordingHandler();
                    var result = created.Value.PublishAsync(handler, cts.Token).GetAwaiter().GetResult();
                    if (!result.IsSuccess) return "publish failed: " + result.ErrorMessage;
                    if (handler.Seen != cts.Token) return "token was not forwarded to HandleAsync";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(files["Producer/ProducerHandlers.cs"]).Contains(", ct)");
        await Assert.That(files["Producer/Run.cs"]).Contains("CancellationToken ct = default");
        await Assert.That(files["Producer/Run.cs"]).Contains("await ");
        await Assert.That(files["Producer/Run.cs"]).Contains("HandleAsync(");
        await Assert.That(files["Producer/Run.cs"]).Contains(", ct)");
        var result = assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null) as string;
        await Assert.That(result).IsEqualTo("ok");
    }

    [Test]
    public async Task HostSubscriptionAdapter_StageSubscription_PersistsAtomicallyWithProducer() {
        var compiled = Compile();
        const string probe = """
            using System;
            using System.Linq;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Infrastructure;
            using Poly.Generated.Host;
            using Poly.Runtime;
            using Producer;
            using Consumer;

            namespace SubscriptionProbe;
            public static class Probe
            {
                private static void ExecuteScript(SqliteConnection connection, string script)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = script;
                    command.ExecuteNonQuery();
                }

                public static string Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    using (var seedProducer = new ProducerDbContext(producerOptions))
                    using (var seedConsumer = new ConsumerDbContext(consumerOptions))
                    {
                        var created = global::Producer.Run.Create(id: "r1");
                        if (!created.IsSuccess) return "seed run failed: " + created.ErrorMessage;
                        seedProducer.Runs.Add(created.Value);
                        var trackerResult = global::Consumer.Tracker.Create(id: "t1", runId: "r1");
                        if (!trackerResult.IsSuccess) return "seed tracker failed: " + trackerResult.ErrorMessage;
                        seedConsumer.Trackers.Add(trackerResult.Value);
                        seedProducer.SaveChanges();
                        seedConsumer.SaveChanges();
                    }

                    var adapter = new TrackerRunPublishedSubscriberAdapter(consumerOptions);
                    using (var producerDb = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(producerDb, adapter);
                        var publish = actions.PublishAsync("r1").GetAwaiter().GetResult();
                        if (!publish.IsSuccess)
                            return "publish failed: " + publish.Error?.Kind + " " + publish.ErrorMessage;
                    }
                    using (var verifyProducer = new ProducerDbContext(producerOptions))
                    using (var verifyConsumer = new ConsumerDbContext(consumerOptions))
                    {
                        if (verifyProducer.Set<Run>().Single().CurrentStage.ToString() != "Published")
                            return "producer not persisted";
                        if (!verifyConsumer.Set<Tracker>().Single().DraftRecorded)
                            return "consumer not persisted";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var result = assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null) as string;
        await Assert.That(result).IsEqualTo("ok");
    }

    [Test]
    public async Task Simulator_CrossDomainStageSubscription_AppliesToReceiver() {
        var compiled = Compile();
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var tracker = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "t1", ["runId"] = "r1" });
        await Assert.That(run.Succeeded && tracker.Succeeded).IsTrue();
        var publish = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(publish.Succeeded).IsTrue().Because(publish.Message ?? "");
        await Assert.That(publish.SubscriptionDeliveries.Count).IsEqualTo(1);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", tracker.InstanceId!)!.Properties["draftRecorded"])).IsTrue();
    }

    [Test]
    public async Task Simulator_CrossDomainSubscriptionReadsActor_UsesOriginatingPrincipal() {
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Employee: actor {
              Email: Text key
            }

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              ClosedBy: Text optional
              when run Published { assign ClosedBy to actor.Id }
            }
            """;
        var compiled = CompileDocs(("producer.poly", StagedProducer), ("consumer.poly", consumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var tracker = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "t1", ["runId"] = "r1" });
        await Assert.That(run.Succeeded && tracker.Succeeded).IsTrue();

        var denied = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(denied.Succeeded).IsFalse();
        await Assert.That(denied.Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Unauthenticated);
        await Assert.That(simulator.FindInstance("producer", run.InstanceId!)!.Properties["CurrentStage"]?.ToString()).IsEqualTo("Draft");
        await Assert.That(simulator.FindInstance("consumer", tracker.InstanceId!)!.Properties["ClosedBy"]).IsNull();

        var publish = simulator.Invoke("producer", run.InstanceId!, "Publish", principal: new Poly.DomainModeling.Runtime.Principal("alice"));
        await Assert.That(publish.Succeeded).IsTrue().Because(publish.Message ?? "");
        await Assert.That(simulator.FindInstance("consumer", tracker.InstanceId!)!.Properties["ClosedBy"]).IsEqualTo("alice");
    }

    private const string TwoHopMid = """
        domain Mid
        uses sqlite
        uses producer

        Mid: internal entity key(Id) {
          Id: Text
          run: Run optional
          Draft: stage {
            when run Published { transition to Observed }
          }
          Observed: stage { }
        }
        """;

    private const string TwoHopLeaf = """
        domain Leaf
        uses sqlite
        uses mid

        Employee: actor {
          Email: Text key
        }

        Leaf: entity key(Id) {
          Id: Text
          mid: Mid optional
          ClosedBy: Text optional
          when mid Observed { assign ClosedBy to actor.Id }
        }
        """;

    [Test]
    public async Task Simulator_TwoHopSubscriptionReadsActor_UsesOriginatingPrincipal() {
        var compiled = CompileDocs(("producer.poly", StagedProducer), ("mid.poly", TwoHopMid), ("leaf.poly", TwoHopLeaf));
        await Assert.That(compiled.Documents.All(result => result.Succeeded)).IsTrue()
            .Because(string.Join("\n", compiled.Documents.SelectMany(result => result.Diagnostics).Select(d => d.ToString())));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var mid = simulator.Create("mid", "Mid", new Dictionary<string, object?> { ["Id"] = "m1", ["runId"] = "r1" });
        var leaf = simulator.Create("leaf", "Leaf", new Dictionary<string, object?> { ["Id"] = "l1", ["midId"] = "m1" });
        await Assert.That(run.Succeeded && mid.Succeeded && leaf.Succeeded).IsTrue()
            .Because($"{run.Message} | {mid.Message} | {leaf.Message}");

        var denied = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(denied.Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Unauthenticated);
        await Assert.That(simulator.FindInstance("producer", run.InstanceId!)!.Stage).IsEqualTo("Draft");
        await Assert.That(simulator.FindInstance("mid", mid.InstanceId!)!.Stage).IsEqualTo("Draft");

        var publish = simulator.Invoke("producer", run.InstanceId!, "Publish", principal: new Poly.DomainModeling.Runtime.Principal("alice"));
        await Assert.That(publish.Succeeded).IsTrue().Because(publish.Message ?? "");
        await Assert.That(simulator.FindInstance("mid", mid.InstanceId!)!.Stage).IsEqualTo("Observed");
        await Assert.That(simulator.FindInstance("leaf", leaf.InstanceId!)!.Properties["ClosedBy"]).IsEqualTo("alice");
    }

    private const string RoundTripConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        Employee: actor {
          Email: Text key
        }

        Desk: entity key(Id) {
          Id: Text
          run: Run
          Go: action { invoke run.Publish }
        }

        Tracker: entity key(Id) {
          Id: Text
          run: Run optional
          ClosedBy: Text optional
          when run Published { assign ClosedBy to actor.Id }
        }
        """;

    [Test]
    public async Task Simulator_RoundTripSubscriptionReadsActor_UsesOriginatingPrincipal() {
        var compiled = CompileDocs(("producer.poly", StagedProducer), ("consumer.poly", RoundTripConsumer));
        await Assert.That(compiled.Documents.All(result => result.Succeeded)).IsTrue()
            .Because(string.Join("\n", compiled.Documents.SelectMany(result => result.Diagnostics).Select(d => d.ToString())));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var desk = simulator.Create("consumer", "Desk", new Dictionary<string, object?> { ["Id"] = "d1", ["runId"] = "r1" });
        var tracker = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "t1", ["runId"] = "r1" });
        await Assert.That(run.Succeeded && desk.Succeeded && tracker.Succeeded).IsTrue()
            .Because($"{run.Message} | {desk.Message} | {tracker.Message}");

        var denied = simulator.Invoke("consumer", desk.InstanceId!, "Go");
        await Assert.That(denied.Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Unauthenticated);
        await Assert.That(simulator.FindInstance("producer", run.InstanceId!)!.Stage).IsEqualTo("Draft");

        var go = simulator.Invoke("consumer", desk.InstanceId!, "Go", principal: new Poly.DomainModeling.Runtime.Principal("alice"));
        await Assert.That(go.Succeeded).IsTrue().Because(go.Message ?? "");
        await Assert.That(simulator.FindInstance("producer", run.InstanceId!)!.Stage).IsEqualTo("Published");
        await Assert.That(simulator.FindInstance("consumer", tracker.InstanceId!)!.Properties["ClosedBy"]).IsEqualTo("alice");
    }

    private const string StagedProducer = """
        domain Producer
        uses sqlite

        Run: internal entity key(Id) {
          Id: Text
          Draft: stage {
            Publish: internal action { transition to Published }
          }
          Published: stage { }
        }
        """;

    [Test]
    public async Task Simulator_CreationFiresOnlyWhenInitialStageIsSubscribed() {
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var compiled = CompileDocs(("producer.poly", StagedProducer), ("consumer.poly", consumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var tracker = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "t1", ["runId"] = "r1" });
        await Assert.That(run.Succeeded && tracker.Succeeded).IsTrue();
        await Assert.That(simulator.RecordedSubscriptionFacts).IsEmpty();
        await Assert.That(BoolProperty(simulator, "consumer", tracker.InstanceId!, "flag")).IsFalse();
        var publish = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(publish.Succeeded).IsTrue().Because(publish.Message ?? "");
        await Assert.That(publish.SubscriptionDeliveries.Count).IsEqualTo(1);
        await Assert.That(BoolProperty(simulator, "consumer", tracker.InstanceId!, "flag")).IsTrue();

        const string initialConsumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Draft { assign flag to true }
            }
            """;
        var compiledInitial = CompileDocs(("producer.poly", StagedProducer), ("consumer.poly", initialConsumer));
        var initialSimulator = new WorkspaceSimulator(compiledInitial);
        var initialTracker = initialSimulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "t2", ["runId"] = "r2" });
        var initialRun = initialSimulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r2" });
        await Assert.That(initialRun.Succeeded && initialTracker.Succeeded).IsTrue().Because($"{initialRun.Message} | {initialTracker.Message}");
        await Assert.That(initialSimulator.RecordedSubscriptionFacts.Count).IsEqualTo(1);
        await Assert.That(BoolProperty(initialSimulator, "consumer", initialTracker.InstanceId!, "flag")).IsTrue();
    }

    [Test]
    public async Task Simulator_OptionalRelationshipNullIsNoOp_AndRequiredKeyEmptyFailsClearly() {
        const string optionalConsumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var compiled = CompileDocs(("producer.poly", Producer), ("consumer.poly", optionalConsumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var tracker = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "t1" });
        await Assert.That(run.Succeeded && tracker.Succeeded).IsTrue();
        await Assert.That(tracker.Succeeded).IsTrue().Because(tracker.Message ?? "");
        var publish = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(publish.Succeeded).IsTrue().Because(publish.Message ?? "");
        await Assert.That(publish.SubscriptionDeliveries.Count).IsEqualTo(1);
        await Assert.That(publish.SubscriptionDeliveries.Single().Succeeded).IsTrue();
        await Assert.That(publish.SubscriptionDeliveries.Single().InstanceId).IsNull();
        await Assert.That(BoolProperty(simulator, "consumer", tracker.InstanceId!, "flag")).IsFalse();

        const string requiredConsumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var requiredCompiled = CompileDocs(("producer.poly", Producer), ("consumer.poly", requiredConsumer));
        var requiredSimulator = new WorkspaceSimulator(requiredCompiled);
        var emptyRun = requiredSimulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "" });
        await Assert.That(emptyRun.Succeeded).IsTrue().Because(emptyRun.Message ?? "");
        var requiredTracker = requiredSimulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "t1", ["runId"] = "r1" });
        await Assert.That(requiredTracker.Succeeded).IsTrue();
        var failed = requiredSimulator.Invoke("producer", emptyRun.InstanceId!, "Publish");
        await Assert.That(failed.Succeeded).IsFalse();
        await Assert.That(failed.Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Required);
    }

    [Test]
    public async Task Simulator_FailingSubscriberRollsBackProducerAndEarlierSubscriber() {
        const string gateDomain = """
            domain Guards
            uses sqlite

            Gate: internal entity key(Id) {
              Id: Text
              Allowed: Boolean default(false)
              Block: internal action require Allowed { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer
            uses guards

            FirstTracker: entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            Zapper: entity key(Id) {
              Id: Text
              run: Run optional
              gate: Gate optional
              when run Published { invoke gate.Block }
            }
            """;
        var compiled = CompileDocs(("producer.poly", Producer), ("guards.poly", gateDomain), ("consumer.poly", consumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var gate = simulator.Create("guards", "Gate", new Dictionary<string, object?> { ["Id"] = "g1" });
        var first = simulator.Create("consumer", "FirstTracker", new Dictionary<string, object?> { ["Id"] = "f1", ["runId"] = "r1" });
        var zapper = simulator.Create("consumer", "Zapper", new Dictionary<string, object?> { ["Id"] = "z1", ["runId"] = "r1", ["gateId"] = "g1" });
        await Assert.That(run.Succeeded && gate.Succeeded && first.Succeeded && zapper.Succeeded).IsTrue();
        var publish = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(publish.Succeeded).IsFalse();
        await Assert.That(publish.Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Policy);
        await Assert.That(simulator.FindInstance("producer", run.InstanceId!)!.Stage).IsEqualTo("Draft");
        await Assert.That(BoolProperty(simulator, "consumer", first.InstanceId!, "flag")).IsFalse();
    }

    [Test]
    public async Task Simulator_ReceiversAreOrderedByOrdinalRouteKey() {
        const string logDomain = """
            domain Log
            uses sqlite

            Log: internal entity key(Id) {
              Id: Text
              Last: Text default("")
              Write: internal action (value: Text) { assign Last to value }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer
            uses log

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              log: Log optional
              when run Published { invoke log.Write(value: Id) }
            }
            """;
        var compiled = CompileDocs(("producer.poly", Producer), ("log.poly", logDomain), ("consumer.poly", consumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var log = simulator.Create("log", "Log", new Dictionary<string, object?> { ["Id"] = "l1" });
        var b = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "b", ["runId"] = "r1", ["logId"] = "l1" });
        var a = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "a", ["runId"] = "r1", ["logId"] = "l1" });
        await Assert.That(run.Succeeded && log.Succeeded && a.Succeeded && b.Succeeded).IsTrue();
        var publish = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(publish.Succeeded).IsTrue().Because(publish.Message ?? "");
        await Assert.That(Convert.ToString(simulator.FindInstance("log", log.InstanceId!)!.Properties["Last"])).IsEqualTo("b");
    }

    [Test]
    public async Task Simulator_DeferredRelay_QueuesUntilDrainAndExpandsReceivers() {
        var compiled = Compile();
        var simulator = new WorkspaceSimulator(compiled);
        simulator.DeliveryMode = WorkspaceDeliveryMode.DeferredExternalRelay;
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var first = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "t1", ["runId"] = "r1" });
        var second = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "t2", ["runId"] = "r1" });
        await Assert.That(run.Succeeded && first.Succeeded && second.Succeeded).IsTrue();
        var publish = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(publish.Succeeded).IsTrue().Because(publish.Message ?? "");
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(1);
        await Assert.That(BoolProperty(simulator, "consumer", first.InstanceId!, "draftRecorded")).IsFalse();
        await Assert.That(BoolProperty(simulator, "consumer", second.InstanceId!, "draftRecorded")).IsFalse();
        simulator.Drain();
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(0);
        await Assert.That(simulator.SubscriptionDeliveries.Count).IsEqualTo(2);
        await Assert.That(simulator.SubscriptionDeliveries.All(d => d.Succeeded)).IsTrue();
        await Assert.That(BoolProperty(simulator, "consumer", first.InstanceId!, "draftRecorded")).IsTrue();
        await Assert.That(BoolProperty(simulator, "consumer", second.InstanceId!, "draftRecorded")).IsTrue();
    }

    [Test]
    public async Task HostSubscriptionAdapter_FailingSubscriberRollsBackProducerAndEarlierSubscriber() {
        const string gateDomain = """
            domain Guards
            uses sqlite

            Gate: internal entity key(Id) {
              Id: Text
              Allowed: Boolean default(false)
              Block: internal action require Allowed { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer
            uses guards

            FirstTracker: entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            Zapper: entity key(Id) {
              Id: Text
              run: Run optional
              gate: Gate optional
              when run Published { invoke gate.Block }
            }
            """;
        var compiled = CompileDocs(("producer.poly", Producer), ("guards.poly", gateDomain), ("consumer.poly", consumer));
        const string probe = """
            using System;
            using System.Linq;
            using System.Reflection;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Infrastructure;
            using Poly.Generated.Host;
            using Poly.Runtime;
            using Producer;
            using Consumer;
            using Guards;

            namespace SubscriptionProbe;
            public static class Probe
            {
                private static void ExecuteScript(SqliteConnection connection, string script)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = script;
                    command.ExecuteNonQuery();
                }

                private static string ExecuteFail()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    var gateOptions = new DbContextOptionsBuilder<GuardsDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new GuardsDbContext(gateOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    using (var producerDb = new ProducerDbContext(producerOptions))
                    using (var consumerDb = new ConsumerDbContext(consumerOptions))
                    using (var gateDb = new GuardsDbContext(gateOptions))
                    {
                        var run = Run.Create(id: "r1").Value;
                        producerDb.Runs.Add(run);
                        var gate = Guards.Gate.Create(id: "g1").Value;
                        gateDb.Gates.Add(gate);
                        var first = FirstTracker.Create(id: "f1", runId: "r1").Value;
                        consumerDb.FirstTrackers.Add(first);
                        var zapper = Zapper.Create(id: "z1", runId: "r1", gateId: "g1").Value;
                        consumerDb.Zappers.Add(zapper);
                        producerDb.SaveChanges();
                        consumerDb.SaveChanges();
                        gateDb.SaveChanges();
                    }

                    var assembly = typeof(FirstTracker).Assembly;
                    var guardAccessType = assembly.GetType("Poly.Generated.Host.GuardsGateAccessAdapter")!;
                    var guardAccess = Activator.CreateInstance(guardAccessType, gateOptions)!;
                    var adapters = assembly.GetTypes()
                        .Where(type => type.Namespace == "Poly.Generated.Host" && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal))
                        .Select(type => {
                            var ctor = type.GetConstructors()
                                .Where(candidate => candidate.GetParameters().FirstOrDefault()?.ParameterType == typeof(DbContextOptions<ConsumerDbContext>))
                                .OrderByDescending(candidate => candidate.GetParameters().Length)
                                .First();
                            var args = ctor.GetParameters().Select(parameter =>
                                parameter.ParameterType == typeof(DbContextOptions<ConsumerDbContext>)
                                    ? (object)consumerOptions
                                    : parameter.ParameterType.IsInstanceOfType(guardAccess)
                                        ? guardAccess
                                        : parameter.HasDefaultValue ? parameter.DefaultValue : null).ToArray();
                            return ctor.Invoke(args);
                        })
                        .ToList();
                    using (var producerDb = new ProducerDbContext(producerOptions))
                    {
                        var ctor = typeof(RunActions).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
                        var args = ctor.GetParameters().Select(parameter =>
                            parameter.ParameterType == typeof(ProducerDbContext)
                                ? (object)producerDb
                                : adapters.Single(adapter => parameter.ParameterType.IsInstanceOfType(adapter))).ToArray();
                        var actions = (RunActions)ctor.Invoke(args);
                        var publish = actions.PublishAsync("r1").GetAwaiter().GetResult();
                        if (publish.IsSuccess)
                            return "publish should have failed";
                        if (publish.Error?.Kind != DomainFailureKind.Policy)
                            return "wrong failure kind: " + publish.Error?.Kind;
                    }
                    using (var verifyProducer = new ProducerDbContext(producerOptions))
                    using (var verifyConsumer = new ConsumerDbContext(consumerOptions))
                    {
                        if (verifyProducer.Set<Run>().Single().CurrentStage.ToString() != "Draft")
                            return "producer was not rolled back";
                        if (verifyConsumer.Set<FirstTracker>().Single().Flag)
                            return "earlier subscriber was not rolled back";
                    }
                    return "ok";
                }

                public static string Execute() => ExecuteFail();
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var result = assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null) as string;
        await Assert.That(result).IsEqualTo("ok");
    }

    [Test]
    public async Task Simulator_NestedCrossDomainStageSubscription_ContinuesDepthFirst() {
        const string midDomain = """
            domain Mid
            uses sqlite
            uses producer

            Mid: internal entity key(Id) {
              Id: Text
              run: Run optional
              Draft: stage {
                when run Published { transition to Observed }
              }
              Observed: stage { }
            }
            """;
        const string leafDomain = """
            domain Leaf
            uses sqlite
            uses mid

            Leaf: entity key(Id) {
              Id: Text
              mid: Mid optional
              flag: Boolean default(false)
              when mid Observed { assign flag to true }
            }
            """;
        var compiled = CompileDocs(("producer.poly", Producer), ("mid.poly", midDomain), ("leaf.poly", leafDomain));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var mid = simulator.Create("mid", "Mid", new Dictionary<string, object?> { ["Id"] = "m1", ["runId"] = "r1" });
        var leaf = simulator.Create("leaf", "Leaf", new Dictionary<string, object?> { ["Id"] = "l1", ["midId"] = "m1" });
        await Assert.That(run.Succeeded && mid.Succeeded && leaf.Succeeded).IsTrue()
            .Because($"{run.Message} | {mid.Message} | {leaf.Message}");
        var publish = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(publish.Succeeded).IsTrue().Because(publish.Message ?? "");
        await Assert.That(simulator.FindInstance("mid", mid.InstanceId!)!.Stage).IsEqualTo("Observed");
        await Assert.That(BoolProperty(simulator, "leaf", leaf.InstanceId!, "flag")).IsTrue();
        await Assert.That(simulator.SubscriptionDeliveries.Count).IsEqualTo(2);
    }

    private const string TerminatingCycle = """
        domain Cycle
        uses sqlite

        A: entity key(Id) {
          Id: Text
          b: B optional
          One: stage {
            Trigger: action { transition to Two }
            when b Two { transition to Two }
          }
          Two: stage { }
        }

        B: entity key(Id) {
          Id: Text
          a: A optional
          One: stage {
            when a Two { transition to Two }
          }
          Two: stage { }
        }
        """;

    [Test]
    public async Task Simulator_TerminatingCycle_Succeeds() {
        var compiled = CompileDocs(("cycle.poly", TerminatingCycle));
        var simulator = new WorkspaceSimulator(compiled);
        var b = simulator.Create("cycle", "B", new Dictionary<string, object?> { ["Id"] = "b1" });
        var a = simulator.Create("cycle", "A", new Dictionary<string, object?> { ["Id"] = "a1", ["b"] = b.InstanceId });
        await Assert.That(a.Succeeded && b.Succeeded).IsTrue().Because($"{a.Message} | {b.Message}");
        var trigger = simulator.Invoke("cycle", a.InstanceId!, "Trigger");
        await Assert.That(trigger.Succeeded).IsTrue().Because(trigger.Message ?? "");
        await Assert.That(simulator.FindInstance("cycle", a.InstanceId!)!.Stage).IsEqualTo("Two");
        await Assert.That(simulator.FindInstance("cycle", b.InstanceId!)!.Stage).IsEqualTo("Two");
    }

    private const string NonTerminatingCycle = """
        domain Cycle
        uses sqlite

        A: entity key(Id) {
          Id: Text
          b: B optional
          when b One { invoke b.Toggle }
        }

        B: entity key(Id) {
          Id: Text
          Idle: stage {
            Toggle: action { transition to One }
          }
          One: stage { }
        }
        """;

    private const string BackstopCycle = """
        domain Cycle
        uses sqlite

        A: entity key(Id) {
          Id: Text
          b: B optional
          Count: Number default(0)
          when b One {
            if (Count >= 0) {
              assign Count to Count + 1
              invoke b.Toggle
              invoke b.Toggle
            }
          }
        }

        B: entity key(Id) {
          Id: Text
          Idle: stage {
            Toggle: action { transition to One }
          }
          One: stage {
            Toggle: action { transition to Idle }
          }
        }
        """;

    [Test]
    public async Task Compile_ProvablyNonTerminatingCycle_IsRefusedWithPositionedDiagnostic() {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("cycle.poly", NonTerminatingCycle)]);
        await Assert.That(compiled.Succeeded).IsFalse();
        var diagnostic = compiled.Documents.Single().Diagnostics
            .SingleOrDefault(d => d.Code == Poly.DomainModeling.Analysis.DomainModelDiagnosticCodes.SubscriptionNonTerminatingCycle);
        await Assert.That(diagnostic).IsNotNull();
        await Assert.That(diagnostic!.IsError).IsTrue();
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Message).Contains("non-terminating");
    }

    [Test]
    public async Task Simulator_GuardedBackstopCycle_ExceedsBackstopAndRollsBack() {
        var compiled = CompileDocs(("cycle.poly", BackstopCycle));
        var simulator = new WorkspaceSimulator(compiled);
        var b = simulator.Create("cycle", "B", new Dictionary<string, object?> { ["Id"] = "b1" });
        var a = simulator.Create("cycle", "A", new Dictionary<string, object?> { ["Id"] = "a1", ["b"] = b.InstanceId });
        await Assert.That(a.Succeeded && b.Succeeded).IsTrue().Because($"{a.Message} | {b.Message}");
        var toggle = simulator.Invoke("cycle", b.InstanceId!, "Toggle");
        await Assert.That(toggle.Succeeded).IsFalse();
        await Assert.That(toggle.Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Cascade);
        await Assert.That(toggle.Message ?? "").Contains("subscription cycle limit");
        await Assert.That(Convert.ToInt64(simulator.FindInstance("cycle", a.InstanceId!)!.Properties["Count"])).IsEqualTo(0L);
        await Assert.That(simulator.FindInstance("cycle", b.InstanceId!)!.Stage).IsEqualTo("Idle");
    }

    private const string ConditionalCycle = """
        domain Cycle
        uses sqlite

        A: entity key(Id) {
          Id: Text
          b: B optional
          Count: Number default(0)
          when b One {
            if (Count < 2) {
              assign Count to Count + 1
              invoke b.Toggle
              invoke b.Toggle
            }
          }
        }

        B: entity key(Id) {
          Id: Text
          Idle: stage {
            Toggle: action { transition to One }
          }
          One: stage {
            Toggle: action { transition to Idle }
          }
        }
        """;

    [Test]
    public async Task Simulator_ConditionalCycle_StopsThroughGuardAndSucceeds() {
        var compiled = CompileDocs(("cycle.poly", ConditionalCycle));
        var simulator = new WorkspaceSimulator(compiled);
        var b = simulator.Create("cycle", "B", new Dictionary<string, object?> { ["Id"] = "b1" });
        var a = simulator.Create("cycle", "A", new Dictionary<string, object?> { ["Id"] = "a1", ["b"] = b.InstanceId });
        await Assert.That(a.Succeeded && b.Succeeded).IsTrue().Because($"{a.Message} | {b.Message}");
        var toggle = simulator.Invoke("cycle", b.InstanceId!, "Toggle");
        await Assert.That(toggle.Succeeded).IsTrue().Because(toggle.Message ?? "");
        await Assert.That(Convert.ToInt64(simulator.FindInstance("cycle", a.InstanceId!)!.Properties["Count"])).IsEqualTo(2L);
    }

    [Test]
    public async Task Simulator_DeferredRelay_HopCapDeadLettersLoudly() {
        const int domainCount = 67;
        var documents = new List<(string File, string Source)> {
            ("d0.poly", """
                domain D0
                uses sqlite

                E0: internal entity key(Id) {
                  Id: Text length(1, 64)
                  Draft: stage {
                    Fire: internal action { transition to Observed }
                  }
                  Observed: stage { }
                }
                """),
        };
        for (var index = 1; index < domainCount; index++) {
            var vendor = index % 2 == 0 ? "sqlite" : "sqlserver";
            documents.Add(($"d{index}.poly", $$"""
                domain D{{index}}
                uses {{vendor}}
                uses d{{index - 1}}

                E{{index}}: public entity key(Id) {
                  Id: Text length(1, 64)
                  prev: E{{index - 1}} optional
                  Idle: stage { }
                  Observed: stage { }
                  when prev Observed { transition to Observed }
                }
                """));
        }
        var compiled = CompileDocs([.. documents]);
        var simulator = new WorkspaceSimulator(compiled);
        simulator.DeliveryMode = WorkspaceDeliveryMode.DeferredExternalRelay;
        var previousId = "";
        var firstInstanceId = "";
        for (var index = 0; index < domainCount; index++) {
            var properties = new Dictionary<string, object?> { ["Id"] = $"e{index}" };
            if (index > 0)
                properties["prevId"] = previousId;
            var created = simulator.Create($"d{index}", $"E{index}", properties);
            await Assert.That(created.Succeeded).IsTrue().Because(created.Message ?? "");
            if (index == 0)
                firstInstanceId = created.InstanceId!;
            previousId = $"e{index}";
        }
        var fire = simulator.Invoke("d0", firstInstanceId, "Fire");
        await Assert.That(fire.Succeeded).IsTrue().Because(fire.Message ?? "");
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(1);
        simulator.Drain();
        await Assert.That(simulator.DeadLetteredSubscriptionFacts.Count).IsGreaterThanOrEqualTo(1);
        await Assert.That(simulator.SubscriptionDeliveries.Any(d =>
            !d.Succeeded && d.Failure?.Kind == Poly.DomainModeling.Lowering.FailureKind.Cascade
            && (d.Message ?? "").Contains("hop limit"))).IsTrue();
    }

    [Test]
    public async Task HostSubscriptionAdapter_CarriedDateTimeIsNormalizedToUtc() {
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              At: DateTime
              Draft: stage {
                Touch: internal action { transition to Touched }
              }
              Touched: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              SeenAt: DateTime
              when run Touched as r { assign SeenAt to r At }
            }
            """;
        var compiled = CompileDocs(("producer.poly", producer), ("consumer.poly", consumer));
        const string probe = """
            using System;
            using System.Linq;
            using System.Threading;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Storage;
            using Poly.Generated.Host;
            using Poly.Runtime;
            using Producer;
            using Consumer;

            namespace SubscriptionProbe;
            public static class Probe
            {
                private static void ExecuteScript(SqliteConnection connection, string script)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = script;
                    command.ExecuteNonQuery();
                }

                public static string Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    var initial = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        var tracker = Tracker.Create(id: "t1", runId: "r1", seenAt: initial);
                        if (!tracker.IsSuccess) return "seed failed: " + tracker.ErrorMessage;
                        seed.Trackers.Add(tracker.Value);
                        seed.SaveChanges();
                    }
                    var local = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local);
                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        using var transaction = db.Database.BeginTransaction();
                        using var scope = WorkspaceTransactionScope.Enter(transaction.GetDbTransaction());
                        using var dbScope = WorkspaceDbContextScope.Enter(db);
                        var adapter = new TrackerRunTouchedSubscriberAdapter(consumerOptions);
                        var result = adapter.HandleAsync("r1", 1L, local, CancellationToken.None).GetAwaiter().GetResult();
                        if (!result.IsSuccess)
                            return "handle failed: " + result.Error?.Kind + " " + result.ErrorMessage;
                        transaction.Commit();
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var row = verify.Trackers.Single();
                        var expected = local.ToUniversalTime();
                        if (row.SeenAt.Kind != DateTimeKind.Utc)
                            return "kind=" + row.SeenAt.Kind;
                        if (row.SeenAt != expected)
                            return "value mismatch";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var result = assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null) as string;
        await Assert.That(result).IsEqualTo("ok");
    }

    private static string RunEmptyKeyProbe(WorkspaceCompileResult compiled) {
        const string probe = """
            using System;
            using System.Linq;
            using System.Threading;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Storage;
            using Poly.Runtime;
            using Producer;
            using Consumer;

            namespace SubscriptionProbe;
            public static class Probe
            {
                public static string Execute()
                {
                    var assembly = typeof(Producer.RunActions).Assembly;
                    var adapterType = assembly.GetTypes().Single(type =>
                        type.Namespace == "Poly.Generated.Host" && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal));
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        setup.Database.EnsureCreated();
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        // An empty receiver key row must not match the empty producer key.
                        var tracker = Tracker.Create(id: "t1", runId: "");
                        if (!tracker.IsSuccess) return "seed failed: " + tracker.ErrorMessage;
                        seed.Trackers.Add(tracker.Value);
                        seed.SaveChanges();
                    }
                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        using var transaction = db.Database.BeginTransaction();
                        using var scope = WorkspaceTransactionScope.Enter(transaction.GetDbTransaction());
                        var adapter = (ITrackerRunPublishedSubscriber)Activator.CreateInstance(adapterType, consumerOptions)!;
                        var result = adapter.HandleAsync("", 0, CancellationToken.None).GetAwaiter().GetResult();
                        if (!result.IsSuccess) return result.Error!.Kind.ToString();
                        transaction.Commit();
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var row = verify.Trackers.Single();
                        if (row.Flag) return "matched empty receiver key";
                    }
                    return "success";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        return assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null) as string ?? "";
    }

    [Test]
    public async Task HostSubscriptionAdapter_OptionalRelationshipEmptyKeyIsNoOp() {
        const string optionalConsumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var compiled = CompileDocs(("producer.poly", Producer), ("consumer.poly", optionalConsumer));
        await Assert.That(RunEmptyKeyProbe(compiled)).IsEqualTo("success");
    }

    [Test]
    public async Task HostSubscriptionAdapter_ConditionalCycle_StopsThroughGuardAndSucceeds() {
        var compiled = CompileDocs(("cycle.poly", ConditionalCycle));
        const string probe = """
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Cycle;
            using Poly.Generated.Host;

            namespace SubscriptionProbe;
            public static class Probe
            {
                private static void ExecuteScript(SqliteConnection connection, string script)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = script;
                    command.ExecuteNonQuery();
                }

                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var options = new DbContextOptionsBuilder<CycleDbContext>().UseSqlite(connection).Options;
                    using (var setup = new CycleDbContext(options))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    using (var db = new CycleDbContext(options))
                    {
                        var bActions = new BActions(db);
                        var aActions = new AActions(db);
                        var b = await bActions.CreateAsync("b1");
                        if (!b.IsSuccess) return "create b failed: " + b.ErrorMessage;
                        var a = await aActions.CreateAsync("a1", "b1", null);
                        if (!a.IsSuccess) return "create a failed: " + a.ErrorMessage;
                        var toggle = await bActions.ToggleAsync("b1");
                        if (!toggle.IsSuccess)
                            return "toggle failed: " + toggle.Error?.Kind + " " + toggle.ErrorMessage;
                    }
                    using (var verify = new CycleDbContext(options))
                        return verify.As.Single().Count == 2L ? "ok" : "a.count=" + verify.As.Single().Count;
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var task = (Task<string>)assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null)!;
        await Assert.That(await task).IsEqualTo("ok");
    }

    [Test]
    public async Task HostSubscriptionAdapter_GuardedBackstopCycle_ExceedsBackstopAndRollsBack() {
        var compiled = CompileDocs(("cycle.poly", BackstopCycle));
        const string probe = """
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Cycle;
            using Poly.Generated.Host;
            using Poly.Runtime;

            namespace SubscriptionProbe;
            public static class Probe
            {
                private static void ExecuteScript(SqliteConnection connection, string script)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = script;
                    command.ExecuteNonQuery();
                }

                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var options = new DbContextOptionsBuilder<CycleDbContext>().UseSqlite(connection).Options;
                    using (var setup = new CycleDbContext(options))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    using (var db = new CycleDbContext(options))
                    {
                        var bActions = new BActions(db);
                        var aActions = new AActions(db);
                        var b = await bActions.CreateAsync("b1");
                        if (!b.IsSuccess) return "create b failed: " + b.ErrorMessage;
                        var a = await aActions.CreateAsync("a1", "b1", null);
                        if (!a.IsSuccess) return "create a failed: " + a.ErrorMessage;
                        var toggle = await bActions.ToggleAsync("b1");
                        if (toggle.IsSuccess)
                            return "toggle should have failed";
                        if (toggle.Error?.Kind != DomainFailureKind.Cascade)
                            return "wrong failure kind: " + toggle.Error?.Kind;
                        if (!(toggle.Error?.Message ?? "").Contains("subscription cycle limit"))
                            return "wrong failure message: " + toggle.Error?.Message;
                    }
                    using (var verify = new CycleDbContext(options))
                    {
                        if (verify.As.Single().Count != 0L)
                            return "a.count=" + verify.As.Single().Count;
                        if (verify.Bs.Single().CurrentStage.ToString() != "Idle")
                            return "b.stage=" + verify.Bs.Single().CurrentStage;
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var task = (Task<string>)assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null)!;
        await Assert.That(await task).IsEqualTo("ok");
    }

    [Test]
    public async Task HostSubscriptionAdapter_CreationInSubscribedInitialStage_FiresConsumer() {
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Draft { assign flag to true }
            }
            """;
        var compiled = CompileDocs(("producer.poly", StagedProducer), ("consumer.poly", consumer));
        const string probe = """
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Host;
            using Producer;
            using Consumer;

            namespace SubscriptionProbe;
            public static class Probe
            {
                private static void ExecuteScript(SqliteConnection connection, string script)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = script;
                    command.ExecuteNonQuery();
                }

                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    using (var consumerDb = new ConsumerDbContext(consumerOptions))
                    {
                        var tracker = await new TrackerActions(consumerDb).CreateAsync("t1", "r1", false);
                        if (!tracker.IsSuccess) return "create tracker failed: " + tracker.ErrorMessage;
                    }
                    var adapter = new TrackerRunDraftSubscriberAdapter(consumerOptions);
                    using (var producerDb = new ProducerDbContext(producerOptions))
                    {
                        var run = await new RunActions(producerDb, adapter).CreateAsync("r1");
                        if (!run.IsSuccess) return "create run failed: " + run.Error?.Kind + " " + run.ErrorMessage;
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                        return verify.Trackers.Single().Flag ? "ok" : "consumer did not fire";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var task = (Task<string>)assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null)!;
        await Assert.That(await task).IsEqualTo("ok");
    }

    [Test]
    public async Task HostSubscriptionAdapter_CreationInUnsubscribedStage_DoesNotFireConsumer() {
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var compiled = CompileDocs(("producer.poly", StagedProducer), ("consumer.poly", consumer));
        const string probe = """
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Host;
            using Producer;
            using Consumer;

            namespace SubscriptionProbe;
            public static class Probe
            {
                private static void ExecuteScript(SqliteConnection connection, string script)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = script;
                    command.ExecuteNonQuery();
                }

                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    using (var consumerDb = new ConsumerDbContext(consumerOptions))
                    {
                        var tracker = await new TrackerActions(consumerDb).CreateAsync("t1", "r1", false);
                        if (!tracker.IsSuccess) return "create tracker failed: " + tracker.ErrorMessage;
                    }
                    using (var producerDb = new ProducerDbContext(producerOptions))
                    {
                        var run = await new RunActions(producerDb).CreateAsync("r1");
                        if (!run.IsSuccess) return "create run failed: " + run.Error?.Kind + " " + run.ErrorMessage;
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                        return verify.Trackers.Single().Flag ? "consumer fired in unsubscribed stage" : "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var task = (Task<string>)assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null)!;
        await Assert.That(await task).IsEqualTo("ok");
    }

    [Test]
    public async Task HostSubscriptionAdapter_SubscriptionWriteEnforcesStageRequire_AndSimulatorAgrees() {
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Touch: internal action { transition to Touched }
              }
              Touched: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              flagged: Boolean default(false)
              NotFlagged: policy { flagged is false }
              Open: stage require NotFlagged { }
              when run Touched { assign flagged to true }
            }
            """;
        var compiled = CompileDocs(("producer.poly", producer), ("consumer.poly", consumer));

        var simulator = new WorkspaceSimulator(compiled);
        var simRun = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var simTracker = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "t1", ["runId"] = "r1" });
        await Assert.That(simRun.Succeeded && simTracker.Succeeded).IsTrue().Because($"{simRun.Message} | {simTracker.Message}");
        var simTouch = simulator.Invoke("producer", simRun.InstanceId!, "Touch");
        await Assert.That(simTouch.Succeeded).IsFalse();
        await Assert.That(simTouch.Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Policy);
        await Assert.That(BoolProperty(simulator, "consumer", simTracker.InstanceId!, "flagged")).IsFalse();

        const string probe = """
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Host;
            using Poly.Runtime;
            using Producer;
            using Consumer;

            namespace SubscriptionProbe;
            public static class Probe
            {
                private static void ExecuteScript(SqliteConnection connection, string script)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = script;
                    command.ExecuteNonQuery();
                }

                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    using (var producerDb = new ProducerDbContext(producerOptions))
                    using (var consumerDb = new ConsumerDbContext(consumerOptions))
                    {
                        var run = await new RunActions(producerDb).CreateAsync("r1");
                        if (!run.IsSuccess) return "create run failed: " + run.ErrorMessage;
                        var tracker = await new TrackerActions(consumerDb).CreateAsync("t1", "r1", false);
                        if (!tracker.IsSuccess) return "create tracker failed: " + tracker.Error?.Kind + " " + tracker.ErrorMessage;
                    }
                    var adapter = new TrackerRunTouchedSubscriberAdapter(consumerOptions);
                    using (var producerDb = new ProducerDbContext(producerOptions))
                    {
                        var touch = await new RunActions(producerDb, adapter).TouchAsync("r1");
                        if (touch.IsSuccess) return "touch should have failed";
                        if (touch.Error?.Kind != DomainFailureKind.Policy)
                            return "wrong failure kind: " + touch.Error?.Kind;
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                        return verify.Trackers.Single().Flagged ? "subscriber was not rolled back" : "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var task = (Task<string>)assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null)!;
        await Assert.That(await task).IsEqualTo("ok");
    }

    [Test]
    public async Task SubscriptionVersion_StageEntryBumpsAndPersistsAcrossReload() {
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Go: internal action { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              seen: Number default(0)
              publishedSeen: Boolean default(false)
              when run Published { assign seen to seen + 1 }
            }
            """;
        var compiled = CompileDocs(("producer.poly", producer), ("consumer.poly", consumer));

        var simulator = new WorkspaceSimulator(compiled);
        var simRun = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var simTracker = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> { ["Id"] = "t1", ["runId"] = "r1" });
        await Assert.That(simRun.Succeeded && simTracker.Succeeded).IsTrue().Because($"{simRun.Message} | {simTracker.Message}");
        var simGo = simulator.Invoke("producer", simRun.InstanceId!, "Go");
        await Assert.That(simGo.Succeeded).IsTrue().Because(simGo.Message ?? "");
        await Assert.That(simGo.SubscriptionFacts.Count).IsEqualTo(1);
        await Assert.That(simGo.SubscriptionFacts.All(fact => fact.Version == 1L && fact.ObservableKind == "Stage")).IsTrue();
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", simTracker.InstanceId!)!.Properties["seen"])).IsEqualTo(1L);

        const string probe = """
            using System;
            using System.Linq;
            using System.Reflection;
            using System.Threading.Tasks;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Host;
            using Producer;
            using Consumer;

            namespace SubscriptionProbe;
            public static class Probe
            {
                private static void ExecuteScript(SqliteConnection connection, string script)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = script;
                    command.ExecuteNonQuery();
                }

                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    using (var consumerDb = new ConsumerDbContext(consumerOptions))
                    {
                        var tracker = await new TrackerActions(consumerDb).CreateAsync("t1", "r1", 0, false);
                        if (!tracker.IsSuccess) return "create tracker failed: " + tracker.ErrorMessage;
                    }
                    var assembly = typeof(RunActions).Assembly;
                    var adapters = assembly.GetTypes()
                        .Where(type => type.Namespace == "Poly.Generated.Host" && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal))
                        .Select(type => Activator.CreateInstance(type, consumerOptions)!)
                        .ToList();
                    using (var producerDb = new ProducerDbContext(producerOptions))
                    {
                        var ctor = typeof(RunActions).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
                        var args = ctor.GetParameters().Select(parameter =>
                            parameter.ParameterType == typeof(ProducerDbContext)
                                ? (object)producerDb
                                : adapters.Single(adapter => parameter.ParameterType.IsInstanceOfType(adapter))).ToArray();
                        var actions = (RunActions)ctor.Invoke(args);
                        var created = await actions.CreateAsync("r1");
                        if (!created.IsSuccess) return "create run failed: " + created.ErrorMessage;
                        var go = await actions.GoAsync("r1");
                        if (!go.IsSuccess) return "go failed: " + go.Error?.Kind + " " + go.ErrorMessage;
                    }
                    using (var verifyConsumer = new ConsumerDbContext(consumerOptions))
                    {
                        var tracker = verifyConsumer.Trackers.Single();
                        if (tracker.Seen != 1L)
                            return "consumer state mismatch";
                    }
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT SubscriptionVersion FROM Runs";
                    var version = Convert.ToInt64(command.ExecuteScalar());
                    return version == 1L ? "ok" : "version=" + version;
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var task = (Task<string>)assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null)!;
        await Assert.That(await task).IsEqualTo("ok");
    }

    [Test]
    public async Task HostSubscriptionAdapter_NestedCrossDomainStageSubscription_ContinuesDepthFirst() {
        const string midDomain = """
            domain Mid
            uses sqlite
            uses producer

            Mid: internal entity key(Id) {
              Id: Text
              run: Run optional
              Draft: stage {
                when run Published { transition to Observed }
              }
              Observed: stage { }
            }
            """;
        const string leafDomain = """
            domain Leaf
            uses sqlite
            uses mid

            LeafTracker: entity key(Id) {
              Id: Text
              mid: Mid optional
              flag: Boolean default(false)
              when mid Observed { assign flag to true }
            }
            """;
        var compiled = CompileDocs(("producer.poly", Producer), ("mid.poly", midDomain), ("leaf.poly", leafDomain));
        const string probe = """
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Host;
            using Producer;
            using Mid;
            using Leaf;

            namespace SubscriptionProbe;
            public static class Probe
            {
                private static void ExecuteScript(SqliteConnection connection, string script)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = script;
                    command.ExecuteNonQuery();
                }

                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    var midOptions = new DbContextOptionsBuilder<MidDbContext>().UseSqlite(connection).Options;
                    var leafOptions = new DbContextOptionsBuilder<LeafDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new MidDbContext(midOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new LeafDbContext(leafOptions))
                        ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    var leafAdapter = new LeafTrackerMidObservedSubscriberAdapter(leafOptions);
                    var midAdapter = new MidDraftRunPublishedSubscriberAdapter(midOptions, leafAdapter);
                    using (var producerDb = new ProducerDbContext(producerOptions))
                    using (var midDb = new MidDbContext(midOptions))
                    using (var leafDb = new LeafDbContext(leafOptions))
                    {
                        var run = await new RunActions(producerDb, midAdapter).CreateAsync("r1");
                        if (!run.IsSuccess) return "create run failed: " + run.ErrorMessage;
                        var mid = await new MidActions(midDb, leafAdapter).CreateAsync("m1", "r1");
                        if (!mid.IsSuccess) return "create mid failed: " + mid.ErrorMessage;
                        var leaf = await new LeafTrackerActions(leafDb).CreateAsync("l1", "m1", false);
                        if (!leaf.IsSuccess) return "create leaf failed: " + leaf.ErrorMessage;
                    }
                    using (var producerDb = new ProducerDbContext(producerOptions))
                    {
                        var publish = await new RunActions(producerDb, midAdapter).PublishAsync("r1");
                        if (!publish.IsSuccess)
                            return "publish failed: " + publish.Error?.Kind + " " + publish.ErrorMessage;
                    }
                    using (var verifyMid = new MidDbContext(midOptions))
                    using (var verifyLeaf = new LeafDbContext(leafOptions))
                    {
                        if (verifyMid.Mids.Single().CurrentStage.ToString() != "Observed")
                            return "mid stage=" + verifyMid.Mids.Single().CurrentStage;
                        if (!verifyLeaf.LeafTrackers.Single().Flag)
                            return "leaf did not fire";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var task = (Task<string>)assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null)!;
        await Assert.That(await task).IsEqualTo("ok");
    }

    [Test]
    public async Task Workspace_SameDomainStageSubscription_EmitsNoDeadPublicHandlerOrDuplicateApply() {
        const string authoring = """
            domain Authoring
            uses sqlite

            Document: entity key(Id) {
              Id: Text
              revision: Number default(1)
              proposals: many Proposal
              when proposals Accepted { assign revision to revision + 1 }
            }

            Proposal: entity key(Id) {
              Id: Text
              document: Document via proposals
              Open: stage {
                Accept: action { transition to Accepted }
              }
              Accepted: stage { }
            }
            """;
        var compiled = CompileDocs(("authoring.poly", authoring));
        var (_, files) = CompileWorkspaceAssembly(compiled);
        await Assert.That(files["Authoring/Document.cs"]).DoesNotContain("ApplyDocumentProposalsAccepted");
        await Assert.That(files["Authoring/AuthoringHandlers.cs"]).DoesNotContain("ApplyDocumentProposalsAccepted");
    }

    [Test]
    public async Task ProducerAction_RequiredRelationshipEmptyKeyFailsRequiredBeforeHook() {
        const string requiredConsumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var compiled = CompileDocs(("producer.poly", Producer), ("consumer.poly", requiredConsumer));
        const string probe = """
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Producer;

            namespace SubscriptionProbe;
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        setup.Database.EnsureCreated();
                    using (var seed = new ProducerDbContext(producerOptions))
                    {
                        var created = Run.Create(id: "");
                        if (!created.IsSuccess) return "create failed: " + created.ErrorMessage;
                        seed.Runs.Add(created.Value);
                        seed.SaveChanges();
                    }
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(db);
                        var result = await actions.PublishAsync("");
                        return result.IsSuccess ? "success" : result.Error!.Kind.ToString();
                    }
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var task = (Task<string>)assembly.GetType("SubscriptionProbe.Probe")!.GetMethod("Execute")!.Invoke(null, null)!;
        await Assert.That(await task).IsEqualTo("Required");
    }

    private const string BoundaryProducer = """
        domain Producer
        uses sqlite

        Run: internal entity key(Id) {
          Id: Text
          Title: Text default("")
          Draft: stage {
            Publish: internal action { transition to Published }
          }
          Published: stage {
            Reopen: action { transition to Draft }
          }
        }
        """;

    private const string BoundaryConsumer = """
        domain Consumer
        uses sqlserver
        uses producer

        Tracker: entity key(Id) {
          Id: Text length(1, 64)
          run: Run optional
          flag: Boolean default(false)
          seen: Text length(0, 128) default("")
          when run Published as r {
            assign flag to true
            assign seen to r Title
          }
        }
        """;

    [Test]
    public async Task Simulator_BoundarySubscription_QueuesOutboxAndDrainAppliesCarriedFields() {
        var compiled = CompileDocs(("producer.poly", BoundaryProducer), ("consumer.poly", BoundaryConsumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> {
            ["Id"] = "r1", ["Title"] = "hello",
        });
        var first = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> {
            ["Id"] = "t1", ["runId"] = "r1",
        });
        var second = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> {
            ["Id"] = "t2", ["runId"] = "r1",
        });
        await Assert.That(run.Succeeded && first.Succeeded && second.Succeeded).IsTrue()
            .Because($"{run.Message} | {first.Message} | {second.Message}");

        var publish = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(publish.Succeeded).IsTrue().Because(publish.Message ?? "");
        await Assert.That(publish.SubscriptionDeliveries).IsEmpty();
        await Assert.That(publish.SubscriptionFacts.Single().IsBoundary).IsTrue();
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(1);
        await Assert.That(simulator.FindInstance("producer", run.InstanceId!)!.Stage).IsEqualTo("Published");
        await Assert.That(BoolProperty(simulator, "consumer", first.InstanceId!, "flag")).IsFalse();
        await Assert.That(BoolProperty(simulator, "consumer", second.InstanceId!, "flag")).IsFalse();
        await Assert.That(simulator.SubscriptionDeliveries).IsEmpty();

        var deliveries = simulator.Drain();
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(0);
        await Assert.That(deliveries.Count).IsEqualTo(2);
        await Assert.That(deliveries.All(delivery => delivery.Succeeded)).IsTrue();
        await Assert.That(simulator.FindInstance("producer", run.InstanceId!)!.Stage).IsEqualTo("Published");
        await Assert.That(BoolProperty(simulator, "consumer", first.InstanceId!, "flag")).IsTrue();
        await Assert.That(BoolProperty(simulator, "consumer", second.InstanceId!, "flag")).IsTrue();
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", first.InstanceId!)!.Properties["seen"]))
            .IsEqualTo("hello");
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", second.InstanceId!)!.Properties["seen"]))
            .IsEqualTo("hello");

        // Synchronous mode with nothing pending returns an empty list (parity with the Host);
        // a retry drains nothing and never redelivers an already-applied fact.
        var emptySync = simulator.Drain();
        await Assert.That(emptySync).IsEmpty();
        simulator.DeliveryMode = WorkspaceDeliveryMode.DeferredExternalRelay;
        var retry = simulator.Drain();
        await Assert.That(retry).IsEmpty();
        await Assert.That(simulator.SubscriptionDeliveries.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Simulator_BoundarySubscription_DeliveryFailureRollsBackOnlyConsumer() {
        const string failingConsumer = """
            domain Consumer
            uses sqlserver
            uses producer

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              flag: Boolean default(false)
              Never: policy { not flag }
              Blow: action require Never { }
              when run Published {
                assign flag to true
                invoke Blow
              }
            }
            """;
        var compiled = CompileDocs(("producer.poly", BoundaryProducer), ("consumer.poly", failingConsumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var tracker = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> {
            ["Id"] = "t1", ["runId"] = "r1",
        });
        await Assert.That(run.Succeeded && tracker.Succeeded).IsTrue()
            .Because($"{run.Message} | {tracker.Message}");
        var publish = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(publish.Succeeded).IsTrue().Because(publish.Message ?? "");
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(1);

        var deliveries = simulator.Drain();
        await Assert.That(deliveries.Count).IsEqualTo(1);
        await Assert.That(deliveries[0].Succeeded).IsFalse();
        await Assert.That(deliveries[0].Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Policy);
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(1);
        await Assert.That(simulator.FindInstance("producer", run.InstanceId!)!.Stage).IsEqualTo("Published");
        await Assert.That(BoolProperty(simulator, "consumer", tracker.InstanceId!, "flag")).IsFalse();
    }

    [Test]
    public async Task Simulator_BoundarySubscription_DeliveryFailureKeepsFactPendingAndHoldsBackVersions() {
        const string failingConsumer = """
            domain Consumer
            uses sqlserver
            uses producer

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              Count: Number default(0)
              Blocked: Boolean default(false)
              Allowed: policy { not Blocked }
              Check: action require Allowed { }
              Block: action { assign Blocked to true }
              Unblock: action { assign Blocked to false }
              when run Published {
                assign Count to Count + 1
                invoke Check
              }
            }
            """;
        var compiled = CompileDocs(("producer.poly", BoundaryProducer), ("consumer.poly", failingConsumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var tracker = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> {
            ["Id"] = "t1", ["runId"] = "r1",
        });
        await Assert.That(run.Succeeded && tracker.Succeeded).IsTrue()
            .Because($"{run.Message} | {tracker.Message}");
        var block = simulator.Invoke("consumer", tracker.InstanceId!, "Block");
        await Assert.That(block.Succeeded).IsTrue().Because(block.Message ?? "");
        var first = simulator.Invoke("producer", run.InstanceId!, "Publish");
        var reopen = simulator.Invoke("producer", run.InstanceId!, "Reopen");
        var second = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(first.Succeeded && reopen.Succeeded && second.Succeeded).IsTrue()
            .Because($"{first.Message} | {reopen.Message} | {second.Message}");
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(2);

        var failed = simulator.Drain();
        await Assert.That(failed.Count).IsEqualTo(1);
        await Assert.That(failed[0].Succeeded).IsFalse();
        await Assert.That(failed[0].Version).IsEqualTo(1L);
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(2);
        await Assert.That(simulator.FindInstance("producer", run.InstanceId!)!.Stage).IsEqualTo("Published");
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", tracker.InstanceId!)!.Properties["Count"]))
            .IsEqualTo(0L);

        var unblock = simulator.Invoke("consumer", tracker.InstanceId!, "Unblock");
        await Assert.That(unblock.Succeeded).IsTrue().Because(unblock.Message ?? "");
        var retried = simulator.Drain();
        await Assert.That(retried.Count).IsEqualTo(2);
        await Assert.That(retried.All(delivery => delivery.Succeeded)).IsTrue();
        await Assert.That(retried[0].Version).IsEqualTo(1L);
        await Assert.That(retried[1].Version).IsEqualTo(2L);
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(0);
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", tracker.InstanceId!)!.Properties["Count"]))
            .IsEqualTo(2L);
    }

    [Test]
    public async Task Simulator_BoundarySubscription_DeadLettersFailingFactAtAttemptCapAndReleasesKey() {
        const string failingConsumer = """
            domain Consumer
            uses sqlserver
            uses producer

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              Count: Number default(0)
              Blocked: Boolean default(false)
              Allowed: policy { not Blocked }
              Check: action require Allowed { }
              Block: action { assign Blocked to true }
              Unblock: action { assign Blocked to false }
              when run Published {
                assign Count to Count + 1
                invoke Check
              }
            }
            """;
        var compiled = CompileDocs(("producer.poly", BoundaryProducer), ("consumer.poly", failingConsumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var tracker = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> {
            ["Id"] = "t1", ["runId"] = "r1",
        });
        await Assert.That(run.Succeeded && tracker.Succeeded).IsTrue()
            .Because($"{run.Message} | {tracker.Message}");
        var block = simulator.Invoke("consumer", tracker.InstanceId!, "Block");
        await Assert.That(block.Succeeded).IsTrue().Because(block.Message ?? "");
        var first = simulator.Invoke("producer", run.InstanceId!, "Publish");
        var reopen = simulator.Invoke("producer", run.InstanceId!, "Reopen");
        var second = simulator.Invoke("producer", run.InstanceId!, "Publish");
        await Assert.That(first.Succeeded && reopen.Succeeded && second.Succeeded).IsTrue()
            .Because($"{first.Message} | {reopen.Message} | {second.Message}");
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(2);

        for (var attempt = 1; attempt <= SubscriptionOutboxFacts.MaxAttempts; attempt++) {
            var drained = simulator.Drain();
            await Assert.That(drained.Any(delivery => !delivery.Succeeded && delivery.Version == 1L)).IsTrue();
            await Assert.That(simulator.DeadLetteredSubscriptionFacts.Count)
                .IsEqualTo(attempt == SubscriptionOutboxFacts.MaxAttempts ? 1 : 0);
        }
        var dead = simulator.DeadLetteredSubscriptionFacts.Single();
        await Assert.That(dead.Version).IsEqualTo(1L);
        await Assert.That(dead.ProducerKey).IsEqualTo("r1");
        await Assert.That(simulator.SubscriptionDeliveries.Any(delivery =>
            !delivery.Succeeded && delivery.Version == 1L
            && delivery.Failure?.Kind == Poly.DomainModeling.Lowering.FailureKind.Cascade)).IsTrue();
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(1);
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", tracker.InstanceId!)!.Properties["Count"]))
            .IsEqualTo(0L);

        var unblock = simulator.Invoke("consumer", tracker.InstanceId!, "Unblock");
        await Assert.That(unblock.Succeeded).IsTrue().Because(unblock.Message ?? "");
        var retried = simulator.Drain();
        await Assert.That(retried.Count).IsEqualTo(1);
        await Assert.That(retried[0].Succeeded).IsTrue();
        await Assert.That(retried[0].Version).IsEqualTo(2L);
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(0);
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", tracker.InstanceId!)!.Properties["Count"]))
            .IsEqualTo(1L);
    }

    [Test]
    public async Task Simulator_MixedInlineAndBoundaryChain_MatchesHostHopNumbering() {
        const string p = """
            domain P
            uses sqlite

            Root: internal entity key(Id) {
              Id: Text length(1, 64)
              Draft: stage {
                Fire: internal action { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string a = """
            domain A
            uses sqlserver
            uses p

            AEntity: internal entity key(Id) {
              Id: Text length(1, 64)
              root: Root optional
              Idle: stage { }
              Observed: stage { }
              when root Published { transition to Observed }
            }
            """;
        const string b = """
            domain B
            uses sqlite
            uses a

            BEntity: internal entity key(Id) {
              Id: Text length(1, 64)
              a: AEntity optional
              Idle: stage { }
              Observed: stage { }
              when a Observed { transition to Observed }
            }
            """;
        const string c = """
            domain C
            uses sqlite
            uses b

            CEntity: internal entity key(Id) {
              Id: Text length(1, 64)
              b: BEntity optional
              Idle: stage { }
              Observed: stage { }
              when b Observed { transition to Observed }
            }
            """;
        const string d = """
            domain D
            uses sqlserver
            uses c

            DEntity: internal entity key(Id) {
              Id: Text length(1, 64)
              c: CEntity optional
              Idle: stage { }
              Observed: stage { }
              when c Observed { transition to Observed }
            }
            """;
        var compiled = CompileDocs(("p.poly", p), ("a.poly", a), ("b.poly", b), ("c.poly", c), ("d.poly", d));
        var simulator = new WorkspaceSimulator(compiled);
        var root = simulator.Create("p", "Root", new Dictionary<string, object?> { ["Id"] = "r1" });
        var a1 = simulator.Create("a", "AEntity", new Dictionary<string, object?> { ["Id"] = "a1", ["rootId"] = "r1" });
        var b1 = simulator.Create("b", "BEntity", new Dictionary<string, object?> { ["Id"] = "b1", ["aId"] = "a1" });
        var c1 = simulator.Create("c", "CEntity", new Dictionary<string, object?> { ["Id"] = "c1", ["bId"] = "b1" });
        var d1 = simulator.Create("d", "DEntity", new Dictionary<string, object?> { ["Id"] = "d1", ["cId"] = "c1" });
        await Assert.That(root.Succeeded && a1.Succeeded && b1.Succeeded && c1.Succeeded && d1.Succeeded).IsTrue()
            .Because($"{root.Message} | {a1.Message} | {b1.Message} | {c1.Message} | {d1.Message}");

        var fire = simulator.Invoke("p", root.InstanceId!, "Fire");
        await Assert.That(fire.Succeeded).IsTrue().Because(fire.Message ?? "");
        var deliveries = simulator.Drain();
        await Assert.That(deliveries.All(delivery => delivery.Succeeded)).IsTrue()
            .Because(string.Join("; ", deliveries.Select(delivery => delivery.Message)));
        var hops = simulator.RecordedSubscriptionFacts
            .GroupBy(fact => fact.ConsumerDomain, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Single().Hop, StringComparer.Ordinal);
        await Assert.That(hops["A"]).IsEqualTo(0);
        await Assert.That(hops["B"]).IsEqualTo(1);
        await Assert.That(hops["C"]).IsEqualTo(1);
        await Assert.That(hops["D"]).IsEqualTo(2);
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(0);
    }

    [Test]
    public async Task Simulator_DirectMutatingCrossDomainAction_AcrossStoreBoundary_FailsConstraintWithoutMutation() {
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlserver
            uses producer

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              flag: Boolean default(false)
              TryMutate: action {
                assign flag to true
                invoke run.Publish
              }
            }
            """;
        var compiled = CompileDocs(("producer.poly", producer), ("consumer.poly", consumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "r1" });
        var tracker = simulator.Create("consumer", "Tracker", new Dictionary<string, object?> {
            ["Id"] = "t1", ["runId"] = "r1",
        });
        await Assert.That(run.Succeeded && tracker.Succeeded).IsTrue()
            .Because($"{run.Message} | {tracker.Message}");

        var result = simulator.Invoke("consumer", tracker.InstanceId!, "TryMutate");
        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Constraint);
        await Assert.That(result.Failure?.Message).Contains("storage boundary").And.Contains("atomically");
        await Assert.That(simulator.FindInstance("producer", run.InstanceId!)!.Stage).IsEqualTo("Draft");
        await Assert.That(BoolProperty(simulator, "consumer", tracker.InstanceId!, "flag")).IsFalse();
    }

    [Test]
    public async Task Simulator_NestedBoundarySubscriptionHopChain_HitsCapAndDeadLetters() {
        const int domainCount = 67;
        var documents = new List<(string File, string Source)> {
            ("d0.poly", """
                domain D0
                uses sqlite

                E0: internal entity key(Id) {
                  Id: Text length(1, 64)
                  Draft: stage {
                    Fire: internal action { transition to Observed }
                  }
                  Observed: stage { }
                }
                """),
        };
        for (var index = 1; index < domainCount; index++) {
            var vendor = index % 2 == 0 ? "sqlite" : "sqlserver";
            documents.Add(($"d{index}.poly", $$"""
                domain D{{index}}
                uses {{vendor}}
                uses d{{index - 1}}

                E{{index}}: public entity key(Id) {
                  Id: Text length(1, 64)
                  prev: E{{index - 1}} optional
                  Idle: stage { }
                  Observed: stage { }
                  when prev Observed { transition to Observed }
                }
                """));
        }
        var compiled = CompileDocs([.. documents]);
        var simulator = new WorkspaceSimulator(compiled);
        var previousId = "";
        var firstInstanceId = "";
        for (var index = 0; index < domainCount; index++) {
            var properties = new Dictionary<string, object?> { ["Id"] = $"e{index}" };
            if (index > 0)
                properties["prevId"] = previousId;
            var created = simulator.Create($"d{index}", $"E{index}", properties);
            await Assert.That(created.Succeeded).IsTrue().Because(created.Message ?? "");
            if (index == 0)
                firstInstanceId = created.InstanceId!;
            previousId = $"e{index}";
        }

        var fire = simulator.Invoke("d0", firstInstanceId, "Fire");
        await Assert.That(fire.Succeeded).IsTrue().Because(fire.Message ?? "");
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(1);
        simulator.Drain();

        await Assert.That(simulator.DeadLetteredSubscriptionFacts.Count).IsGreaterThanOrEqualTo(1);
        await Assert.That(simulator.SubscriptionDeliveries.Any(delivery =>
            !delivery.Succeeded
            && delivery.Failure?.Kind == Poly.DomainModeling.Lowering.FailureKind.Cascade
            && (delivery.Message ?? "").Contains("hop limit"))).IsTrue();
        await Assert.That(simulator.RecordedSubscriptionFacts.Any(fact => fact.Hop > 0)).IsTrue();
    }
    [Test]
    public async Task SubscriptionNames_ReadableAndCollisionSafe_AllocateDeterministically() {
        var compiled = Compile();
        var consumer = compiled.Documents.Single(document => document.Domain?.Name == "Consumer");
        var domain = consumer.Domain!;
        var entries = consumer.Analysis!
            .GetMetadata<Poly.DomainModeling.Analysis.DomainSubscriptionPlanMetadata>(domain)!.Entries;
        var entry = entries.Single();
        var entity = domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>().Single(candidate => candidate.Name == "Tracker");
        var duplicate = entry with { SubscriptionId = entry.SubscriptionId + "#2" };
        var collision = entry with {
            SubscriptionId = "sub:Consumer.Tracker.-.run_.stage.Published",
            RelationshipName = "run_",
        };
        var stems = Poly.DomainModeling.Analysis.SubscriptionHookFacts.AllocateStems(
            entity, domain, [entry, duplicate, collision]);
        await Assert.That(stems[entry.SubscriptionId]).IsEqualTo("TrackerRunPublished");
        await Assert.That(stems[duplicate.SubscriptionId]).IsEqualTo("TrackerRunPublished2");
        await Assert.That(stems[collision.SubscriptionId]).IsEqualTo("TrackerRunPublished3");
        await Assert.That(Poly.DomainModeling.Analysis.SubscriptionHookFacts.ApplyMethodName(entry.SubscriptionId))
            .IsEqualTo("ApplyTrackerRunPublished");
        await Assert.That(Poly.DomainModeling.Analysis.SubscriptionHookFacts.ConsumerActionMethodName(entry.SubscriptionId))
            .IsEqualTo("ApplyTrackerRunPublishedAsync");
        var hook = new Poly.DomainModeling.Analysis.SubscriptionHook(
            entry.SubscriptionId,
            entry.ConsumerDomainName,
            entry.ConsumerEntityName,
            entry.ConsumerStageName,
            entry.RelationshipName,
            entry.ProducerDomainName,
            entry.ProducerEntityName,
            entry.ObservableKind,
            entry.ObservableName,
            entry.ProducerKeyPropertyName,
            []) { GeneratedName = stems[entry.SubscriptionId] };
        await Assert.That(Poly.DomainModeling.Analysis.SubscriptionHookFacts.InterfaceName(hook))
            .IsEqualTo("ITrackerRunPublishedSubscriber");
        await Assert.That(Poly.DomainModeling.Analysis.SubscriptionHookFacts.HandlerParameterName(hook))
            .IsEqualTo("trackerRunPublishedSubscriber");
    }

    [Test]
    public async Task Compile_ReusedAnalysis_IsBoundToTheComposedSubscriptionHookSession() {
        var compiled = Compile();
        var producer = compiled.Documents.Single(document => document.DomainName == "Producer");
        await Assert.That(producer.Session!.Options.SubscriptionHooks).IsNotEmpty();
        await Assert.That(producer.Session.Options.SubscriptionHooks.Any(hook =>
            hook.ProducerDomainName == "Producer" && hook.ConsumerDomainName == "Consumer")).IsTrue();
        await Assert.That(ReferenceEquals(RuntimeAnalysisCache.Session(producer.Domain!), producer.Session)).IsTrue();
        await Assert.That(ReferenceEquals(RuntimeAnalysisCache.Analysis(producer.Domain!), producer.Analysis!)).IsTrue();
    }
}
