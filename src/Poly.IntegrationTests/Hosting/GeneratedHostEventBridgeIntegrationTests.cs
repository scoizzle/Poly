using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// #1647: a built workspace's generated Host event bridge routes a producer event by aggregateId
/// into the consumer's generated <c>*Actions</c> handler and commits through its DbContext, so a
/// fresh SQLite context observes the consumer write; a missing consumer aggregate fails closed.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public class GeneratedHostEventBridgeIntegrationTests {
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
        }

        DraftRecorded: event DraftRecordedPayload on DecompositionRun.PublishDraft
        """;

    private const string Consumer = """
        domain Consumer
        uses sqlite
        uses producer

        ProjectionResult: entity key(Id) {
          Id: Text
          draftRecorded: Boolean default(false)
          OnDraftRecorded: action (request: DraftRecordedPayload) {
            assign draftRecorded to true
          }
        }

        ObserveDraftRecorded: bind Producer DraftRecorded to OnDraftRecorded request
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_EventBridge_PersistsConsumerByAggregateId_AndReloads(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "producer.poly"), Producer);
        await File.WriteAllTextAsync(Path.Combine(directory, "consumer.poly"), Consumer);
        var output = Path.Combine(directory, "out");

        var build = await PolyProcess.BuildAsync(directory, output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        var solutionBuild = await PolyProcess.RunAsync(new ChildSpec("build",
            [Path.Combine(output, "PolyWorkspace.slnx"), "-warnaserror", "-nodeReuse:false", "-p:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(solutionBuild.ExitCode).IsEqualTo(0).Because(solutionBuild.Stdout + solutionBuild.Stderr);

        var harness = Path.Combine(directory, "Harness");
        Directory.CreateDirectory(harness);
        await File.WriteAllTextAsync(Path.Combine(harness, "Harness.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>disable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../out/Host/Host.csproj" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), """
            using System;
            using System.IO;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Consumer;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;
            using Producer;

            internal static class Program {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private static async Task<int> Main() {
                    var directory = Path.Combine(Path.GetTempPath(), "polyws_bridge_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    var producerPath = Path.Combine(directory, "producer.sqlite");
                    var consumerPath = Path.Combine(directory, "consumer.sqlite");
                    try {
                        var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                            .UseSqlite("Data Source=" + producerPath).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                            .UseSqlite("Data Source=" + consumerPath).Options;
                        using (var seedProducer = new ProducerDbContext(producerOptions)) {
                            seedProducer.Database.EnsureCreated();
                            foreach (var id in new[] { "p1", "p2", "p3" })
                                seedProducer.Set<DecompositionRun>().Add(Must(DecompositionRun.Create(id, seedProducer)));
                            seedProducer.SaveChanges();
                        }
                        using (var seedConsumer = new ConsumerDbContext(consumerOptions)) {
                            seedConsumer.Database.EnsureCreated();
                            foreach (var id in new[] { "p1", "p2" })
                                seedConsumer.Set<ProjectionResult>().Add(Must(ProjectionResult.Create(id, seedConsumer)));
                            seedConsumer.SaveChanges();
                        }

                        var handler = new ConsumerObserveDraftRecordedEventHandler(consumerOptions);
                        var dispatcher = new ProducerDraftRecordedEventDispatcher {
                            ConsumerObserveDraftRecordedHandler = handler.Handle,
                        };

                        using (var producerDb = new ProducerDbContext(producerOptions)) {
                            var actions = new DecompositionRunActions(producerDb, dispatcher);
                            var published = await actions.PublishDraftAsync("p1", "draft", CancellationToken.None);
                            if (!published.IsSuccess)
                                return Fail("publish p1 failed: " + published.ErrorMessage);
                        }
                        // A fresh context sees the consumer write committed by the synchronous bridge.
                        using (var consumerDb = new ConsumerDbContext(consumerOptions)) {
                            if (!consumerDb.Set<ProjectionResult>().Single(result => result.Id == "p1").DraftRecorded)
                                return Fail("consumer p1 DraftRecorded was not persisted");
                            if (consumerDb.Set<ProjectionResult>().Single(result => result.Id == "p2").DraftRecorded)
                                return Fail("consumer p2 was mutated by the p1 event");
                        }
                        using (var producerDb = new ProducerDbContext(producerOptions)) {
                            var actions = new DecompositionRunActions(producerDb, dispatcher);
                            var published = await actions.PublishDraftAsync("p2", "draft", CancellationToken.None);
                            if (!published.IsSuccess)
                                return Fail("publish p2 failed: " + published.ErrorMessage);
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions)) {
                            if (!consumerDb.Set<ProjectionResult>().Single(result => result.Id == "p2").DraftRecorded)
                                return Fail("consumer p2 DraftRecorded was not persisted");
                        }

                        // Missing consumer aggregate: the consumer handler fails closed with MissingTarget,
                        // the producer action fails, and neither side saves.
                        DomainResult missing;
                        using (var producerDb = new ProducerDbContext(producerOptions)) {
                            var actions = new DecompositionRunActions(producerDb, dispatcher);
                            missing = await actions.PublishDraftAsync("p3", "draft", CancellationToken.None);
                        }
                        if (missing.IsSuccess || missing.Error?.Kind != DomainFailureKind.MissingTarget)
                            return Fail("missing consumer aggregate did not fail MissingTarget");
                        using (var producerDb = new ProducerDbContext(producerOptions)) {
                            if (producerDb.Set<DecompositionRun>().Single(run => run.Id == "p3").Published)
                                return Fail("failed dispatch persisted producer state");
                        }

                        Console.WriteLine("ok");
                        return 0;
                    }
                    finally {
                        if (Directory.Exists(directory))
                            Directory.Delete(directory, recursive: true);
                    }
                }

                private static int Fail(string message) {
                    Console.Error.WriteLine(message);
                    return 1;
                }
            }
            """);

        var run = await PolyProcess.RunAsync(new ChildSpec("run",
            ["--project", Path.Combine(harness, "Harness.csproj"), "-nodeReuse:false", "--property:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }
}
