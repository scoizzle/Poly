using System.Reflection;

using Poly.Compilation;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Event subscriber generation over internal propagation DTOs: stateless handlers validate only
/// carried payload fields without a context or row; stateful handlers hydrate declared receivers
/// (explicit broadcast updates every row; a declared equality filter updates only matching rows
/// and fails closed MissingTarget when none matches); zero rows is an explicit-broadcast no-op.
/// </summary>
public sealed class WorkspaceEventBridgeRoutingTests {
    private const string StatelessProducer = """
        domain Producer
        uses sqlite

        public value PingPayload {
          note: Text
        }

        public entity Run key(Id) {
          Id: Text unique prefixed("prun_")
          fired: Boolean default(false)
          public action Fire (note: Text) {
            assign fired to true
          }
        }

        Pinged: event PingPayload on Run.Fire
        """;

    private const string StatelessConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        Feed: entity key(Id) {
          Id: Text unique prefixed("cfeed_")
          OnPing: action (request: PingPayload) require Length(request.note) > 0 {
          }
        }

        Observe: bind Producer Pinged to OnPing request
        """;

    private const string StatefulProducer = """
        domain Producer
        uses sqlite

        public value Changed {
          reason: Text
        }

        public entity Run key(Id) {
          Id: Text unique prefixed("prun_")
          fired: Boolean default(false)
          public action Fire (reason: Text) {
            assign fired to true
          }
        }

        RunChanged: event Changed on Run.Fire
        """;

    private const string StatefulConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        Receipt: entity key(Id) {
          Id: Text unique prefixed("rcpt_")
          changed: Boolean default(false)
          OnChanged: action (request: Changed) {
            assign changed to true
          }
        }

        ObserveRunChanged: bind Producer RunChanged to OnChanged request broadcast
        """;

    private const string ShadowProducer = """
        domain Producer
        uses sqlite

        public value Changed {
          reason: Text
        }

        public entity Run key(Id) {
          Id: Text
          fired: Boolean default(false)
          public action Fire (reason: Text) {
            assign fired to true
          }
        }

        RunChanged: event Changed on Run.Fire
        """;

    private const string ShadowKeyConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        Item: entity {
          changed: Boolean default(false)
          OnChanged: action (request: Changed) {
            assign changed to true
          }
        }

        ObserveRunChanged: bind Producer RunChanged to OnChanged request broadcast
        """;

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static (Assembly Assembly, Dictionary<string, string> Files) CompileWorkspaceAssembly(
        WorkspaceCompileResult compiled, string probeSource) {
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
        files.Add(("EventBridgeProbe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static string RunProbe(Assembly assembly) =>
        assembly.GetType("EventBridgeProbe.Probe")!.GetMethod("Run")!.Invoke(null, null) as string ?? "";

    [Test]
    public async Task HostEventBridge_StatelessHandler_InvokesPayloadValidationWithoutTargetRow_SimulatorParity() {
        var compiled = Compile(("producer.poly", StatelessProducer), ("consumer.poly", StatelessConsumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        var internalEvents = plan.Files.Single(file => file.RelativePath == "Contracts/InternalEvents.cs").Text;
        await Assert.That(internalEvents).Contains("public sealed record ConsumerObserveInternalEvent");
        await Assert.That(internalEvents).Contains("Note");
        await Assert.That(integration).Contains(
            "var __internalEvent = new global::Poly.Generated.Internal.ConsumerObserveInternalEvent");
        await Assert.That(integration).Contains(
            "return WorkspaceContractResults.FromDomainResult(global::Consumer.FeedActions.__EventOnPing(__internalEvent));");
        await Assert.That(integration).DoesNotContain(
            "private readonly Func<global::Consumer.ConsumerDbContext> _dbContextFactory;");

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

                    string runId;
                    using (var seed = new ProducerDbContext(producerOptions))
                    {
                        seed.Database.EnsureCreated();
                        var run = Must(global::Producer.Run.Create());
                        runId = run.Id;
                        seed.Set<global::Producer.Run>().Add(run);
                        seed.SaveChanges();
                    }
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        seed.Database.EnsureCreated();
                    }

                    // A stateless handler must not call the DbContext factory or look up a consumer row.
                    var bridge = new ConsumerObserveEventHandler(
                        () => throw new InvalidOperationException("stateless handler opened a DbContext"));
                    var dispatcher = new ProducerPingedEventDispatcher
                    {
                        ConsumerObserveHandler = bridge.Handle,
                    };
                    var invalidPayload = bridge.Handle(new EventEnvelope<PingPayload>(
                        "e0", "producer", "Pinged", "k0", new PingPayload { Note = "" }, "prun_missing"));
                    if (invalidPayload.Succeeded || invalidPayload.ErrorKind != ContractErrorKind.Policy)
                        return $"invalid stateless payload did not fail Policy: {invalidPayload.ErrorKind}";

                    using (var producerDb = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(producerDb, dispatcher);
                        var failed = actions.FireAsync(runId, "", System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                        if (failed.IsSuccess || failed.Error?.Kind != DomainFailureKind.Policy)
                            return $"failing stateless handler did not propagate Policy: {failed.Error?.Kind}";
                    }
                    using (var verifyProducer = new ProducerDbContext(producerOptions))
                    {
                        if (verifyProducer.Set<global::Producer.Run>().Single(run => run.Id == runId).Fired)
                            return "failed stateless dispatch persisted producer state";
                    }
                    using (var producerDb = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(producerDb, dispatcher);
                        var fired = actions.FireAsync(runId, "hello", System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                        if (!fired.IsSuccess)
                            return $"valid stateless dispatch failed: {fired.ErrorMessage}";
                    }
                    using (var verifyProducer = new ProducerDbContext(producerOptions))
                    {
                        if (!verifyProducer.Set<global::Producer.Run>().Single(run => run.Id == runId).Fired)
                            return "valid stateless dispatch did not persist producer state";
                    }
                    using (var verifyConsumer = new ConsumerDbContext(consumerOptions))
                    {
                        if (verifyConsumer.Set<Feed>().Count() != 0)
                            return "stateless dispatch created a consumer row";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var producer = simulator.Create("producer", "Run");
        await Assert.That(producer.Succeeded).IsTrue().Because(producer.Message ?? "");

        var invalid = simulator.Invoke("producer", producer.InstanceId!, "Fire",
            new Dictionary<string, object?> { ["note"] = "" });
        await Assert.That(invalid.Succeeded).IsFalse();
        await Assert.That(invalid.HasDeliveryFailure).IsTrue();
        await Assert.That(invalid.Deliveries.Single().Failure!.Kind)
            .IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Policy);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", producer.InstanceId!)!.Properties["fired"])).IsFalse();
        await Assert.That(simulator.Instances("consumer")).IsEmpty();

        var valid = simulator.Invoke("producer", producer.InstanceId!, "Fire",
            new Dictionary<string, object?> { ["note"] = "hello" });
        await Assert.That(valid.Succeeded).IsTrue().Because(valid.Message ?? "");
        await Assert.That(valid.Deliveries.Count).IsEqualTo(1);
        await Assert.That(valid.Deliveries[0].Succeeded).IsTrue();
        await Assert.That(valid.Deliveries[0].InstanceId).IsNull();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", producer.InstanceId!)!.Properties["fired"])).IsTrue();
        await Assert.That(simulator.Instances("consumer")).IsEmpty();
    }

    [Test]
    public async Task HostEventBridge_ExplicitBroadcastStatefulHandler_UpdatesEveryRow_ZeroRowsNoOp_SimulatorParity() {
        var compiled = Compile(("producer.poly", StatefulProducer), ("consumer.poly", StatefulConsumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains(
            "var __internalEvent = new global::Poly.Generated.Internal.ConsumerObserveRunChangedInternalEvent();");
        await Assert.That(integration).Contains(
            "actions.__EventOnChangedAsync(__internalEvent, global::System.Threading.CancellationToken.None)");
        await Assert.That(integration).DoesNotContain("__EventOnChangedAsync(envelope.AggregateId");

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
                        seed.Database.EnsureCreated();
                    using (var seed = new ConsumerDbContext(consumerOptions))
                        seed.Database.EnsureCreated();

                    var bridge = new ConsumerObserveRunChangedEventHandler(consumerOptions);
                    var dispatcher = new ProducerRunChangedEventDispatcher
                    {
                        ConsumerObserveRunChangedHandler = bridge.Handle,
                    };

                    string soleReceiptId;
                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        var receipt = Must(Receipt.Create());
                        soleReceiptId = receipt.Id;
                        db.Set<Receipt>().Add(receipt);
                        db.SaveChanges();
                    }
                    if (!soleReceiptId.StartsWith("rcpt_", StringComparison.Ordinal))
                        return "consumer id did not use its own prefix";

                    string firstRunId;
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var run = Must(global::Producer.Run.Create());
                        firstRunId = run.Id;
                        db.Set<global::Producer.Run>().Add(run);
                        db.SaveChanges();
                        if (!firstRunId.StartsWith("prun_", StringComparison.Ordinal) || firstRunId == soleReceiptId)
                            return "producer and consumer ids were not independently prefixed";
                        var actions = new RunActions(db, dispatcher);
                        var fired = actions.FireAsync(firstRunId, "why", System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                        if (!fired.IsSuccess)
                            return $"explicit-broadcast dispatch failed: {fired.ErrorMessage}";
                    }
                    using (var verifyProducer = new ProducerDbContext(producerOptions))
                    {
                        if (!verifyProducer.Set<global::Producer.Run>().Single(run => run.Id == firstRunId).Fired)
                            return "explicit-broadcast dispatch did not persist producer state";
                    }
                    using (var verifyConsumer = new ConsumerDbContext(consumerOptions))
                    {
                        var receipts = verifyConsumer.Set<Receipt>().ToList();
                        if (receipts.Count != 1 || receipts[0].Id != soleReceiptId || !receipts[0].Changed)
                            return "explicit-broadcast dispatch did not update the sole consumer row";
                    }

                    // Multiple consumer rows: the unfiltered handler updates every one of them.
                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        db.Set<Receipt>().Add(Must(Receipt.Create()));
                        db.SaveChanges();
                    }
                    string secondReceiptId;
                    using (var db = new ConsumerDbContext(consumerOptions))
                        secondReceiptId = db.Set<Receipt>().Single(receipt => receipt.Id != soleReceiptId).Id;
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var run = Must(global::Producer.Run.Create());
                        db.Set<global::Producer.Run>().Add(run);
                        db.SaveChanges();
                        var actions = new RunActions(db, dispatcher);
                        var updated = actions.FireAsync(run.Id, "why", System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                        if (!updated.IsSuccess)
                            return $"multiple-row explicit-broadcast dispatch failed: {updated.ErrorMessage}";
                    }
                    using (var verifyProducer = new ProducerDbContext(producerOptions))
                    {
                        if (verifyProducer.Set<global::Producer.Run>().Count(run => run.Fired) != 2)
                            return "failed multiple-row explicit-broadcast dispatch persisted producer state";
                    }
                    using (var verifyConsumer = new ConsumerDbContext(consumerOptions))
                    {
                        if (!verifyConsumer.Set<Receipt>().Single(receipt => receipt.Id == secondReceiptId).Changed)
                            return "multiple-row dispatch did not update the second consumer row";
                    }

                    // Zero consumer rows is a successful no-op, never MissingTarget.
                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        db.Set<Receipt>().RemoveRange(db.Set<Receipt>().ToList());
                        db.SaveChanges();
                    }
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var run = Must(global::Producer.Run.Create());
                        db.Set<global::Producer.Run>().Add(run);
                        db.SaveChanges();
                        var actions = new RunActions(db, dispatcher);
                        var empty = actions.FireAsync(run.Id, "why", System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                        if (!empty.IsSuccess)
                            return $"empty consumer did not succeed as a no-op: {empty.ErrorMessage}";
                    }
                    using (var verifyProducer = new ProducerDbContext(producerOptions))
                    {
                        if (verifyProducer.Set<global::Producer.Run>().Count(run => run.Fired) != 3)
                            return "zero-row no-op did not persist producer state";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run");
        var receipt = simulator.Create("consumer", "Receipt");
        await Assert.That(run.Succeeded && receipt.Succeeded).IsTrue().Because($"{run.Message} {receipt.Message}");
        await Assert.That(receipt.InstanceId).IsNotEqualTo(run.InstanceId);
        var runId = Convert.ToString(simulator.FindInstance("producer", run.InstanceId!)!.Properties["Id"]) ?? "";
        var receiptId = Convert.ToString(simulator.FindInstance("consumer", receipt.InstanceId!)!.Properties["Id"]) ?? "";
        await Assert.That(runId).StartsWith("prun_");
        await Assert.That(receiptId).StartsWith("rcpt_");
        await Assert.That(runId).IsNotEqualTo(receiptId);
        // The handler declares explicit broadcast, so the event applies to every Receipt.
        var sole = simulator.Invoke("producer", run.InstanceId!, "Fire",
            new Dictionary<string, object?> { ["reason"] = "why" });
        await Assert.That(sole.Succeeded).IsTrue().Because(sole.Message ?? "");
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", receipt.InstanceId!)!.Properties["changed"])).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", run.InstanceId!)!.Properties["fired"])).IsTrue();

        var secondReceipt = simulator.Create("consumer", "Receipt");
        var secondRun = simulator.Create("producer", "Run");
        await Assert.That(secondReceipt.Succeeded && secondRun.Succeeded).IsTrue();
        var multiple = simulator.Invoke("producer", secondRun.InstanceId!, "Fire",
            new Dictionary<string, object?> { ["reason"] = "why" });
        await Assert.That(multiple.Succeeded).IsTrue().Because(multiple.Message ?? "");
        await Assert.That(multiple.Deliveries.Count).IsEqualTo(2);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", secondReceipt.InstanceId!)!.Properties["changed"])).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", secondRun.InstanceId!)!.Properties["fired"])).IsTrue();

        simulator.Reset();
        var emptyRun = simulator.Create("producer", "Run");
        await Assert.That(emptyRun.Succeeded).IsTrue();
        var empty = simulator.Invoke("producer", emptyRun.InstanceId!, "Fire",
            new Dictionary<string, object?> { ["reason"] = "why" });
        await Assert.That(empty.Succeeded).IsTrue().Because(empty.Message ?? "");
        await Assert.That(empty.Deliveries.Count).IsEqualTo(1);
        await Assert.That(empty.Deliveries.Single().Succeeded).IsTrue();
        await Assert.That(empty.Deliveries.Single().InstanceId).IsNull();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", emptyRun.InstanceId!)!.Properties["fired"])).IsTrue();
    }

    [Test]
    public async Task HostEventBridge_ShadowKeyEntity_ExplicitBroadcastIgnoresAggregateId_WithoutParsing_SimulatorParity() {
        var compiled = Compile(("producer.poly", ShadowProducer), ("consumer.poly", ShadowKeyConsumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).DoesNotContain("int.TryParse(envelope.AggregateId");
        await Assert.That(integration).DoesNotContain("Guid.TryParse(envelope.AggregateId");
        await Assert.That(integration).Contains(
            "actions.__EventOnChangedAsync(__internalEvent, global::System.Threading.CancellationToken.None)");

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
                        seed.Set<Item>().Add(Must(Item.Create()));
                        seed.SaveChanges();
                    }
                    using (var seed = new ProducerDbContext(producerOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<global::Producer.Run>().Add(Must(global::Producer.Run.Create("run_abc", seed)));
                        seed.SaveChanges();
                    }

                    var bridge = new ConsumerObserveRunChangedEventHandler(consumerOptions);
                    var dispatcher = new ProducerRunChangedEventDispatcher
                    {
                        ConsumerObserveRunChangedHandler = bridge.Handle,
                    };
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(db, dispatcher);
                        var fired = actions.FireAsync("run_abc", "ok", System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                        if (!fired.IsSuccess)
                            return $"explicit-broadcast shadow-key dispatch failed: {fired.ErrorMessage}";
                    }
                    using (var verify = new ProducerDbContext(producerOptions))
                    {
                        if (!verify.Set<global::Producer.Run>().Single(run => run.Id == "run_abc").Fired)
                            return "shadow-key dispatch did not persist producer state";
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        if (!verify.Set<Item>().Single().Changed)
                            return "shadow-key dispatch did not update the existing row";
                    }

                    // An arbitrary/unparseable envelope aggregate id is irrelevant to declared scope.
                    var direct = bridge.Handle(new EventEnvelope<Changed>(
                        "e1", "producer", "RunChanged", "k1", new Changed { Reason = "bad" }, "not-an-int"));
                    if (!direct.Succeeded)
                        return $"unparseable aggregate id failed despite explicit broadcast scope: {direct.ErrorKind}";

                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        db.Set<Item>().Add(Must(Item.Create()));
                        db.SaveChanges();
                    }
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var run = Must(global::Producer.Run.Create("anything", db));
                        db.Set<global::Producer.Run>().Add(run);
                        db.SaveChanges();
                        var actions = new RunActions(db, dispatcher);
                        var updated = actions.FireAsync("anything", "again", System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                        if (!updated.IsSuccess)
                            return $"second shadow-key dispatch failed: {updated.ErrorMessage}";
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        if (verify.Set<Item>().ToList().Any(item => !item.Changed))
                            return "explicit-broadcast dispatch did not update every row";
                    }

                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        db.Set<Item>().RemoveRange(db.Set<Item>().ToList());
                        db.SaveChanges();
                    }
                    var empty = bridge.Handle(new EventEnvelope<Changed>(
                        "e2", "producer", "RunChanged", "k2", new Changed { Reason = "empty" }, "whatever"));
                    if (!empty.Succeeded)
                        return $"zero-row explicit-broadcast dispatch did not succeed: {empty.ErrorKind}";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["Id"] = "42" });
        var item = simulator.Create("consumer", "Item");
        await Assert.That(run.Succeeded && item.Succeeded).IsTrue().Because($"{run.Message} {item.Message}");
        // Explicit broadcast applies the event to the existing Item.
        var fire = simulator.Invoke("producer", run.InstanceId!, "Fire",
            new Dictionary<string, object?> { ["reason"] = "unmatched" });
        await Assert.That(fire.Succeeded).IsTrue().Because(fire.Message ?? "");
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", item.InstanceId!)!.Properties["changed"])).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", run.InstanceId!)!.Properties["fired"])).IsTrue();
    }

    private const string FilterProducer = """
        domain Producer
        uses sqlite

        public enum Priority { Low, High }

        public value FilterPayload {
          requiredLabel: Text length(1, 64)
          slot: Text
          priority: Priority
          note: Text
        }

        public entity Run key(Id) {
          Id: Text unique prefixed("prun_")
          lastLabel: Text default("")
          fired: Boolean default(false)
          public action Fire (request: FilterPayload) {
            assign lastLabel to request.requiredLabel
            assign fired to true
          }
        }

        Fired: event FilterPayload on Run.Fire
        """;

    private const string FilterConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        Row: entity key(Id) {
          Id: Text unique prefixed("row_")
          slot: Text
          priority: Priority
          note: Text default("")
          OnFire: action (request: FilterPayload)
            require request.slot == slot
            require request.priority == priority
          {
            assign note to request.note
          }
        }

        Unrelated: entity key(Id) {
          Id: Text unique prefixed("other_")
          note: Text default("")
        }

        Observe: bind Producer Fired to OnFire request
        """;

    private const string ConditionalProducer = """
        domain Producer
        uses sqlite

        public value ConditionalPayload {
          slot: Text
          note: Text
        }

        public entity Run key(Id) {
          Id: Text unique prefixed("prun_")
          fired: Boolean default(false)
          public action Fire (request: ConditionalPayload) {
            assign fired to true
          }
        }

        Fired: event ConditionalPayload on Run.Fire
        """;

    private const string ConditionalConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        Row: entity key(Id) {
          Id: Text unique prefixed("row_")
          slot: Text
          seen: Number default(0)
          hits: Number default(0)
          OnFire: action (request: ConditionalPayload) {
            assign seen to seen + 1
            if (request.slot == slot) {
              assign hits to hits + 1
            }
          }
        }

        Observe: bind Producer Fired to OnFire request broadcast
        """;

    [Test]
    public async Task HostEventBridge_ExplicitBroadcastIgnoresIfComparison_SimulatorParity() {
        var compiled = Compile(("producer.poly", ConditionalProducer), ("consumer.poly", ConditionalConsumer));

        const string probe = """
            using System;
            using System.Linq;
            using System.Threading;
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

                    string runId;
                    using (var seed = new ProducerDbContext(producerOptions))
                    {
                        seed.Database.EnsureCreated();
                        var run = Must(global::Producer.Run.Create());
                        runId = run.Id;
                        seed.Set<global::Producer.Run>().Add(run);
                        seed.SaveChanges();
                    }
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<Row>().Add(Must(Row.Create("a")));
                        seed.Set<Row>().Add(Must(Row.Create("b")));
                        seed.Set<Row>().Add(Must(Row.Create("a")));
                        seed.SaveChanges();
                    }

                    var bridge = new ConsumerObserveEventHandler(consumerOptions);
                    var dispatcher = new ProducerFiredEventDispatcher
                    {
                        ConsumerObserveHandler = bridge.Handle,
                    };
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(db, dispatcher);
                        var fired = actions.FireAsync(runId, new ConditionalPayload { Slot = "a", Note = "changed" }, CancellationToken.None).GetAwaiter().GetResult();
                        if (!fired.IsSuccess)
                            return $"conditional dispatch failed: {fired.ErrorMessage}";
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var rows = verify.Set<Row>().ToList();
                        if (rows.Count != 3)
                            return "unexpected row count";
                        if (rows.Any(row => row.Seen != 1))
                            return "if comparison filtered receivers: seen did not increment on every row";
                        if (rows.Count(row => row.Hits == 1) != 2)
                            return "if comparison hit the wrong rows";
                        if (rows.Single(row => row.Slot == "b").Hits != 0)
                            return "if comparison hit a non-matching row";
                    }
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(db, dispatcher);
                        var fired = actions.FireAsync(runId, new ConditionalPayload { Slot = "b", Note = "second" }, CancellationToken.None).GetAwaiter().GetResult();
                        if (!fired.IsSuccess)
                            return $"second conditional dispatch failed: {fired.ErrorMessage}";
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var rows = verify.Set<Row>().ToList();
                        if (rows.Any(row => row.Seen != 2))
                            return "second if dispatch did not increment seen on every row";
                        if (rows.Any(row => row.Hits != 1))
                            return "second if dispatch changed non-matching hit counts";
                        if (rows.Single(row => row.Slot == "b").Hits != 1)
                            return "second if dispatch did not hit the matching row";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run");
        var rowA1 = simulator.Create("consumer", "Row", new Dictionary<string, object?> { ["slot"] = "a" });
        var rowB = simulator.Create("consumer", "Row", new Dictionary<string, object?> { ["slot"] = "b" });
        var rowA2 = simulator.Create("consumer", "Row", new Dictionary<string, object?> { ["slot"] = "a" });
        await Assert.That(run.Succeeded && rowA1.Succeeded && rowB.Succeeded && rowA2.Succeeded).IsTrue();

        var first = simulator.Invoke("producer", run.InstanceId!, "Fire", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["slot"] = "a", ["note"] = "changed" },
        });
        await Assert.That(first.Succeeded).IsTrue().Because(first.Message ?? "");
        await Assert.That(first.Deliveries.Count).IsEqualTo(3);
        await Assert.That(first.Deliveries.All(delivery => delivery.Succeeded)).IsTrue();
        foreach (var row in new[] { rowA1, rowB, rowA2 }) {
            var snapshot = simulator.FindInstance("consumer", row.InstanceId!)!;
            await Assert.That(Convert.ToInt64(snapshot.Properties["seen"])).IsEqualTo(1L);
        }
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", rowA1.InstanceId!)!.Properties["hits"])).IsEqualTo(1L);
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", rowB.InstanceId!)!.Properties["hits"])).IsEqualTo(0L);
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", rowA2.InstanceId!)!.Properties["hits"])).IsEqualTo(1L);

        var second = simulator.Invoke("producer", run.InstanceId!, "Fire", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["slot"] = "b", ["note"] = "second" },
        });
        await Assert.That(second.Succeeded).IsTrue().Because(second.Message ?? "");
        foreach (var row in new[] { rowA1, rowB, rowA2 }) {
            var snapshot = simulator.FindInstance("consumer", row.InstanceId!)!;
            await Assert.That(Convert.ToInt64(snapshot.Properties["seen"])).IsEqualTo(2L);
        }
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", rowA1.InstanceId!)!.Properties["hits"])).IsEqualTo(1L);
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", rowB.InstanceId!)!.Properties["hits"])).IsEqualTo(1L);
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", rowA2.InstanceId!)!.Properties["hits"])).IsEqualTo(1L);
    }

    [Test]
    public async Task HostEventBridge_MinimalDtoCarriesOnlyUsedAndFilterFields_ProducerRejectsInvalidUnusedConstrainedField_SimulatorParity() {
        var compiled = Compile(("producer.poly", FilterProducer), ("consumer.poly", FilterConsumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var internalEvents = plan.Files.Single(file => file.RelativePath == "Contracts/InternalEvents.cs").Text;
        await Assert.That(internalEvents).Contains("public sealed record ConsumerObserveInternalEvent");
        await Assert.That(internalEvents).Contains("public required string Slot { get; init; }");
        await Assert.That(internalEvents).Contains(
            "public required global::Poly.Generated.Producer.Priority? Priority { get; init; }");
        await Assert.That(internalEvents).Contains("public required string Note { get; init; }");
        await Assert.That(internalEvents).DoesNotContain("RequiredLabel");
        var slotIndex = internalEvents.IndexOf("public required string Slot { get; init; }", StringComparison.Ordinal);
        var priorityIndex = internalEvents.IndexOf("Priority? Priority", StringComparison.Ordinal);
        var noteIndex = internalEvents.IndexOf("public required string Note { get; init; }", StringComparison.Ordinal);
        await Assert.That(slotIndex < priorityIndex && priorityIndex < noteIndex).IsTrue()
            .Because("Internal DTO fields keep public payload declaration order.");

        const string probe = """
            using System;
            using System.Linq;
            using System.Threading;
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
                    string runId;
                    using (var seed = new ProducerDbContext(producerOptions))
                    {
                        seed.Database.EnsureCreated();
                        var run = Must(global::Producer.Run.Create());
                        runId = run.Id;
                        seed.Set<global::Producer.Run>().Add(run);
                        seed.SaveChanges();
                    }
                    using (var seed = new ConsumerDbContext(consumerOptions))
                    {
                        seed.Database.EnsureCreated();
                        seed.Set<Row>().Add(Must(Row.Create("a", Priority.High)));
                        seed.Set<Row>().Add(Must(Row.Create("b", Priority.High)));
                        seed.Set<Unrelated>().Add(Must(Unrelated.Create()));
                        seed.SaveChanges();
                    }

                    var bridge = new ConsumerObserveEventHandler(consumerOptions);
                    var dispatcher = new ProducerFiredEventDispatcher
                    {
                        ConsumerObserveHandler = bridge.Handle,
                    };
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(db, dispatcher);
                        var invalid = actions.FireAsync(runId,
                            new FilterPayload { RequiredLabel = "", Slot = "a", Priority = Priority.High, Note = "changed" },
                            CancellationToken.None).GetAwaiter().GetResult();
                        if (invalid.IsSuccess || invalid.Error?.Kind != DomainFailureKind.Length)
                            return $"invalid unused constrained field did not fail Length at producer: {invalid.Error?.Kind}";
                        if (invalid.Error?.ElementPath != "request.requiredLabel")
                            return $"invalid constrained field path wrong: {invalid.Error?.ElementPath}";
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        if (verify.Set<Row>().Any(row => row.Note != ""))
                            return "invalid producer dispatch mutated a consumer row";
                    }
                    using (var verify = new ProducerDbContext(producerOptions))
                    {
                        if (verify.Set<global::Producer.Run>().Single(run => run.Id == runId).Fired)
                            return "invalid producer dispatch persisted producer state";
                    }

                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(db, dispatcher);
                        var ok = actions.FireAsync(runId,
                            new FilterPayload { RequiredLabel = "ok", Slot = "a", Priority = Priority.High, Note = "changed" },
                            CancellationToken.None).GetAwaiter().GetResult();
                        if (!ok.IsSuccess)
                            return $"valid filtered dispatch failed: {ok.ErrorMessage}";
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var a = verify.Set<Row>().Single(row => row.Slot == "a");
                        var b = verify.Set<Row>().Single(row => row.Slot == "b");
                        if (a.Note != "changed")
                            return $"matched row was not updated: note={a.Note}";
                        if (b.Note != "")
                            return $"unrelated row was mutated: note={b.Note}";
                        if (verify.Set<Unrelated>().Single().Note != "")
                            return "unrelated entity type was mutated";
                    }
                    using (var verify = new ProducerDbContext(producerOptions))
                    {
                        if (!verify.Set<global::Producer.Run>().Single(run => run.Id == runId).Fired)
                            return "valid producer dispatch did not persist producer state";
                    }

                    var lowPriority = bridge.Handle(new EventEnvelope<FilterPayload>(
                        "e2", "producer", "Fired", "k2",
                        new FilterPayload { RequiredLabel = "ok", Slot = "a", Priority = Priority.Low, Note = "nope" },
                        "prun_unrelated"));
                    if (lowPriority.Succeeded || lowPriority.ErrorKind != ContractErrorKind.MissingTarget)
                        return $"enum receiver filter did not fail MissingTarget: {lowPriority.ErrorKind}";

                    var missing = bridge.Handle(new EventEnvelope<FilterPayload>(
                        "e3", "producer", "Fired", "k3",
                        new FilterPayload { RequiredLabel = "ok", Slot = "missing", Priority = Priority.High, Note = "nope" },
                        "prun_unrelated"));
                    if (missing.Succeeded || missing.ErrorKind != ContractErrorKind.MissingTarget)
                        return $"filtered miss did not fail MissingTarget: {missing.ErrorKind}";
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        if (verify.Set<Row>().Single(row => row.Slot == "a").Note != "changed")
                            return "filtered miss mutated a row";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run");
        var rowA = simulator.Create("consumer", "Row", new Dictionary<string, object?> {
            ["slot"] = "a",
            ["priority"] = "High",
        });
        var rowB = simulator.Create("consumer", "Row", new Dictionary<string, object?> {
            ["slot"] = "b",
            ["priority"] = "High",
        });
        var unrelated = simulator.Create("consumer", "Unrelated");
        await Assert.That(run.Succeeded && rowA.Succeeded && rowB.Succeeded && unrelated.Succeeded).IsTrue()
            .Because($"{run.Message} {rowA.Message} {rowB.Message} {unrelated.Message}");

        var invalid = simulator.Invoke("producer", run.InstanceId!, "Fire", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> {
                ["requiredLabel"] = "",
                ["slot"] = "a",
                ["priority"] = "High",
                ["note"] = "changed",
            },
        });
        await Assert.That(invalid.Succeeded).IsFalse();
        await Assert.That(invalid.Failure!.Kind).IsEqualTo(FailureKind.Length);
        await Assert.That(invalid.Failure.ElementPath).IsEqualTo("request.requiredLabel");
        await Assert.That(invalid.Deliveries).IsEmpty();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", run.InstanceId!)!.Properties["fired"])).IsFalse();
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", rowA.InstanceId!)!.Properties["note"])).IsEqualTo("");

        var ok = simulator.Invoke("producer", run.InstanceId!, "Fire", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> {
                ["requiredLabel"] = "ok",
                ["slot"] = "a",
                ["priority"] = "High",
                ["note"] = "changed",
            },
        });
        await Assert.That(ok.Succeeded).IsTrue().Because(ok.Message ?? "");
        await Assert.That(ok.Deliveries.Count).IsEqualTo(1);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", run.InstanceId!)!.Properties["fired"])).IsTrue();
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", rowA.InstanceId!)!.Properties["note"])).IsEqualTo("changed");
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", rowB.InstanceId!)!.Properties["note"])).IsEqualTo("");
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", unrelated.InstanceId!)!.Properties["note"])).IsEqualTo("");
    }

    private const string StatelessConstrainedProducer = """
        domain Producer
        uses sqlite

        public value PingPayload {
          requiredLabel: Text length(1, 128)
          note: Text
        }

        public entity Run key(Id) {
          Id: Text unique prefixed("prun_")
          requiredLabel: Text
          fired: Boolean default(false)
          public action Fire (note: Text) {
            assign fired to true
          }
        }

        Pinged: event PingPayload on Run.Fire
        """;

    private const string StatelessConstrainedConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        Feed: entity key(Id) {
          Id: Text unique prefixed("cfeed_")
          OnPing: action (request: PingPayload) require Length(request.note) > 0 {
          }
        }

        Observe: bind Producer Pinged to OnPing request
        """;

    [Test]
    public async Task HostEventBridge_StatelessMinimalDto_SkipsUnusedConstrainedField_ProducerValidatesFullPayload_SimulatorParity() {
        var compiled = Compile(
            ("producer.poly", StatelessConstrainedProducer),
            ("consumer.poly", StatelessConstrainedConsumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var internalEvents = plan.Files.Single(file => file.RelativePath == "Contracts/InternalEvents.cs").Text;
        await Assert.That(internalEvents).Contains("public sealed record ConsumerObserveInternalEvent");
        await Assert.That(internalEvents).Contains("public required string Note { get; init; }");
        await Assert.That(internalEvents).DoesNotContain("RequiredLabel");

        const string probe = """
            using System;
            using System.Linq;
            using System.Threading;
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

                    string invalidRunId;
                    string validRunId;
                    string carriedRunId;
                    using (var seed = new ProducerDbContext(producerOptions))
                    {
                        seed.Database.EnsureCreated();
                        var invalidRun = Must(global::Producer.Run.Create(""));
                        invalidRunId = invalidRun.Id;
                        var validRun = Must(global::Producer.Run.Create("label"));
                        validRunId = validRun.Id;
                        var carriedRun = Must(global::Producer.Run.Create("label"));
                        carriedRunId = carriedRun.Id;
                        seed.Set<global::Producer.Run>().AddRange(invalidRun, validRun, carriedRun);
                        seed.SaveChanges();
                    }

                    var bridge = new ConsumerObserveEventHandler(
                        () => throw new InvalidOperationException("stateless handler opened a DbContext"));
                    var dispatcher = new ProducerPingedEventDispatcher
                    {
                        ConsumerObserveHandler = bridge.Handle,
                    };
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(db, dispatcher);
                        var invalid = actions.FireAsync(invalidRunId, "hello", CancellationToken.None).GetAwaiter().GetResult();
                        if (invalid.IsSuccess || invalid.Error?.Kind != DomainFailureKind.Length)
                            return $"unused constrained field did not fail Length at producer: {invalid.Error?.Kind}";
                        if (invalid.Error?.ElementPath != "PingPayload.requiredLabel")
                            return $"unused constrained field path wrong: {invalid.Error?.ElementPath}";
                    }
                    using (var verify = new ProducerDbContext(producerOptions))
                    {
                        if (verify.Set<global::Producer.Run>().Single(run => run.Id == invalidRunId).Fired)
                            return "invalid payload persisted producer state";
                    }
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(db, dispatcher);
                        var valid = actions.FireAsync(validRunId, "hello", CancellationToken.None).GetAwaiter().GetResult();
                        if (!valid.IsSuccess)
                            return $"valid stateless dispatch failed: {valid.ErrorMessage}";
                    }
                    using (var verify = new ProducerDbContext(producerOptions))
                    {
                        if (!verify.Set<global::Producer.Run>().Single(run => run.Id == validRunId).Fired)
                            return "valid stateless dispatch did not persist producer state";
                    }
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = new RunActions(db, dispatcher);
                        var invalidCarried = actions.FireAsync(carriedRunId, "", CancellationToken.None).GetAwaiter().GetResult();
                        if (invalidCarried.IsSuccess || invalidCarried.Error?.Kind != DomainFailureKind.Policy)
                            return $"carried-field guard did not fail Policy: {invalidCarried.Error?.Kind}";
                    }
                    using (var verify = new ProducerDbContext(producerOptions))
                    {
                        if (verify.Set<global::Producer.Run>().Single(run => run.Id == carriedRunId).Fired)
                            return "failing carried guard persisted producer state";
                    }
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var invalidRun = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["requiredLabel"] = "" });
        await Assert.That(invalidRun.Succeeded).IsTrue().Because(invalidRun.Message ?? "");
        var invalid = simulator.Invoke("producer", invalidRun.InstanceId!, "Fire",
            new Dictionary<string, object?> { ["note"] = "hello" });
        await Assert.That(invalid.Succeeded).IsFalse();
        await Assert.That(invalid.Failure!.Kind).IsEqualTo(FailureKind.Length);
        await Assert.That(invalid.Failure.ElementPath).IsEqualTo("PingPayload.requiredLabel");
        await Assert.That(invalid.Deliveries).IsEmpty();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", invalidRun.InstanceId!)!.Properties["fired"])).IsFalse();
        await Assert.That(simulator.Instances("consumer")).IsEmpty();

        var validRun = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["requiredLabel"] = "label" });
        await Assert.That(validRun.Succeeded).IsTrue().Because(validRun.Message ?? "");
        var valid = simulator.Invoke("producer", validRun.InstanceId!, "Fire",
            new Dictionary<string, object?> { ["note"] = "hello" });
        await Assert.That(valid.Succeeded).IsTrue().Because(valid.Message ?? "");
        await Assert.That(valid.Deliveries.Count).IsEqualTo(1);
        await Assert.That(valid.Deliveries[0].Succeeded).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", validRun.InstanceId!)!.Properties["fired"])).IsTrue();
        await Assert.That(simulator.Instances("consumer")).IsEmpty();

        var carriedRun = simulator.Create("producer", "Run", new Dictionary<string, object?> { ["requiredLabel"] = "label" });
        await Assert.That(carriedRun.Succeeded).IsTrue();
        var invalidCarried = simulator.Invoke("producer", carriedRun.InstanceId!, "Fire",
            new Dictionary<string, object?> { ["note"] = "" });
        await Assert.That(invalidCarried.Succeeded).IsFalse();
        await Assert.That(invalidCarried.HasDeliveryFailure).IsTrue();
        await Assert.That(invalidCarried.Deliveries.Single().Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", carriedRun.InstanceId!)!.Properties["fired"])).IsFalse();
    }
}
