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

    private static WorkspaceCompileResult Compile() {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", Producer),
                new WorkspaceDocument("consumer.poly", Consumer),
            ]);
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
            "actions.OnDraftRecordedAsync(envelope.AggregateId, envelope.Payload, global::System.Threading.CancellationToken.None)");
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

        // Simulator parity: delivery routes to the consumer aggregate with the producer aggregateId only.
        var simulator = new WorkspaceSimulator(compiled);
        var p1 = simulator.Create("producer", "DecompositionRun", new Dictionary<string, object?> { ["Id"] = "p1" });
        var p2 = simulator.Create("producer", "DecompositionRun", new Dictionary<string, object?> { ["Id"] = "p2" });
        var p3 = simulator.Create("producer", "DecompositionRun", new Dictionary<string, object?> { ["Id"] = "p3" });
        var c1 = simulator.Create("consumer", "ProjectionResult", new Dictionary<string, object?> { ["Id"] = "p1" });
        var c2 = simulator.Create("consumer", "ProjectionResult", new Dictionary<string, object?> { ["Id"] = "p2" });
        await Assert.That(p1.Succeeded && p2.Succeeded && p3.Succeeded && c1.Succeeded && c2.Succeeded).IsTrue();

        var publishP1 = simulator.Invoke("producer", p1.InstanceId!, "PublishDraft", new Dictionary<string, object?> { ["reason"] = "draft" });
        await Assert.That(publishP1.Succeeded).IsTrue().Because(publishP1.Message ?? "");
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", c1.InstanceId!)!.Properties["draftRecorded"])).IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", c2.InstanceId!)!.Properties["draftRecorded"])).IsFalse();

        var publishP2 = simulator.Invoke("producer", p2.InstanceId!, "PublishDraft", new Dictionary<string, object?> { ["reason"] = "draft" });
        await Assert.That(publishP2.Succeeded).IsTrue().Because(publishP2.Message ?? "");
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("consumer", c2.InstanceId!)!.Properties["draftRecorded"])).IsTrue();

        var publishP3 = simulator.Invoke("producer", p3.InstanceId!, "PublishDraft", new Dictionary<string, object?> { ["reason"] = "draft" });
        await Assert.That(publishP3.Succeeded).IsFalse();
        await Assert.That(publishP3.HasDeliveryFailure).IsTrue();
        await Assert.That(publishP3.Deliveries.Single().Failure!.Kind)
            .IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.MissingTarget);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", p3.InstanceId!)!.Properties["published"])).IsFalse();
    }
}
