using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>Directory-as-workspace compilation through the built <c>poly</c> host: sibling uses resolve in one workspace.</summary>
[NotInParallel("ChildProcessSlots")]
public class PolyWorkspaceProcessTests {
    private const string Billing = """
        domain Billing

        public value ChargeRequest {
          Amount: Number
        }

        public entity Ledger key(Id) {
          Id: Text
          public action Charge (request: ChargeRequest) {
          }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses billing

        Meter: entity {
          Id: Text
          ledger: Ledger optional
          Charge: action (request: ChargeRequest) {
            invoke ledger.Charge(request: request)
          }
        }
        """;

    private static Task<ProcessResult> Poly(params string[] args) =>
        PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, args));

    [Test]
    public async Task CheckAndBuild_DirectoryWorkspace_ResolveSiblingContract() {
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), Billing);
        await File.WriteAllTextAsync(Path.Combine(directory, "mcp.poly"), Mcp);

        var check = await Poly("check", directory, "--warn-as-error");
        await Assert.That(check.ExitCode).IsEqualTo(0).Because(check.Stdout + check.Stderr);

        var output = Path.Combine(directory, "out");
        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);
        await Assert.That(File.Exists(Path.Combine(output, "Billing", "Ledger.cs"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(output, "Mcp", "Meter.cs"))).IsTrue();
        // Mcp has no local scaffolding types, so the empty Poly.Types.cs is not emitted (#1582).
        await Assert.That(File.Exists(Path.Combine(output, "Mcp", "Poly.Types.cs"))).IsFalse();
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(output, "Mcp", "GlobalUsings.cs")))
            .Contains("ChargeRequest = global::Poly.Generated.Billing.ChargeRequest");
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(output, "Contracts", "Billing.cs")))
            .Contains("public readonly record struct ChargeRequest");
    }

    [Test]
    public async Task Build_DirectoryWorkspace_ImportedPublicEnumAndReference_BuildsCleanly() {
        const string billing = """
            domain Billing

            public enum Meter { Documents, Writes }

            public value UsageCharge {
              Meter: Meter
              Quantity: Number
            }

            public entity Entitlement key(Id) {
              Id: Text
              Limit: Number
              public action View (request: UsageCharge) {
              }
            }
            """;
        const string mcp = """
            domain Mcp
            uses billing

            EntitlementQuery: value {
              Entitlement: EntitlementRef
            }
            Quota: entity {
              Id: Text
              entitlement: Entitlement optional
              Meter: Meter
              Last: Meter default(Documents)
              View: action (request: UsageCharge) {
                invoke entitlement.View(request: request)
              }
              Ask: action (query: EntitlementQuery) { }
            }
            """;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), billing);
        await File.WriteAllTextAsync(Path.Combine(directory, "mcp.poly"), mcp);
        var output = Path.Combine(directory, "out");

        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        await EmittedProjectTests.SdkBuild(Path.Combine(output, "Mcp"));
        var types = await File.ReadAllTextAsync(Path.Combine(output, "Mcp", "Poly.Types.cs"));
        await Assert.That(types).DoesNotContain("public enum Meter");
        await Assert.That(types).DoesNotContain("public record EntitlementRef");
        var aliases = await File.ReadAllTextAsync(Path.Combine(output, "Mcp", "GlobalUsings.cs"));
        await Assert.That(aliases).Contains("Meter = global::Poly.Generated.Billing.Meter");
        await Assert.That(aliases).Contains("EntitlementRef = global::Poly.Generated.Billing.EntitlementRef");
        var contract = await File.ReadAllTextAsync(Path.Combine(output, "Contracts", "Billing.cs"));
        await Assert.That(contract).Contains("public enum Meter");
        await Assert.That(contract).Contains("public readonly record struct EntitlementRef");
    }

    [Test]
    public async Task Check_DirectoryWorkspace_CycleAndUnknownUses_FailClosed() {
        var cycle = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(cycle, "a.poly"), "domain Alpha\nuses beta\n\nThing: entity { Name: Text }\n");
        await File.WriteAllTextAsync(Path.Combine(cycle, "b.poly"), "domain Beta\nuses alpha\n\nThing: entity { Name: Text }\n");
        var cycleRun = await Poly("check", cycle);
        await Assert.That(cycleRun.ExitCode).IsEqualTo(1);
        await Assert.That(cycleRun.Stdout).Contains("DSL0004");
        await Assert.That(cycleRun.Stdout).Contains("cycle");

        var unknown = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(unknown, "billing.poly"), "domain Billing\n\nThing: entity { Name: Text }\n");
        await File.WriteAllTextAsync(Path.Combine(unknown, "mcp.poly"), "domain Mcp\nuses nope\n\nThing: entity { Name: Text }\n");
        var unknownRun = await Poly("check", unknown);
        await Assert.That(unknownRun.ExitCode).IsEqualTo(1);
        await Assert.That(unknownRun.Stdout).Contains("DSL0002");
        await Assert.That(unknownRun.Stdout).Contains("billing");
        await Assert.That(unknownRun.Stdout).Contains("http");
    }

    private const string V13Authoring = """
        domain Authoring

        public value ProposalAcceptedPayload {
          documentId: Text
          revision: Number
        }

        public entity Proposal key(Id) {
          Id: Text
          Open: stage {
            public action Accept (request: ProposalAcceptedPayload) {
              transition to Accepted
            }
          }
          Accepted: stage { }
        }

        ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accepted
        """;

    private const string V13Realtime = """
        domain Realtime
        uses authoring

        DocumentFeed: entity {
          Id: Text
          documentId: Text default("")
          proposal: Proposal optional
          Revision: Number default(0)
          Accepted: action (request: ProposalAcceptedPayload) {
            assign Revision to 7
          }
        }

        ObserveProposalAccepted: bind Authoring ProposalAccepted to Accepted request
        """;

    private const string V13Billing = """
        domain Billing

        public enum Meter { Documents, Writes }

        public value UsageCharge {
          Meter: Meter
          Quantity: Number
        }

        public entity Entitlement key(Id) {
          Id: Text
          Limit: Number
          public action View (request: UsageCharge) {
          }
        }
        """;

    private const string V13Mcp = """
        domain Mcp
        uses billing

        Quota: entity {
          Id: Text
          entitlement: Entitlement optional
          LastLimit: Number default(0)
          Check: action (request: UsageCharge) {
            assign LastLimit to 5
            invoke entitlement.View(request: request)
          }
        }
        """;

    [Test]
    public async Task Build_DirectoryWorkspace_EventAndQuerySeams_BuildsCleanWorkspaceSolution() {
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "authoring.poly"), V13Authoring);
        await File.WriteAllTextAsync(Path.Combine(directory, "realtime.poly"), V13Realtime);
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), V13Billing);
        await File.WriteAllTextAsync(Path.Combine(directory, "mcp.poly"), V13Mcp);
        var output = Path.Combine(directory, "out");

        var check = await Poly("check", directory, "--warn-as-error");
        await Assert.That(check.ExitCode).IsEqualTo(0).Because(check.Stdout + check.Stderr);
        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);
        await Assert.That(File.Exists(Path.Combine(output, "PolyWorkspace.slnx"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(output, "Contracts", "Contracts.csproj"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(output, "Host", "Host.csproj"))).IsTrue();
        var host = await File.ReadAllTextAsync(Path.Combine(output, "Host", "WorkspaceHost.cs"));
        await Assert.That(host).DoesNotContain("WorkspaceExecutionContext");
        await Assert.That(host).DoesNotContain("AsyncLocal");
        await Assert.That(host).Contains("AuthoringProposalAcceptedEventDispatcher");
        await Assert.That(host).DoesNotContain("OperationsAdapter");
        var integration = await File.ReadAllTextAsync(Path.Combine(output, "Host", "WorkspaceIntegration.cs"));
        await Assert.That(integration).Contains("BillingEntitlementAccessAdapter");
        await Assert.That(integration).DoesNotContain("OperationsAdapter");
        await Assert.That(integration).Contains("ObserveProposalAcceptedEventHandler");
        await Assert.That(host).DoesNotContain("WorkspaceOutbox");
        await Assert.That(host).DoesNotContain("IOutbox");
        var contracts = await File.ReadAllTextAsync(Path.Combine(output, "Contracts", "Contracts.cs"));
        await Assert.That(contracts).Contains("TransactionalOutbox");
        await Assert.That(contracts).Contains("TransactionalOutboxBoundary");
        await Assert.That(contracts).Contains("ThirdPartyApi");
        await Assert.That(contracts).Contains("CrossServiceRelay");
        await Assert.That(contracts).DoesNotContain("OwnedInProcess");
        await Assert.That(contracts).DoesNotContain("OutboxIntent");

        await EmittedProjectTests.SdkBuild(output);
    }

    [Test]
    public async Task Build_DirectoryWorkspace_GeneratedHost_RunsSynchronousDispatchAndTransactionalOutboxBoundaries() {
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "authoring.poly"), V13Authoring);
        await File.WriteAllTextAsync(Path.Combine(directory, "realtime.poly"), V13Realtime);
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), V13Billing);
        await File.WriteAllTextAsync(Path.Combine(directory, "mcp.poly"), V13Mcp);
        var output = Path.Combine(directory, "out");
        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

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
                <ProjectReference Include="../out/Contracts/Contracts.csproj" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), """
            using System;
            using Poly.Generated.Authoring;
            using Poly.Generated.Billing;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            internal static class Program {
                private static int Main() {
                    var seenKey = "";
                    var dispatcher = new AuthoringProposalAcceptedEventDispatcher {
                        RealtimeObserveProposalAcceptedHandler = envelope => {
                            seenKey = envelope.IdempotencyKey;
                            return ContractCallResult.Success();
                        },
                    };
                    var payload = new ProposalAcceptedPayload { DocumentId = "doc_1", Revision = 42 };
                    var ok = dispatcher.Dispatch(new EventEnvelope<ProposalAcceptedPayload>("e1", "authoring", "ProposalAccepted", "key1", payload));
                    if (!ok.Succeeded || seenKey != "key1") {
                        Console.Error.WriteLine("synchronous dispatch failed");
                        return 1;
                    }
                    var failed = new AuthoringProposalAcceptedEventDispatcher {
                        RealtimeObserveProposalAcceptedHandler = _ => ContractCallResult.Failure("boom", DomainFailureKind.Constraint),
                    };
                    var failure = failed.Dispatch(new EventEnvelope<ProposalAcceptedPayload>("e2", "authoring", "ProposalAccepted", "key2", payload));
                    if (failure.Succeeded || failure.ErrorMessage != "boom" || failure.ErrorKind != DomainFailureKind.Constraint) {
                        Console.Error.WriteLine("failure propagation failed");
                        return 2;
                    }
                    var missing = new AuthoringProposalAcceptedEventDispatcher {
                        RealtimeObserveProposalAcceptedHandler = null!,
                    }.Dispatch(new EventEnvelope<ProposalAcceptedPayload>("e3", "authoring", "ProposalAccepted", "key3", payload));
                    if (missing.Succeeded || missing.ErrorKind != DomainFailureKind.MissingHandler) {
                        Console.Error.WriteLine("missing handler did not fail closed");
                        return 3;
                    }
                    if (typeof(IBillingEntitlementAccess).GetMethod("ViewAsync") is null) {
                        Console.Error.WriteLine("direct access interface missing");
                        return 4;
                    }
                    try {
                        TransactionalOutboxBoundary.RequireExternal((OutboxBoundaryKind)0);
                        Console.Error.WriteLine("invalid boundary accepted");
                        return 5;
                    }
                    catch (ArgumentOutOfRangeException) { }
                    try {
                        _ = new TestOutbox((OutboxBoundaryKind)0);
                        Console.Error.WriteLine("invalid outbox boundary accepted");
                        return 6;
                    }
                    catch (ArgumentOutOfRangeException) { }
                    var outbox = new TestOutbox(OutboxBoundaryKind.ThirdPartyApi);
                    try {
                        outbox.AppendInTransaction(new UnitOfWork { IsActive = false },
                            new TransactionalOutboxRecord("e", "authoring", "ProposalAccepted", "key", "Payload", "{}"));
                        Console.Error.WriteLine("inactive unit of work accepted");
                        return 7;
                    }
                    catch (InvalidOperationException) { }
                    if (outbox.Appends != 0) {
                        Console.Error.WriteLine("inactive append reached store");
                        return 8;
                    }
                    outbox.AppendInTransaction(new UnitOfWork { IsActive = true },
                        new TransactionalOutboxRecord("e2", "authoring", "ProposalAccepted", "key2", "Payload", "{}"));
                    if (outbox.Appends != 1) {
                        Console.Error.WriteLine("active append did not reach store");
                        return 9;
                    }
                    Console.WriteLine("ok");
                    return 0;
                }

                private sealed class UnitOfWork : IStorageUnitOfWork {
                    public bool IsActive { get; init; }
                }

                private sealed class TestOutbox : TransactionalOutbox {
                    public TestOutbox(OutboxBoundaryKind boundary) : base(boundary) { }
                    public int Appends { get; private set; }
                    protected override void AppendCore(IStorageUnitOfWork unitOfWork, TransactionalOutboxRecord record) {
                        Appends++;
                    }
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

    [Test]
    public async Task Build_DirectoryWorkspace_SingleRuntime_TypedHostOperationsAndEvents_FromExternalCaller() {
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "authoring.poly"),
            V13Authoring.Replace("domain Authoring\n", "domain Authoring\nuses sqlite\n"));
        await File.WriteAllTextAsync(Path.Combine(directory, "realtime.poly"),
            V13Realtime.Replace("domain Realtime\n", "domain Realtime\nuses sqlite\n"));
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), V13Billing);
        await File.WriteAllTextAsync(Path.Combine(directory, "mcp.poly"), V13Mcp);
        var output = Path.Combine(directory, "out");

        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        // #1547: exactly one shared runtime project/source, referenced by every generated project.
        await Assert.That(File.Exists(Path.Combine(output, "Poly.Runtime", "Poly.Runtime.csproj"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(output, "Poly.Runtime", "Poly.Runtime.cs"))).IsTrue();
        foreach (var domain in new[] { "Authoring", "Realtime", "Billing", "Mcp" }) {
            var project = await File.ReadAllTextAsync(Path.Combine(output, domain, $"{domain}.csproj"));
            await Assert.That(project).Contains("../Poly.Runtime/Poly.Runtime.csproj");
            await Assert.That(project).Contains("../Contracts/Contracts.csproj");
            await Assert.That(File.Exists(Path.Combine(output, domain, "Poly.Runtime.cs"))).IsFalse();
        }

        // #1545/#1547: the whole PolyWorkspace.slnx builds with warnings as errors and no CS0433.
        var solutionBuild = await PolyProcess.RunAsync(new ChildSpec("build",
            [output, "-warnaserror", "-nodeReuse:false", "-p:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(solutionBuild.ExitCode).IsEqualTo(0).Because(solutionBuild.Stdout + solutionBuild.Stderr);
        await Assert.That(solutionBuild.Stdout + solutionBuild.Stderr).DoesNotContain("CS0433");

        // #1546/#1545: an external host referencing only Host creates entities, runs a typed
        // direct cross-domain call through the generated access adapter and Host, invokes the
        // consumer action, and propagates a producer action's contract event synchronously.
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
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Authoring;
            using Poly.Generated.Billing;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;
            using System.Collections.Generic;
            using Authoring;
            using Billing;
            using Mcp;
            using Realtime;

            internal static class Program {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) => false;
                }
                private static int Main() {
                    var port = new Port();
                    // #1547: a caller seeing only Host resolves one Poly.Runtime type family.
                    if (!DomainResult.Success().IsSuccess) return 1;

                    // #1546: factories, entities, actions and DbContexts are public, and host wiring is
                    // threaded as action parameters instead of mutable properties on the EF entity.
                    if (!typeof(AuthoringDbContext).IsPublic) return 2;
                    using (var context = new AuthoringDbContext(
                        new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite("Data Source=:memory:").Options)) {
                        if (context.Model.FindEntityType(typeof(Proposal)) is null) return 13;
                    }
                    var proposal = Proposal.Create("prop_p1", port);
                    if (!proposal.IsSuccess) return 3;
                    var secondProposal = Proposal.Create("prop_p2", port);
                    if (!secondProposal.IsSuccess) return 24;
                    var proposalId = proposal.Value!.Id;
                    var secondProposalId = secondProposal.Value!.Id;
                    if (!proposalId.StartsWith("prop_", StringComparison.Ordinal)
                        || !secondProposalId.StartsWith("prop_", StringComparison.Ordinal)
                        || proposalId == secondProposalId) return 25;
                    var dbPath = Path.Combine(Path.GetTempPath(), "polyws_" + Guid.NewGuid().ToString("N") + ".sqlite");
                    var realtimePath = Path.Combine(Path.GetTempPath(), "polyws_rt_" + Guid.NewGuid().ToString("N") + ".sqlite");
                    var authoringOptions = new DbContextOptionsBuilder<AuthoringDbContext>()
                        .UseSqlite("Data Source=" + dbPath).Options;
                    var realtimeOptions = new DbContextOptionsBuilder<RealtimeDbContext>()
                        .UseSqlite("Data Source=" + realtimePath).Options;
                    try {
                        string feed1Id;
                        string feed2Id;
                        string feed3Id;
                        using (var seedRealtime = new RealtimeDbContext(realtimeOptions)) {
                            seedRealtime.Database.EnsureCreated();
                            var feed1 = DocumentFeed.Create("feed_p1", documentId: "doc_1", proposalId: proposalId);
                            var feed2 = DocumentFeed.Create("feed_p2", documentId: "doc_3", proposalId: secondProposalId);
                            var feed3 = DocumentFeed.Create("feed_p3", documentId: "doc_other", proposalId: "prop_unrelated");
                            if (!feed1.IsSuccess || !feed2.IsSuccess || !feed3.IsSuccess) return 4;
                            feed1Id = feed1.Value!.Id;
                            feed2Id = feed2.Value!.Id;
                            feed3Id = feed3.Value!.Id;
                            if (!feed1Id.StartsWith("feed_", StringComparison.Ordinal)
                                || !feed2Id.StartsWith("feed_", StringComparison.Ordinal)
                                || !feed3Id.StartsWith("feed_", StringComparison.Ordinal)
                                || feed1Id == proposalId || feed1Id == secondProposalId
                                || feed1Id == feed2Id || feed1Id == feed3Id || feed2Id == feed3Id)
                                return 26;
                            seedRealtime.Set<DocumentFeed>().Add(feed1.Value!);
                            seedRealtime.Set<DocumentFeed>().Add(feed2.Value!);
                            seedRealtime.Set<DocumentFeed>().Add(feed3.Value!);
                            seedRealtime.SaveChanges();
                        }

                        // #1545: producer event -> generated dispatcher -> bound consumer persistence handler.
                        var targetHandler = new RealtimeObserveProposalAcceptedEventHandler(realtimeOptions);
                        var dispatcher = new AuthoringProposalAcceptedEventDispatcher {
                            RealtimeObserveProposalAcceptedHandler = targetHandler.Handle,
                        };
                        var accepted = proposal.Value!.Accept(new ProposalAcceptedPayload {
                            DocumentId = "doc_1",
                            Revision = 42,
                        }, dispatcher);
                        if (!accepted.IsSuccess) return 5;
                        using (var verifyRealtime = new RealtimeDbContext(realtimeOptions)) {
                            if (verifyRealtime.Set<DocumentFeed>().Count() != 3) return 27;
                            if (verifyRealtime.Set<DocumentFeed>().Single(f => f.Id == feed1Id).Revision != 7) return 6;
                            if (verifyRealtime.Set<DocumentFeed>().Single(f => f.Id == feed2Id).Revision != 0) return 23;
                            if (verifyRealtime.Set<DocumentFeed>().Single(f => f.Id == feed3Id).Revision != 0) return 28;
                        }

                        // #1578: a failed synchronous handler returns its failure before the caller saves; the
                        // plain POCO producer's in-memory mutation is discarded with the scoped DbContext and a
                        // fresh unit of work still sees the committed (Open) row.
                        var failingDispatcher = new AuthoringProposalAcceptedEventDispatcher {
                            RealtimeObserveProposalAcceptedHandler = _ => ContractCallResult.Failure("boom", DomainFailureKind.Constraint),
                        };
                        using (var seed = new AuthoringDbContext(authoringOptions)) {
                            seed.Database.EnsureCreated();
                            seed.Set<Proposal>().Add(secondProposal.Value!);
                            seed.SaveChanges();
                        }
                        using (var failedDb = new AuthoringDbContext(authoringOptions)) {
                            var loaded = failedDb.Set<Proposal>().Single(p => p.Id == secondProposalId);
                            var failedAccept = loaded.Accept(new ProposalAcceptedPayload {
                                DocumentId = "doc_2",
                                Revision = 1,
                            }, failingDispatcher);
                            if (failedAccept.IsSuccess || failedAccept.Error?.Message != "boom") return 16;
                            // The failed unit of work never saves and its scoped DbContext is discarded.
                        }
                        using (var verify = new AuthoringDbContext(authoringOptions)) {
                            var reloaded = verify.Set<Proposal>().Single(p => p.Id == secondProposalId);
                            if (reloaded.CurrentStage != ProposalStage.Open) return 17;
                        }
                        using (var verifyRealtime = new RealtimeDbContext(realtimeOptions)) {
                            var rows = verifyRealtime.Set<DocumentFeed>().ToList();
                            if (rows.Single(f => f.Id == feed1Id).Revision != 7
                                || rows.Single(f => f.Id == feed2Id).Revision != 0
                                || rows.Single(f => f.Id == feed3Id).Revision != 0) return 29;
                        }
                        using (var retryDb = new AuthoringDbContext(authoringOptions)) {
                            var loaded = retryDb.Set<Proposal>().Single(p => p.Id == secondProposalId);
                            var retry = loaded.Accept(new ProposalAcceptedPayload {
                                DocumentId = "doc_3",
                                Revision = 1,
                            }, dispatcher);
                            if (!retry.IsSuccess) return 20;
                            retryDb.SaveChanges();
                        }
                        using (var finalDb = new AuthoringDbContext(authoringOptions)) {
                            var reloaded = finalDb.Set<Proposal>().Single(p => p.Id == secondProposalId);
                            if (reloaded.CurrentStage != ProposalStage.Accepted) return 21;
                        }
                        using (var finalRealtime = new RealtimeDbContext(realtimeOptions)) {
                            var rows = finalRealtime.Set<DocumentFeed>().ToList();
                            if (rows.Count != 3) return 30;
                            if (rows.Single(f => f.Id == feed1Id).Revision != 7) return 31;
                            if (rows.Single(f => f.Id == feed2Id).Revision != 7) return 22;
                            if (rows.Single(f => f.Id == feed3Id).Revision != 0) return 32;
                        }
                    }
                    finally {
                        if (File.Exists(dbPath)) File.Delete(dbPath);
                        if (File.Exists(realtimePath)) File.Delete(realtimePath);
                    }

                    // #1576: direct cross-domain access uses the generated access adapter over the
                    // producer context; a missing producer row is MissingTarget.
                    var providerPath = Path.Combine(Path.GetTempPath(), "polyws_billing_" + Guid.NewGuid().ToString("N") + ".sqlite");
                    try {
                        var providerOptions = new DbContextOptionsBuilder<BillingDbContext>()
                            .UseSqlite("Data Source=" + providerPath).Options;
                        var entitlement = Entitlement.Create("e1", 10, port);
                        if (!entitlement.IsSuccess) return 7;
                        using (var seed = new BillingDbContext(providerOptions)) {
                            seed.Database.EnsureCreated();
                            seed.Set<Entitlement>().Add(entitlement.Value!);
                            seed.SaveChanges();
                        }
                        var quota = Quota.Create("q1", "e1");
                        if (!quota.IsSuccess) return 8;
                        var request = new UsageCharge { Meter = Meter.Documents, Quantity = 3 };
                        var provider = new BillingEntitlementAccessAdapter(providerOptions);
                        if (!provider.ViewAsync("e1", request).GetAwaiter().GetResult().IsSuccess) return 9;
                        var missingTarget = provider.ViewAsync("missing", request).GetAwaiter().GetResult();
                        if (missingTarget.IsSuccess || missingTarget.Error?.Kind != DomainFailureKind.MissingTarget) return 14;
                        if (!quota.Value!.Check(request, provider).GetAwaiter().GetResult().IsSuccess) return 10;
                        if (quota.Value.LastLimit != 5) return 11;
                        var unwired = Quota.Create("q2", "missing");
                        if (!unwired.IsSuccess) return 18;
                        var missingHandler = unwired.Value!.Check(request, provider).GetAwaiter().GetResult();
                        if (missingHandler.IsSuccess || missingHandler.Error?.Kind != DomainFailureKind.MissingTarget) return 19;
                    }
                    finally {
                        if (File.Exists(providerPath)) File.Delete(providerPath);
                    }
                    Console.WriteLine("ok");
                    return 0;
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

    [Test]
    public async Task Build_DirectoryWorkspace_PropertyNamesShadowingTypes_BuildsCleanly() {
        const string authoring = """
            domain Authoring

            public enum ActorKind { Human, Agent, Service }

            public entity ReferenceTransition key(Id) {
              Id: Text
              actorKind: ActorKind default(Human)
              IsHuman: policy { actorKind is Human }
              Assign: action { assign actorKind to Agent }
            }

            public entity Document key(Id) {
              Id: Text
              revision: Number default(0)
              revisions: many Revision
              AddRevision: action -> Revision {
                create in revisions { Number: 1 }
              }
            }

            public entity Revision {
              Number: Number
              owner: Document
            }
            """;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "authoring.poly"), authoring);
        var output = Path.Combine(directory, "out");

        var check = await Poly("check", directory, "--warn-as-error");
        await Assert.That(check.ExitCode).IsEqualTo(0).Because(check.Stdout + check.Stderr);
        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        var transition = await File.ReadAllTextAsync(Path.Combine(output, "Authoring", "ReferenceTransition.cs"));
        await Assert.That(transition).Contains("ActorKind.Human");
        await Assert.That(transition).Contains("ActorKind.Agent");
        var document = await File.ReadAllTextAsync(Path.Combine(output, "Authoring", "Document.cs"));
        await Assert.That(document).Contains("Authoring.Revision.Create(");

        await EmittedProjectTests.SdkBuild(output);
    }

    [Test]
    public async Task Build_DirectoryWorkspace_LowercaseOwnerDecimalTypes_BuildsCleanly() {
        const string billing = """
            domain billing
            public value Money {
              Amount: Decimal
              At: Date
              Ref: Uuid
            }
            public entity Ledger key(Id) {
              Id: Text
              public action Charge (request: Money) { }
            }
            """;
        const string mcp = """
            domain mcp
            uses billing
            Wallet: entity {
              Id: Text
              ledger: Ledger optional
              Last: Text default("")
              Check: action (request: Money) {
                assign Last to "ok"
                invoke ledger.Charge(request: request)
              }
            }
            """;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), billing);
        await File.WriteAllTextAsync(Path.Combine(directory, "mcp.poly"), mcp);
        var output = Path.Combine(directory, "out");
        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        await EmittedProjectTests.SdkBuild(output);
    }
}
