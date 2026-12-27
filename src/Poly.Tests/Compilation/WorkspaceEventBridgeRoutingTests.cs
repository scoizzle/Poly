using System.Reflection;

using Poly.Compilation;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1660: generator-side resolution for event bindings whose producer and consumer ids use
/// independent prefixes: receiver-independent payload-validation actions run without a target row,
/// and stateful handlers with no declared correlation key fall back to a sole consumer row.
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

        ObserveRunChanged: bind Producer RunChanged to OnChanged request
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
        await Assert.That(integration).Contains(
            "return WorkspaceContractResults.FromDomainResult(global::Consumer.FeedActions.__EventOnPing(envelope.Payload));");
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
    public async Task HostEventBridge_StatefulSingletonFallback_FindsSoleRow_MultipleOrMissingFail_SimulatorParity() {
        var compiled = Compile(("producer.poly", StatefulProducer), ("consumer.poly", StatefulConsumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains(
            "actions.__EventOnChangedAsync(envelope.AggregateId, envelope.Payload, global::System.Threading.CancellationToken.None)");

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
                            return $"sole-row fallback failed: {fired.ErrorMessage}";
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        var receipt = verify.Set<Receipt>().Single();
                        if (receipt.Id != soleReceiptId || !receipt.Changed)
                            return "sole consumer row was not updated on its own id";
                    }

                    // Two consumer rows and no aggregate-id match fails closed MissingTarget.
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
                        var missing = actions.FireAsync(run.Id, "why", System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                        if (missing.IsSuccess || missing.Error?.Kind != DomainFailureKind.MissingTarget)
                            return $"multiple consumer rows did not fail MissingTarget: {missing.Error?.Kind}";
                    }
                    using (var verifyProducer = new ProducerDbContext(producerOptions))
                    {
                        if (verifyProducer.Set<global::Producer.Run>().Count(run => run.Fired) != 1)
                            return "failed multiple-row dispatch persisted producer state";
                    }
                    using (var verifyConsumer = new ConsumerDbContext(consumerOptions))
                    {
                        if (verifyConsumer.Set<Receipt>().Single(receipt => receipt.Id == secondReceiptId).Changed)
                            return "failed multiple-row dispatch mutated a consumer row";
                    }

                    // Zero consumer rows fails closed MissingTarget.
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
                        if (empty.IsSuccess || empty.Error?.Kind != DomainFailureKind.MissingTarget)
                            return $"empty consumer did not fail MissingTarget: {empty.Error?.Kind}";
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
        var sole = simulator.Invoke("producer", run.InstanceId!, "Fire",
            new Dictionary<string, object?> { ["reason"] = "why" });
        await Assert.That(sole.Succeeded).IsTrue().Because(sole.Message ?? "");
        await Assert.That(sole.Deliveries.Single().Succeeded).IsTrue();
        await Assert.That(sole.Deliveries.Single().InstanceId).IsEqualTo(receipt.InstanceId);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", receipt.InstanceId!)!.Properties["changed"])).IsTrue();

        var secondReceipt = simulator.Create("consumer", "Receipt");
        var secondRun = simulator.Create("producer", "Run");
        await Assert.That(secondReceipt.Succeeded && secondRun.Succeeded).IsTrue();
        var multiple = simulator.Invoke("producer", secondRun.InstanceId!, "Fire",
            new Dictionary<string, object?> { ["reason"] = "why" });
        await Assert.That(multiple.Succeeded).IsFalse();
        await Assert.That(multiple.HasDeliveryFailure).IsTrue();
        await Assert.That(multiple.Deliveries.Single().Failure!.Kind)
            .IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.MissingTarget);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", secondReceipt.InstanceId!)!.Properties["changed"])).IsFalse();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", secondRun.InstanceId!)!.Properties["fired"])).IsFalse();

        simulator.Reset();
        var emptyRun = simulator.Create("producer", "Run");
        await Assert.That(emptyRun.Succeeded).IsTrue();
        var empty = simulator.Invoke("producer", emptyRun.InstanceId!, "Fire",
            new Dictionary<string, object?> { ["reason"] = "why" });
        await Assert.That(empty.Succeeded).IsFalse();
        await Assert.That(empty.HasDeliveryFailure).IsTrue();
        await Assert.That(empty.Deliveries.Single().Failure!.Kind)
            .IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.MissingTarget);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", emptyRun.InstanceId!)!.Properties["fired"])).IsFalse();
    }
}
