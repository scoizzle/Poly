using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

public sealed class WorkspaceSubscriptionTests {
    private const string Producer = """
        domain Producer
        uses sqlite

        public entity Run key(Id) {
          Id: Text unique
          published: Boolean default(false)
          public action Publish { assign published to true }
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
          when run Publish { assign draftRecorded to true }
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
    public async Task Compile_CrossDomainActionSubscription_GeneratesAsyncAdapterAndCompiles() {
        var compiled = Compile();
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains("SubscriberAdapter");
        await Assert.That(integration).Contains("HandleAsync(string aggregateId, long version");
        var (_, files) = CompileWorkspaceAssembly(compiled);
        var producerTypes = files["Producer/Poly.Types.cs"];
        await Assert.That(producerTypes).Contains("HandleAsync(");
        await Assert.That(producerTypes).DoesNotContain("IHandler");
        await Assert.That(files["Producer/ProducerHandlers.cs"]).Contains("Subscriber");
        await Assert.That(files["Host/WorkspaceHost.cs"]).DoesNotContain("EventDispatcher");
        await Assert.That(integration).Contains("actions.__Subscription_sub_Consumer_Tracker_run_action_PublishAsync(aggregateId, version, ct)");
    }


    [Test]
    public async Task HostSubscriptionAdapter_ActionSubscription_PersistsAtomicallyWithProducer() {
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
                        var created = global::Producer.Run.Create(id: "r1", db: seedProducer);
                        if (!created.IsSuccess) return "seed run failed: " + created.ErrorMessage;
                        seedProducer.Runs.Add(created.Value);
                        var trackerResult = global::Consumer.Tracker.Create(id: "t1", runId: "r1", db: seedConsumer);
                        if (!trackerResult.IsSuccess) return "seed tracker failed: " + trackerResult.ErrorMessage;
                        seedConsumer.Trackers.Add(trackerResult.Value);
                        seedProducer.SaveChanges();
                        seedConsumer.SaveChanges();
                    }

                    var adapter = new Isub_Consumer_Tracker_run_action_PublishSubscriberAdapter(consumerOptions);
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
                        if (!verifyProducer.Set<Run>().Single().Published)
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
    public async Task Simulator_CrossDomainActionSubscription_AppliesToReceiver() {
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

    private const string StagedProducer = """
        domain Producer
        uses sqlite

        public entity Run key(Id) {
          Id: Text
          Draft: stage {
            public action Publish { transition to Published }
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
              when run Publish { assign flag to true }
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
              when run Publish { assign flag to true }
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

            public entity Gate key(Id) {
              Id: Text
              Allowed: Boolean default(false)
              public action Block require Allowed { }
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
              when run Publish { assign flag to true }
            }
            Zapper: entity key(Id) {
              Id: Text
              run: Run optional
              gate: Gate optional
              when run Publish { invoke gate.Block }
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
        await Assert.That(BoolProperty(simulator, "producer", run.InstanceId!, "published")).IsFalse();
        await Assert.That(BoolProperty(simulator, "consumer", first.InstanceId!, "flag")).IsFalse();
    }

    [Test]
    public async Task Simulator_ReceiversAreOrderedByOrdinalRouteKey() {
        const string logDomain = """
            domain Log
            uses sqlite

            public entity Log key(Id) {
              Id: Text
              Last: Text default("")
              public action Write (value: Text) { assign Last to value }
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
              when run Publish { invoke log.Write(value: Id) }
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

            public entity Gate key(Id) {
              Id: Text
              Allowed: Boolean default(false)
              public action Block require Allowed { }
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
              when run Publish { assign flag to true }
            }
            Zapper: entity key(Id) {
              Id: Text
              run: Run optional
              gate: Gate optional
              when run Publish { invoke gate.Block }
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
                        var run = Run.Create(id: "r1", db: producerDb).Value;
                        producerDb.Runs.Add(run);
                        var gate = Guards.Gate.Create(id: "g1", db: gateDb).Value;
                        gateDb.Gates.Add(gate);
                        var first = FirstTracker.Create(id: "f1", runId: "r1", db: consumerDb).Value;
                        consumerDb.FirstTrackers.Add(first);
                        var zapper = Zapper.Create(id: "z1", runId: "r1", gateId: "g1", db: consumerDb).Value;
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
                        if (verifyProducer.Set<Run>().Single().Published)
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

            public entity Mid key(Id) {
              Id: Text
              run: Run optional
              Draft: stage {
                when run Publish { transition to Observed }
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
          when b Ping { invoke b.Ping }
        }

        B: entity key(Id) {
          Id: Text
          Count: Number default(0)
          Ping: action { assign Count to Count + 1 }
        }
        """;

    [Test]
    public async Task Simulator_NonTerminatingCycle_ExceedsBackstopAndRollsBack() {
        var compiled = CompileDocs(("cycle.poly", NonTerminatingCycle));
        var simulator = new WorkspaceSimulator(compiled);
        var b = simulator.Create("cycle", "B", new Dictionary<string, object?> { ["Id"] = "b1" });
        var a = simulator.Create("cycle", "A", new Dictionary<string, object?> { ["Id"] = "a1", ["b"] = b.InstanceId });
        await Assert.That(a.Succeeded && b.Succeeded).IsTrue().Because($"{a.Message} | {b.Message}");
        var ping = simulator.Invoke("cycle", b.InstanceId!, "Ping");
        await Assert.That(ping.Succeeded).IsFalse();
        await Assert.That(ping.Failure?.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Cascade);
        await Assert.That(ping.Message ?? "").Contains("subscription cycle limit");
        await Assert.That(Convert.ToInt64(simulator.FindInstance("cycle", b.InstanceId!)!.Properties["Count"])).IsEqualTo(0L);
    }

    private const string ConditionalCycle = """
        domain Cycle
        uses sqlite

        A: entity key(Id) {
          Id: Text
          b: B optional
          Count: Number default(0)
          when b Ping {
            if (Count < 2) {
              assign Count to Count + 1
              invoke b.Ping
            }
          }
        }

        B: entity key(Id) {
          Id: Text
          Count: Number default(0)
          Ping: action { assign Count to Count + 1 }
        }
        """;

    [Test]
    public async Task Simulator_ConditionalCycle_StopsThroughGuardAndSucceeds() {
        var compiled = CompileDocs(("cycle.poly", ConditionalCycle));
        var simulator = new WorkspaceSimulator(compiled);
        var b = simulator.Create("cycle", "B", new Dictionary<string, object?> { ["Id"] = "b1" });
        var a = simulator.Create("cycle", "A", new Dictionary<string, object?> { ["Id"] = "a1", ["b"] = b.InstanceId });
        await Assert.That(a.Succeeded && b.Succeeded).IsTrue().Because($"{a.Message} | {b.Message}");
        var ping = simulator.Invoke("cycle", b.InstanceId!, "Ping");
        await Assert.That(ping.Succeeded).IsTrue().Because(ping.Message ?? "");
        await Assert.That(Convert.ToInt64(simulator.FindInstance("cycle", a.InstanceId!)!.Properties["Count"])).IsEqualTo(2L);
    }

    [Test]
    public async Task Simulator_DeferredRelay_HopCapDeadLettersLoudly() {
        var compiled = CompileDocs(("cycle.poly", NonTerminatingCycle));
        var simulator = new WorkspaceSimulator(compiled);
        simulator.DeliveryMode = WorkspaceDeliveryMode.DeferredExternalRelay;
        var b = simulator.Create("cycle", "B", new Dictionary<string, object?> { ["Id"] = "b1" });
        var a = simulator.Create("cycle", "A", new Dictionary<string, object?> { ["Id"] = "a1", ["b"] = b.InstanceId });
        await Assert.That(a.Succeeded && b.Succeeded).IsTrue().Because($"{a.Message} | {b.Message}");
        var ping = simulator.Invoke("cycle", b.InstanceId!, "Ping");
        await Assert.That(ping.Succeeded).IsTrue().Because(ping.Message ?? "");
        await Assert.That(simulator.PendingSubscriptionFactCount).IsEqualTo(1);
        simulator.Drain();
        await Assert.That(simulator.DeadLetteredSubscriptionFacts.Count).IsGreaterThanOrEqualTo(1);
        await Assert.That(simulator.SubscriptionDeliveries.Any(d =>
            !d.Succeeded && d.Failure?.Kind == Poly.DomainModeling.Lowering.FailureKind.Cascade
            && (d.Message ?? "").Contains("hop limit"))).IsTrue();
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
                    using var db = new ConsumerDbContext(consumerOptions);
                    using var transaction = db.Database.BeginTransaction();
                    using var scope = WorkspaceTransactionScope.Enter(transaction.GetDbTransaction());
                    var adapter = (Isub_Consumer_Tracker_run_action_PublishSubscriber)Activator.CreateInstance(adapterType, consumerOptions)!;
                    var result = adapter.HandleAsync("", 0, CancellationToken.None).GetAwaiter().GetResult();
                    return result.IsSuccess ? "success" : result.Error!.Kind.ToString();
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
              when run Publish { assign flag to true }
            }
            """;
        var compiled = CompileDocs(("producer.poly", Producer), ("consumer.poly", optionalConsumer));
        await Assert.That(RunEmptyKeyProbe(compiled)).IsEqualTo("success");
    }

    [Test]
    public async Task HostSubscriptionAdapter_RequiredRelationshipEmptyKeyFailsRequired() {
        const string requiredConsumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run
              flag: Boolean default(false)
              when run Publish { assign flag to true }
            }
            """;
        var compiled = CompileDocs(("producer.poly", Producer), ("consumer.poly", requiredConsumer));
        await Assert.That(RunEmptyKeyProbe(compiled)).IsEqualTo("Required");
    }
}
