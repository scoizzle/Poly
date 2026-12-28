using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// A built workspace's generated Host event bridge builds the internal propagation DTO and
/// invokes the consumer's generated <c>*Actions</c> handler, which hydrates only the subscriber
/// rows related through the handler's direct relationship derived stored key and commits through its
/// DbContext; a fresh SQLite context observes the consumer write, and zero related rows is a
/// successful no-op.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public class GeneratedHostEventBridgeIntegrationTests {
    private const string Producer = """
        domain Producer
        uses sqlite

        public value DraftRecordedPayload {
          Id: Text
          reason: Text
        }

        public entity DecompositionRun key(Id) {
          Id: Text unique prefixed("drun_")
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
          Id: Text unique prefixed("proj_")
          run: DecompositionRun optional
          draftRecorded: Boolean default(false)
          OnDraftRecorded: action (request: DraftRecordedPayload) {
            assign draftRecorded to true
          }
        }

        ObserveDraftRecorded: bind Producer DraftRecorded to OnDraftRecorded request
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_EventBridge_PersistsRelatedConsumerRows_AndReloads(CancellationToken cancellationToken) {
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

        // Relationship-only model with an optional relationship: the derived stored key is a
        // nullable CLR property, optional Create parameter, mapped nullable DB column and non-unique index.
        var entitySource = await File.ReadAllTextAsync(Path.Combine(output, "Consumer", "ProjectionResult.cs"));
        await Assert.That(entitySource).Contains("public string? RunId { get; private set; }");
        await Assert.That(entitySource).Contains("public static DomainResult<ProjectionResult> Create(string? runId = default)");
        await Assert.That(entitySource).DoesNotContain("'runId' is required.");
        var dbContextSource = await File.ReadAllTextAsync(Path.Combine(output, "Consumer", "ConsumerDbContext.cs"));
        await Assert.That(dbContextSource).Contains("b.Property(x => x.RunId).HasColumnType(\"TEXT\");");
        await Assert.That(dbContextSource).DoesNotContain("b.Property(x => x.RunId).HasColumnType(\"TEXT\").IsRequired()");
        await Assert.That(dbContextSource).Contains("b.HasIndex(x => x.RunId);");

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
            using System.Collections.Generic;
            using System.IO;
            using System.Linq;
            using System.Reflection;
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
                            for (var index = 0; index < 3; index++) {
                                var run = Must(DecompositionRun.Create());
                                if (!run.Id.StartsWith("drun_", StringComparison.Ordinal))
                                    return Fail("producer id did not use its own prefix: " + run.Id);
                                seedProducer.Set<DecompositionRun>().Add(run);
                            }
                            seedProducer.SaveChanges();
                        }
                        List<string> producerIds;
                        using (var verifyProducer = new ProducerDbContext(producerOptions))
                            producerIds = verifyProducer.Set<DecompositionRun>().OrderBy(run => run.Id).Select(run => run.Id).ToList();
                        if (producerIds.Count != 3 || producerIds.Distinct(StringComparer.Ordinal).Count() != 3)
                            return Fail("seeded producer ids were not distinct");

                        var create = typeof(ProjectionResult).GetMethods(BindingFlags.Static | BindingFlags.Public)
                            .SingleOrDefault(method => method.Name == "Create");
                        var runIdParameter = create?.GetParameters().SingleOrDefault(parameter => parameter.Name == "runId");
                        if (create is null
                            || runIdParameter is null
                            || !runIdParameter.IsOptional
                            || !runIdParameter.HasDefaultValue
                            || runIdParameter.ParameterType != typeof(string))
                            return Fail("generated ProjectionResult.Create did not allow omitting the optional derived string runId key");

                        var consumerRunIds = new[] { producerIds[0], producerIds[0], producerIds[1], "drun_unrelated" };
                        List<string> consumerIds;
                        using (var seedConsumer = new ConsumerDbContext(consumerOptions)) {
                            seedConsumer.Database.EnsureCreated();
                            foreach (var runId in consumerRunIds)
                                seedConsumer.Set<ProjectionResult>().Add(Must(ProjectionResult.Create(runId: runId)));
                            seedConsumer.Set<ProjectionResult>().Add(Must(ProjectionResult.Create()));
                            seedConsumer.SaveChanges();
                            var rows = seedConsumer.Set<ProjectionResult>().ToList();
                            consumerIds = rows.OrderBy(row => row.Id, StringComparer.Ordinal).Select(row => row.Id).ToList();
                            if (rows.Count != consumerRunIds.Length + 1
                                || rows.Any(row => !row.Id.StartsWith("proj_", StringComparison.Ordinal)
                                    || producerIds.Contains(row.Id, StringComparer.Ordinal))
                                || rows.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != rows.Count)
                                return Fail("consumer ids were not independently prefixed");
                            var linkedRows = rows.Where(row => row.RunId is not null).ToList();
                            if (linkedRows.Count != consumerRunIds.Length
                                || !linkedRows.Select(row => row.RunId!).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(consumerRunIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal))
                                return Fail("seeded consumer rows did not store the derived runId column");
                            if (rows.Count(row => row.RunId is null) != 1)
                                return Fail("seeded consumer rows did not include one unlinked row with a null derived key");
                            if (rows.Count(row => row.RunId == producerIds[0]) != 2)
                                return Fail("seeded consumer rows did not store multiple rows with the same owning key");
                        }

                        var handler = new ConsumerObserveDraftRecordedEventHandler(consumerOptions);
                        var dispatcher = new ProducerDraftRecordedEventDispatcher {
                            ConsumerObserveDraftRecordedHandler = handler.Handle,
                        };

                        using (var producerDb = new ProducerDbContext(producerOptions)) {
                            var actions = new DecompositionRunActions(producerDb, dispatcher);
                            var published = await actions.PublishDraftAsync(producerIds[0], "draft", CancellationToken.None);
                            if (!published.IsSuccess)
                                return Fail("publish p1 failed: " + published.ErrorMessage);
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions)) {
                            var rows = consumerDb.Set<ProjectionResult>().ToList();
                            if (!consumerIds.SequenceEqual(rows.OrderBy(row => row.Id, StringComparer.Ordinal).Select(row => row.Id), StringComparer.Ordinal))
                                return Fail("related dispatch changed the seeded consumer row ids");
                            foreach (var row in rows) {
                                var related = row.RunId == producerIds[0];
                                if (row.DraftRecorded != related)
                                    return Fail($"consumer row {row.Id} DraftRecorded={row.DraftRecorded}; expected {related}");
                            }
                        }
                        using (var producerDb = new ProducerDbContext(producerOptions)) {
                            var actions = new DecompositionRunActions(producerDb, dispatcher);
                            var published = await actions.PublishDraftAsync(producerIds[1], "draft", CancellationToken.None);
                            if (!published.IsSuccess)
                                return Fail("publish p2 failed: " + published.ErrorMessage);
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions)) {
                            foreach (var row in consumerDb.Set<ProjectionResult>().ToList()) {
                                var related = row.RunId == producerIds[0] || row.RunId == producerIds[1];
                                if (row.DraftRecorded != related)
                                    return Fail($"consumer row {row.Id} DraftRecorded={row.DraftRecorded} after second publish; expected {related}");
                            }
                        }

                        // Zero related rows is a successful no-op, never MissingTarget.
                        using (var producerDb = new ProducerDbContext(producerOptions)) {
                            var actions = new DecompositionRunActions(producerDb, dispatcher);
                            var empty = await actions.PublishDraftAsync(producerIds[2], "draft", CancellationToken.None);
                            if (!empty.IsSuccess)
                                return Fail("zero-related dispatch failed: " + empty.ErrorMessage);
                        }
                        using (var producerDb = new ProducerDbContext(producerOptions)) {
                            if (!producerDb.Set<DecompositionRun>().Single(run => run.Id == producerIds[2]).Published)
                                return Fail("zero-related no-op did not persist producer state");
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions)) {
                            var rows = consumerDb.Set<ProjectionResult>().ToList();
                            if (rows.Count != consumerRunIds.Length + 1
                                || !rows.Select(row => row.Id).OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(consumerIds, StringComparer.Ordinal))
                                return Fail("zero-related no-op changed consumer row count or ids");
                            foreach (var row in rows) {
                                var related = row.RunId == producerIds[0] || row.RunId == producerIds[1];
                                if (row.DraftRecorded != related)
                                    return Fail("zero-related no-op mutated a consumer row");
                            }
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
    private static async Task<string> BuildWorkspaceAsync(IReadOnlyDictionary<string, string> files) {
        var directory = HostingTestSupport.TempDir();
        foreach (var (name, source) in files)
            await File.WriteAllTextAsync(Path.Combine(directory, name), source);
        var output = Path.Combine(directory, "out");
        var build = await PolyProcess.BuildAsync(directory, output);
        if (build.ExitCode != 0)
            throw new InvalidOperationException("poly build failed: " + build.Stdout + build.Stderr);
        var solutionBuild = await PolyProcess.RunAsync(new ChildSpec("build",
            [Path.Combine(output, "PolyWorkspace.slnx"), "-warnaserror", "-nodeReuse:false", "-p:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        if (solutionBuild.ExitCode != 0)
            throw new InvalidOperationException("workspace build failed: " + solutionBuild.Stdout + solutionBuild.Stderr);
        return directory;
    }

    private static async Task<ProcessResult> RunHarnessAsync(string directory, string programSource) {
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
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), programSource);
        return await PolyProcess.RunAsync(new ChildSpec("run",
            ["--project", Path.Combine(harness, "Harness.csproj"), "-nodeReuse:false", "--property:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
    }

    private const string ChainAlpha = """
        domain Alpha
        uses sqlite
        public value APayload { Id: Text reason: Text }
        public entity Run key(Id) {
          Id: Text unique prefixed("arun_")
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
          Id: Text unique prefixed("bmid_")
          run: Run optional
          Waiting: stage {
            OnA: action (request: APayload)
              require Length(request.Id) > 0
              require Length(request.reason) > 0
            {
              transition to Observed
            }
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
          Id: Text unique prefixed("gleaf_")
          mid: Mid optional
          Hit: Boolean default(false)
          OnB: action (request: BPayload)
            require Length(request.Id) > 0
          {
            assign Hit to true
          }
        }
        ObserveB: bind Beta MidSeen to OnB request
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_ChainedEvents_PersistBothConsumerDomains_AndMissingDependencyFailsClosed(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = await BuildWorkspaceAsync(new Dictionary<string, string> {
            ["alpha.poly"] = ChainAlpha,
            ["beta.poly"] = ChainBeta,
            ["gamma.poly"] = ChainGamma,
        });
        var run = await RunHarnessAsync(directory, """
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Alpha;
            using Beta;
            using Gamma;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            internal static class Program {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private static async Task<int> Main() {
                    var directory = Path.Combine(Path.GetTempPath(), "polyws_chain_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try {
                        var port = new Port();
                        var alphaOptions = new DbContextOptionsBuilder<AlphaDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "alpha.sqlite")).Options;
                        var betaOptions = new DbContextOptionsBuilder<BetaDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "beta.sqlite")).Options;
                        var gammaOptions = new DbContextOptionsBuilder<GammaDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "gamma.sqlite")).Options;
                        List<string> runIds;
                        using (var seed = new AlphaDbContext(alphaOptions)) {
                            seed.Database.EnsureCreated();
                            for (var index = 0; index < 3; index++)
                                seed.Set<Run>().Add(Must(Run.Create()));
                            seed.SaveChanges();
                            var runs = seed.Set<Run>().ToList().OrderBy(instance => instance.Id, StringComparer.Ordinal).ToList();
                            runIds = runs.Select(instance => instance.Id).ToList();
                            if (runs.Count != 3
                                || runs.Any(instance => !instance.Id.StartsWith("arun_", StringComparison.Ordinal))
                                || runIds.Distinct(StringComparer.Ordinal).Count() != 3)
                                return Fail("seeded alpha run ids were not independently prefixed");
                        }
                        string mid1Id;
                        string mid2Id;
                        string mid3Id;
                        using (var seed = new BetaDbContext(betaOptions)) {
                            seed.Database.EnsureCreated();
                            var mid1 = Must(Mid.Create(runId: runIds[0]));
                            var mid2 = Must(Mid.Create(runId: runIds[1]));
                            var mid3 = Must(Mid.Create(runId: "arun_unrelated"));
                            seed.Set<Mid>().Add(mid1);
                            seed.Set<Mid>().Add(mid2);
                            seed.Set<Mid>().Add(mid3);
                            seed.SaveChanges();
                            mid1Id = mid1.Id;
                            mid2Id = mid2.Id;
                            mid3Id = mid3.Id;
                            var mids = seed.Set<Mid>().ToList();
                            if (mids.Count != 3
                                || mids.Any(mid => !mid.Id.StartsWith("bmid_", StringComparison.Ordinal)
                                    || runIds.Contains(mid.Id, StringComparer.Ordinal))
                                || mids.Select(mid => mid.Id).Distinct(StringComparer.Ordinal).Count() != 3)
                                return Fail("seeded beta mid ids were not independently prefixed");
                        }
                        using (var seed = new GammaDbContext(gammaOptions)) {
                            seed.Database.EnsureCreated();
                            seed.Set<Leaf>().Add(Must(Leaf.Create(midId: mid1Id)));
                            seed.Set<Leaf>().Add(Must(Leaf.Create(midId: mid2Id)));
                            seed.Set<Leaf>().Add(Must(Leaf.Create(midId: "bmid_unrelated")));
                            seed.SaveChanges();
                            var leaves = seed.Set<Leaf>().ToList();
                            if (leaves.Count != 3
                                || leaves.Any(leaf => !leaf.Id.StartsWith("gleaf_", StringComparison.Ordinal)
                                    || leaf.Id == mid1Id || leaf.Id == mid2Id || leaf.Id == mid3Id)
                                || leaves.Select(leaf => leaf.Id).Distinct(StringComparer.Ordinal).Count() != 3)
                                return Fail("seeded gamma leaf ids were not independently prefixed");
                        }

                        var gammaBridge = new GammaObserveBEventHandler(gammaOptions);
                        var betaDispatcher = new BetaMidSeenEventDispatcher {
                            GammaObserveBHandler = gammaBridge.Handle,
                        };
                        var betaBridge = new BetaObserveAEventHandler(
                            betaOptions,
                            db => new MidActions(db, betaDispatcher));
                        var dispatcher = new AlphaAFinishedEventDispatcher {
                            BetaObserveAHandler = betaBridge.Handle,
                        };
                        using (var alphaDb = new AlphaDbContext(alphaOptions)) {
                            var actions = new RunActions(alphaDb, dispatcher);
                            var finished = await actions.FinishAsync(runIds[0], "done", CancellationToken.None);
                            if (!finished.IsSuccess)
                                return Fail("chained finish failed: " + finished.ErrorMessage);
                        }
                        using (var alphaDb = new AlphaDbContext(alphaOptions)) {
                            if (!alphaDb.Set<Run>().Single(instance => instance.Id == runIds[0]).Done)
                                return Fail("producer r1 was not persisted");
                            if (alphaDb.Set<Run>().Single(instance => instance.Id == runIds[1]).Done)
                                return Fail("unrelated producer r2 was mutated");
                        }
                        using (var betaDb = new BetaDbContext(betaOptions)) {
                            if (betaDb.Set<Mid>().Single(instance => instance.Id == mid1Id).CurrentStage != MidStage.Observed)
                                return Fail("related intermediate mid was not persisted");
                            if (betaDb.Set<Mid>().Single(instance => instance.Id == mid2Id).CurrentStage != MidStage.Waiting
                                || betaDb.Set<Mid>().Single(instance => instance.Id == mid3Id).CurrentStage != MidStage.Waiting)
                                return Fail("chained dispatch mutated an unrelated intermediate row");
                        }
                        using (var gammaDb = new GammaDbContext(gammaOptions)) {
                            var leaves = gammaDb.Set<Leaf>().ToList();
                            if (leaves.Count != 3
                                || leaves.Count(leaf => leaf.Hit && leaf.MidId == mid1Id) != 1
                                || leaves.Any(leaf => leaf.MidId != mid1Id && leaf.Hit))
                                return Fail("related final consumer row was not persisted or an unrelated row changed");
                        }

                        var unwiredBridge = new BetaObserveAEventHandler(betaOptions);
                        var unwiredDispatcher = new AlphaAFinishedEventDispatcher {
                            BetaObserveAHandler = unwiredBridge.Handle,
                        };
                        using (var alphaDb = new AlphaDbContext(alphaOptions)) {
                            var actions = new RunActions(alphaDb, unwiredDispatcher);
                            var failed = await actions.FinishAsync(runIds[1], "done", CancellationToken.None);
                            if (failed.IsSuccess || failed.Error?.Kind != DomainFailureKind.MissingHandler)
                                return Fail("missing dependency did not fail MissingHandler");
                        }
                        using (var alphaDb = new AlphaDbContext(alphaOptions)) {
                            if (alphaDb.Set<Run>().Single(instance => instance.Id == runIds[1]).Done)
                                return Fail("missing dependency persisted producer state");
                        }
                        using (var betaDb = new BetaDbContext(betaOptions)) {
                            if (betaDb.Set<Mid>().Single(instance => instance.Id == mid2Id).CurrentStage != MidStage.Waiting)
                                return Fail("missing dependency persisted intermediate state");
                        }
                        using (var gammaDb = new GammaDbContext(gammaOptions)) {
                            if (gammaDb.Set<Leaf>().Single(leaf => leaf.MidId == mid2Id).Hit)
                                return Fail("missing dependency persisted final state");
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
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }

    private const string PortProvider = """
        domain Provider
        uses sqlite
        public value Signal { Id: Text }
        public entity Account key(Id) {
          Id: Text unique prefixed("acct_")
          public action Publish (request: Signal) { }
          public action CheckUsage (quantity: Number) { }
        }
        SignalPublished: event Signal on Account.Publish
        """;

    private const string PortConsumer = """
        domain ConsumerPort
        uses sqlite
        uses provider
        Item: entity key(Id) {
          Id: Text unique prefixed("item_")
          account: Account optional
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

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_OperationPortEventBridge_SuppliesPort_AndMissingPortFailsClosed(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = await BuildWorkspaceAsync(new Dictionary<string, string> {
            ["provider.poly"] = PortProvider,
            ["consumer.poly"] = PortConsumer,
        });
        var run = await RunHarnessAsync(directory, """
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using ConsumerPort;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Generated.Provider;
            using Poly.Runtime;
            using Provider;

            internal static class Program {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private static async Task<int> Main() {
                    var directory = Path.Combine(Path.GetTempPath(), "polyws_port_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try {
                        var providerOptions = new DbContextOptionsBuilder<ProviderDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "provider.sqlite")).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerPortDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "consumer.sqlite")).Options;
                        List<string> accountIds;
                        using (var seed = new ProviderDbContext(providerOptions)) {
                            seed.Database.EnsureCreated();
                            for (var index = 0; index < 2; index++)
                                seed.Set<Account>().Add(Must(Account.Create()));
                            seed.SaveChanges();
                            var accounts = seed.Set<Account>().ToList().OrderBy(account => account.Id, StringComparer.Ordinal).ToList();
                            accountIds = accounts.Select(account => account.Id).ToList();
                            if (accounts.Count != 2
                                || accounts.Any(account => !account.Id.StartsWith("acct_", StringComparison.Ordinal))
                                || accountIds.Distinct(StringComparer.Ordinal).Count() != 2)
                                return Fail("seeded provider account ids were not independently prefixed");
                        }
                        var itemAccountIds = new[] { accountIds[0], accountIds[0], accountIds[1] };
                        List<string> itemIds;
                        using (var seed = new ConsumerPortDbContext(consumerOptions)) {
                            seed.Database.EnsureCreated();
                            foreach (var accountId in itemAccountIds)
                                seed.Set<Item>().Add(Must(Item.Create(accountId: accountId)));
                            seed.SaveChanges();
                            var items = seed.Set<Item>().ToList();
                            itemIds = items.OrderBy(item => item.Id, StringComparer.Ordinal).Select(item => item.Id).ToList();
                            if (items.Count != itemAccountIds.Length
                                || items.Any(item => !item.Id.StartsWith("item_", StringComparison.Ordinal)
                                    || accountIds.Contains(item.Id, StringComparer.Ordinal))
                                || items.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != items.Count)
                                return Fail("seeded consumer item ids were not independently prefixed");
                        }
                        Account account;
                        using (var lookup = new ProviderDbContext(providerOptions))
                            account = lookup.Set<Account>().Single(candidate => candidate.Id == accountIds[0]);
                        var operations = new ProviderOperationsAdapter(account);
                        var bridge = new ConsumerPortObserveEventHandler(
                            consumerOptions,
                            db => new ItemActions(db, operations));
                        var dispatcher = new ProviderSignalPublishedEventDispatcher {
                            ConsumerPortObserveHandler = bridge.Handle,
                        };
                        using (var providerDb = new ProviderDbContext(providerOptions)) {
                            var actions = new AccountActions(providerDb, dispatcher);
                            var published = await actions.PublishAsync(accountIds[0], new Signal { Id = accountIds[0] }, CancellationToken.None);
                            if (!published.IsSuccess)
                                return Fail("operation-port publish failed: " + published.ErrorMessage);
                        }
                        using (var consumerDb = new ConsumerPortDbContext(consumerOptions)) {
                            var items = consumerDb.Set<Item>().ToList();
                            if (items.Count != itemAccountIds.Length
                                || !items.Select(item => item.Id).OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(itemIds, StringComparer.Ordinal))
                                return Fail("operation-port dispatch changed consumer row count or ids");
                            foreach (var item in items) {
                                var related = item.AccountId == accountIds[0];
                                if (item.Done != related)
                                    return Fail($"operation-port consumer {item.Id} Done={item.Done}; expected {related}");
                            }
                        }
                        var unwired = new ConsumerPortObserveEventHandler(consumerOptions);
                        var failed = unwired.Handle(new EventEnvelope<Signal>(
                            "e1", "provider", "SignalPublished", "k1", new Signal { Id = accountIds[1] }, accountIds[1]));
                        if (failed.Succeeded || failed.ErrorKind != ContractErrorKind.MissingHandler)
                            return Fail("missing operation port did not fail MissingHandler");
                        using (var consumerDb = new ConsumerPortDbContext(consumerOptions)) {
                            var items = consumerDb.Set<Item>().ToList();
                            if (items.Count != itemAccountIds.Length
                                || items.Count(item => item.Done) != 2
                                || items.Any(item => item.AccountId == accountIds[1] && item.Done))
                                return Fail("missing operation port persisted consumer state");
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
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }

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
        domain ConsumerBad
        uses sqlite
        uses producer
        Item: entity {
          run: Run optional
          done: Boolean default(false)
          OnP: action (request: P) { assign done to true }
        }
        Observe: bind Producer PFinished to OnP request
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_RelationshipBridge_ShadowKeyMatchesCompanionAndUpdatesOnlyRelatedRows(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = await BuildWorkspaceAsync(new Dictionary<string, string> {
            ["producer.poly"] = BadIdProducer,
            ["consumer.poly"] = BadIdConsumer,
        });
        var run = await RunHarnessAsync(directory, """
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Linq;
            using ConsumerBad;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Generated.Producer;
            using Poly.Runtime;
            using Producer;

            internal static class Program {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private static int Main() {
                    var directory = Path.Combine(Path.GetTempPath(), "polyws_allinst_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try {
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerBadDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "consumer.sqlite")).Options;
                        List<int> shadowKeys;
                        using (var seed = new ConsumerBadDbContext(consumerOptions)) {
                            seed.Database.EnsureCreated();
                            var runIds = new[] { "run_abc", "run_abc", "other", "unrelated" };
                            foreach (var runId in runIds)
                                seed.Set<Item>().Add(Must(Item.Create(runId: runId)));
                            seed.SaveChanges();
                            shadowKeys = seed.Set<Item>().OrderBy(item => EF.Property<int>(item, "Id"))
                                .Select(item => EF.Property<int>(item, "Id")).ToList();
                            if (shadowKeys.Count != runIds.Length || shadowKeys.Distinct().Count() != shadowKeys.Count)
                                return Fail("seeded shadow-key consumer rows did not persist");
                        }
                        var handler = new ConsumerBadObserveEventHandler(consumerOptions);
                        var valid = handler.Handle(new EventEnvelope<P>(
                            "e0", "producer", "PFinished", "k0", new P { Reason = "ok" }, "run_abc"));
                        if (!valid.Succeeded)
                            return Fail("relationship dispatch failed: " + valid.ErrorMessage);
                        using (var verify = new ConsumerBadDbContext(consumerOptions)) {
                            var items = verify.Set<Item>()
                                .OrderBy(item => EF.Property<int>(item, "Id"))
                                .Select(item => new { Key = EF.Property<int>(item, "Id"), item.RunId, item.Done })
                                .ToList();
                            if (items.Count != shadowKeys.Count
                                || !items.Select(item => item.Key).SequenceEqual(shadowKeys))
                                return Fail("relationship dispatch changed consumer row count or shadow keys");
                            foreach (var item in items) {
                                var related = item.RunId == "run_abc";
                                if (item.Done != related)
                                    return Fail($"shadow-key row {item.Key} Done={item.Done}; expected {related}");
                            }
                        }
                        var empty = handler.Handle(new EventEnvelope<P>(
                            "e2", "producer", "PFinished", "k2", new P { Reason = "none" }, "run_missing"));
                        if (!empty.Succeeded)
                            return Fail("zero-related shadow-key dispatch did not succeed");
                        using (var verify = new ConsumerBadDbContext(consumerOptions)) {
                            var items = verify.Set<Item>().ToList();
                            if (items.Count != shadowKeys.Count || items.Count(item => item.Done) != 2)
                                return Fail("zero-related dispatch mutated consumer rows");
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
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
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
    [Timeout(600_000)]
    public async Task BuiltWorkspace_RequiredRelationshipRequiresRunIdAndRoutesOnlyRelatedRows(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = await BuildWorkspaceAsync(new Dictionary<string, string> {
            ["producer.poly"] = Producer,
            ["consumer.poly"] = RequiredConsumer,
        });
        var output = Path.Combine(directory, "out");

        // A required relationship derives a required stored key: non-nullable CLR property,
        // required Create parameter, mapped required DB column and non-unique index.
        var entitySource = await File.ReadAllTextAsync(Path.Combine(output, "Consumer", "ProjectionResult.cs"));
        await Assert.That(entitySource).Contains("public string RunId { get; private set; } = default!;");
        await Assert.That(entitySource).Contains("public static DomainResult<ProjectionResult> Create(string runId)");
        await Assert.That(entitySource).Contains("DomainFailure.Required(\"'runId' is required.\", \"ProjectionResult.runId\")");
        var dbContextSource = await File.ReadAllTextAsync(Path.Combine(output, "Consumer", "ConsumerDbContext.cs"));
        await Assert.That(dbContextSource).Contains("b.Property(x => x.RunId).HasColumnType(\"TEXT\").IsRequired();");
        await Assert.That(dbContextSource).Contains("b.HasIndex(x => x.RunId);");

        var run = await RunHarnessAsync(directory, """
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Linq;
            using System.Reflection;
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
                    var directory = Path.Combine(Path.GetTempPath(), "polyws_reqbridge_" + Guid.NewGuid().ToString("N"));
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
                            for (var index = 0; index < 3; index++)
                                seedProducer.Set<DecompositionRun>().Add(Must(DecompositionRun.Create()));
                            seedProducer.SaveChanges();
                        }
                        List<string> producerIds;
                        using (var verifyProducer = new ProducerDbContext(producerOptions))
                            producerIds = verifyProducer.Set<DecompositionRun>().OrderBy(run => run.Id).Select(run => run.Id).ToList();
                        if (producerIds.Count != 3 || producerIds.Distinct(StringComparer.Ordinal).Count() != 3)
                            return Fail("seeded producer ids were not distinct");

                        var create = typeof(ProjectionResult).GetMethods(BindingFlags.Static | BindingFlags.Public)
                            .SingleOrDefault(method => method.Name == "Create");
                        var runIdParameter = create?.GetParameters().SingleOrDefault(parameter => parameter.Name == "runId");
                        if (create is null
                            || create.GetParameters().Length != 1
                            || runIdParameter is null
                            || runIdParameter.IsOptional
                            || runIdParameter.HasDefaultValue
                            || runIdParameter.ParameterType != typeof(string))
                            return Fail("generated ProjectionResult.Create did not require the derived string runId key");

                        var consumerRunIds = new[] { producerIds[0], producerIds[0], producerIds[1], "drun_unrelated" };
                        List<string> consumerIds;
                        using (var seedConsumer = new ConsumerDbContext(consumerOptions)) {
                            seedConsumer.Database.EnsureCreated();
                            foreach (var runId in consumerRunIds)
                                seedConsumer.Set<ProjectionResult>().Add(Must(ProjectionResult.Create(runId: runId)));
                            seedConsumer.SaveChanges();
                            var rows = seedConsumer.Set<ProjectionResult>().ToList();
                            consumerIds = rows.OrderBy(row => row.Id, StringComparer.Ordinal).Select(row => row.Id).ToList();
                            if (rows.Count != consumerRunIds.Length
                                || rows.Any(row => !row.Id.StartsWith("proj_", StringComparison.Ordinal)
                                    || producerIds.Contains(row.Id, StringComparer.Ordinal))
                                || rows.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != rows.Count)
                                return Fail("consumer ids were not independently prefixed");
                            if (!rows.Select(row => row.RunId).OrderBy(id => id, StringComparer.Ordinal)
                                    .SequenceEqual(consumerRunIds.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal))
                                return Fail("seeded consumer rows did not store the derived runId column");
                            if (rows.Count(row => row.RunId == producerIds[0]) != 2)
                                return Fail("seeded consumer rows did not store multiple rows with the same owning key");
                        }

                        var handler = new ConsumerObserveDraftRecordedEventHandler(consumerOptions);
                        var dispatcher = new ProducerDraftRecordedEventDispatcher {
                            ConsumerObserveDraftRecordedHandler = handler.Handle,
                        };

                        using (var producerDb = new ProducerDbContext(producerOptions)) {
                            var actions = new DecompositionRunActions(producerDb, dispatcher);
                            var published = await actions.PublishDraftAsync(producerIds[0], "draft", CancellationToken.None);
                            if (!published.IsSuccess)
                                return Fail("publish p1 failed: " + published.ErrorMessage);
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions)) {
                            var rows = consumerDb.Set<ProjectionResult>().ToList();
                            if (rows.Count != consumerRunIds.Length
                                || !rows.Select(row => row.Id).OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(consumerIds, StringComparer.Ordinal))
                                return Fail("required relationship dispatch changed seeded row count or ids");
                            foreach (var row in rows) {
                                var related = row.RunId == producerIds[0];
                                if (row.DraftRecorded != related)
                                    return Fail($"required row {row.Id} DraftRecorded={row.DraftRecorded}; expected {related}");
                            }
                        }

                        using (var producerDb = new ProducerDbContext(producerOptions)) {
                            var actions = new DecompositionRunActions(producerDb, dispatcher);
                            var published = await actions.PublishDraftAsync(producerIds[1], "draft", CancellationToken.None);
                            if (!published.IsSuccess)
                                return Fail("publish p2 failed: " + published.ErrorMessage);
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions)) {
                            foreach (var row in consumerDb.Set<ProjectionResult>().ToList()) {
                                var related = row.RunId == producerIds[0] || row.RunId == producerIds[1];
                                if (row.DraftRecorded != related)
                                    return Fail($"required row {row.Id} DraftRecorded={row.DraftRecorded} after second publish; expected {related}");
                            }
                        }

                        using (var producerDb = new ProducerDbContext(producerOptions)) {
                            var actions = new DecompositionRunActions(producerDb, dispatcher);
                            var empty = await actions.PublishDraftAsync(producerIds[2], "draft", CancellationToken.None);
                            if (!empty.IsSuccess)
                                return Fail("zero-related required dispatch failed: " + empty.ErrorMessage);
                        }
                        using (var producerDb = new ProducerDbContext(producerOptions)) {
                            if (!producerDb.Set<DecompositionRun>().Single(run => run.Id == producerIds[2]).Published)
                                return Fail("zero-related required no-op did not persist producer state");
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions)) {
                            var rows = consumerDb.Set<ProjectionResult>().ToList();
                            if (rows.Count != consumerRunIds.Length
                                || !rows.Select(row => row.Id).OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(consumerIds, StringComparer.Ordinal))
                                return Fail("zero-related required no-op changed consumer row count or ids");
                            foreach (var row in rows) {
                                var related = row.RunId == producerIds[0] || row.RunId == producerIds[1];
                                if (row.DraftRecorded != related)
                                    return Fail("zero-related required no-op mutated a consumer row");
                            }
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
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }
}
