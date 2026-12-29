using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Plain generated entity actions: a failed action returns its DomainFailure and keeps in-memory
/// mutations; the caller discards the scoped DbContext/transaction so nothing persists. The simulator
/// keeps its module/executor snapshot atomicity. A seeded lifecycle value in a stage entity keeps
/// CurrentStage consistent.
/// </summary>
public sealed class WorkspaceCodegenAtomicityTests {
    private const string Atomic = """
        domain Atomic

        SubstrateKind: enum { InProcess, Container }
        PresenceState: enum { Active, Left }

        RunStore: entity key(Id) {
          Id: Text unique prefixed("store_")
          runCount: Number default(0)
          runs: many PolyRun

          Mint: action (producerText: Text, substrateValue: SubstrateKind) -> PolyRun
            require Length(producerText) <= 16
            require runCount < 10
          {
            assign runCount to runCount + 1
            create in runs {
              producer: producerText
              substrate: substrateValue
            }
          }
        }

        PolyRun: entity key(Id) {
          Id: Text unique prefixed("run_")
          producer: Text length(1, 128)
          substrate: SubstrateKind
          store: RunStore
        }

        DocumentFeed: entity key(Id) {
          Id: Text unique prefixed("feed_")
          closed: Boolean default(false)
          entries: many PresenceEntry
          HasEntries: policy { count entries >= 0 }

          Close: action () require not closed { assign closed to true }
          Join: action () -> PresenceEntry { create in entries { } }
        }

        PresenceEntry: entity key(Id) {
          Id: Text unique prefixed("pres_")
          state: PresenceState default(Active)
          document: DocumentFeed

          Leave: action () require state is Active {
            assign state to Left
            invoke document.Close
          }
        }
        """;

    private const string Events = """
        domain Events

        public value ProposalAcceptedPayload { documentId: Text }
        public value EntryJoinedPayload { entryCount: Number }
        public value ParityCompletedPayload { completed: Boolean }
        public value DraftRecordedPayload { published: Boolean }

        public entity Proposal key(Id) {
          Id: Text unique prefixed("prop_")
          accepted: Boolean default(false)
          revision: Number default(0)
          document: Document
          decisions: many Decision

          Open: stage {
            public action Accept (request: ProposalAcceptedPayload)
              require not accepted
            {
              assign accepted to true
              assign revision to revision + 1
              create in decisions {
                note: request.documentId
              }
              transition to Accepted
            }
          }
          Accepted: stage { }
        }

        public entity Document key(Id) {
          Id: Text
          revision: Number default(1)
          proposals: many Proposal

          Propose: action () -> Proposal {
            create in proposals { }
          }

          when proposals Accepted as p {
            assign revision to revision + 1
          }
        }

        Decision: entity key(Id) {
          Id: Text unique prefixed("dec_")
          note: Text
          proposal: Proposal
        }

        public entity ParityReport key(Id) {
          Id: Text
          completed: Boolean default(false)

          public action Complete () require not completed {
            assign completed to true
          }
        }

        public entity DecompositionRun key(Id) {
          Id: Text
          published: Boolean default(false)

          public action PublishDraft () require not published {
            assign published to true
          }
        }

        public entity DocumentFeed key(Id) {
          Id: Text
          entryCount: Number default(0)
          entries: many PresenceEntry

          public action Join () -> PresenceEntry {
            assign entryCount to entryCount + 1
            create in entries { }
          }
        }

        public entity PresenceEntry key(Id) {
          Id: Text unique prefixed("pres_")
          name: Text default("p")
          feed: DocumentFeed
        }

        ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accepted
        EntryJoined: event EntryJoinedPayload on DocumentFeed.Join
        ParityCompleted: event ParityCompletedPayload on ParityReport.Complete
        DraftRecorded: event DraftRecordedPayload on DecompositionRun.PublishDraft
        """;

    private const string NestedRelated = """
        domain NestedRelated

        Grandchild: entity key(Id) {
          Id: Text unique prefixed("gc_")
          Count: Number default(0)
          Touch: action { assign Count to Count + 1 }
        }

        Kid: entity key(Id) {
          Id: Text unique prefixed("kid_")
          grandkids: many Grandchild
          AddGrandchild: action () -> Grandchild { create in grandkids { } }
          Bump: action { for grandkids as g invoke g.Touch }
        }

        Parent: entity key(Id) {
          Id: Text unique prefixed("par_")
          Count: Number default(0)
          kids: many Kid
          AddKid: action () -> Kid { create in kids { } }
          Blocked: policy { Count < 0 }
          Fail: action require Blocked { }
          Do: action {
            for kids as k invoke k.Bump
            invoke Fail
          }
        }
        """;

    private const string Readiness = """
        domain Readiness

        Outcome: enum { Pending, Shipped }

        Profile: entity key(Id) {
          Id: Text unique prefixed("prof_")
          probes: many Probe

          Record: action (outcomeValue: Outcome) -> Probe {
            create in probes {
              outcome: outcomeValue
            }
          }
        }

        Probe: entity key(Id) {
          Id: Text unique prefixed("probe_")
          outcome: Outcome default(Pending)
          profile: Profile

          Pending: stage {
            MarkShipped: action {
              assign outcome to Shipped
              transition to Shipped
            }
          }
          Shipped: stage { }
        }
        """;

    private static WorkspaceCompiler Workspace() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = Workspace().Compile(
            [.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static string FileOf(WorkspaceCompileResult compiled, string domain, string fileName) =>
        compiled.Documents.Single(unit => unit.DomainName == domain)
            .Files.Single(file => file.FileName == fileName).Source;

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
        files.Add(("AtomicityProbe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static string RunProbe(Assembly assembly) =>
        assembly.GetType("AtomicityProbe.Probe")!.GetMethod("Run")!.Invoke(null, null) as string ?? "";

    [Test]
    public async Task FailedAction_ReturnsFailure_PlainInMemoryMutation_AndSimulatorRollsBack() {
        var compiled = Compile(("atomic.poly", Atomic));
        const string probe = """
            using System;
            using System.Linq;
            using Atomic;
            using Poly.Runtime;

            namespace AtomicityProbe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    var store = Must(RunStore.Create());
                    var failed = store.Mint("", SubstrateKind.InProcess);
                    if (failed.IsSuccess)
                        return "invalid child mint succeeded";
                    if (store.RunCount != 1)
                        return $"plain action did not retain RunCount: {store.RunCount}";
                    if (store.Runs.Count != 0)
                        return $"failed mint left {store.Runs.Count} runs";

                    var freshStore = Must(RunStore.Create());
                    var good = freshStore.Mint("ok", SubstrateKind.InProcess);
                    if (!good.IsSuccess)
                        return "valid mint failed: " + good.ErrorMessage;
                    if (freshStore.RunCount != 1 || freshStore.Runs.Count != 1 || freshStore.Runs[0].Producer != "ok")
                        return "successful mint did not commit";

                    var feed = Must(DocumentFeed.Create());
                    var entry = Must(feed.Join());
                    if (feed.Entries.Count != 1)
                        return "join did not add entry";
                    if (!feed.Close().IsSuccess || !feed.Closed)
                        return "close failed";
                    var leave = entry.Leave();
                    if (leave.IsSuccess)
                        return "leave succeeded while document already closed";
                    if (leave.Error?.Kind != DomainFailureKind.Policy)
                        return $"wrong leave failure kind: {leave.Error?.Kind}";
                    if (entry.State != PresenceState.Left)
                        return $"plain action did not retain the state write: {entry.State}";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var created = simulator.Create("atomic", "RunStore");
        await Assert.That(created.Succeeded).IsTrue().Because(created.Message ?? "");
        var failedStep = simulator.Invoke("atomic", created.InstanceId!, "Mint", new Dictionary<string, object?> {
            ["producerText"] = "",
            ["substrateValue"] = "InProcess",
        });
        await Assert.That(failedStep.Succeeded).IsFalse();
        var storeAfterFailure = simulator.FindInstance("atomic", created.InstanceId!)!;
        await Assert.That(Convert.ToInt64(storeAfterFailure.Properties["runCount"])).IsEqualTo(0L);
        var failedChildren = simulator.Instances("atomic").Where(instance => instance.EntityName == "PolyRun").ToList();
        await Assert.That(failedChildren.Count).IsEqualTo(0);

        var goodStep = simulator.Invoke("atomic", created.InstanceId!, "Mint", new Dictionary<string, object?> {
            ["producerText"] = "ok",
            ["substrateValue"] = "InProcess",
        });
        await Assert.That(goodStep.Succeeded).IsTrue().Because(goodStep.Message ?? "");
        var storeAfterSuccess = simulator.FindInstance("atomic", created.InstanceId!)!;
        await Assert.That(Convert.ToInt64(storeAfterSuccess.Properties["runCount"])).IsEqualTo(1L);
    }

    [Test]
    public async Task FailedContractHandlers_ReturnFailure_PlainInMemoryMutations_AndFreshAggregatesSucceed() {
        var compiled = Compile(("events.poly", Events));
        const string probe = """
            using System;
            using System.Collections.Generic;
            using Events;
            using Poly.Runtime;

            namespace AtomicityProbe;
            public static class Probe
            {
                private sealed class Port : IStoragePort
                {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private sealed class FailingProposalHandler : IProposalAcceptedHandler
                {
                    public List<long> Versions = new();
                    public DomainResult Handle(string aggregateId, long version, string documentId)
                    {
                        Versions.Add(version);
                        return DomainResult.Failure(DomainFailure.Constraint("downstream", "Events.Proposal.Accept"));
                    }
                }

                private sealed class SucceedingProposalHandler : IProposalAcceptedHandler
                {
                    public List<long> Versions = new();
                    public DomainResult Handle(string aggregateId, long version, string documentId)
                    {
                        Versions.Add(version);
                        return DomainResult.Success();
                    }
                }

                private sealed class FailingEntryHandler : IEntryJoinedHandler
                {
                    public DomainResult Handle(string aggregateId, long version, long entryCount) =>
                        DomainResult.Failure(DomainFailure.Constraint("metadata failed", "Events.DocumentFeed.Join"));
                }

                private sealed class FailingParityHandler : IParityCompletedHandler
                {
                    public List<long> Versions = new();
                    public DomainResult Handle(string aggregateId, long version, bool completed)
                    {
                        Versions.Add(version);
                        return DomainResult.Failure(DomainFailure.Constraint("parity failed", "Events.ParityReport.Complete"));
                    }
                }

                private sealed class FailingDraftHandler : IDraftRecordedHandler
                {
                    public List<long> Versions = new();
                    public DomainResult Handle(string aggregateId, long version, bool published)
                    {
                        Versions.Add(version);
                        return DomainResult.Failure(DomainFailure.Constraint("draft failed", "Events.DecompositionRun.PublishDraft"));
                    }
                }

                public static string Run()
                {
                    var port = new Port();
                    var document = Must(Document.Create(id: "doc_1", db: port));
                    var proposal = Must(document.Propose());
                    var payload = new ProposalAcceptedPayload { DocumentId = "doc_1" };
                    var failing = new FailingProposalHandler();
                    var failed = proposal.Accept(payload, failing);
                    if (failed.IsSuccess)
                        return "failing proposal handler succeeded";
                    if (failed.Error?.Kind != DomainFailureKind.Constraint)
                        return $"wrong proposal failure kind: {failed.Error?.Kind}";
                    // Plain action: the in-memory effects and event version stay; the caller discards its scoped context.
                    if (!proposal.Accepted || proposal.Revision != 1 || proposal.CurrentStage != ProposalStage.Accepted)
                        return $"plain accept did not retain effects: accepted={proposal.Accepted} rev={proposal.Revision} stage={proposal.CurrentStage}";
                    if (proposal.Decisions.Count != 1)
                        return $"plain accept did not retain {proposal.Decisions.Count} decisions";
                    if (document.Revision != 2)
                        return $"plain accept did not retain document revision {document.Revision}";
                    if (failing.Versions.Count != 1 || failing.Versions[0] != 1)
                        return $"failing handler saw wrong event version: {string.Join(",", failing.Versions)}";

                    var freshDocument = Must(Document.Create(id: "doc_2", db: port));
                    var freshProposal = Must(freshDocument.Propose());
                    var succeeding = new SucceedingProposalHandler();
                    var accepted = freshProposal.Accept(new ProposalAcceptedPayload { DocumentId = "doc_2" }, succeeding);
                    if (!accepted.IsSuccess)
                        return "fresh accept failed: " + accepted.ErrorMessage;
                    if (succeeding.Versions.Count != 1 || succeeding.Versions[0] != 1)
                        return $"fresh event version wrong: {string.Join(",", succeeding.Versions)}";
                    if (!freshProposal.Accepted || freshProposal.Revision != 1 || freshProposal.CurrentStage != ProposalStage.Accepted)
                        return "successful accept did not commit proposal";
                    if (freshProposal.Decisions.Count != 1)
                        return "successful accept did not add decision";
                    if (freshDocument.Revision != 2)
                        return $"successful accept left document revision {freshDocument.Revision}";

                    var missing = Must(Must(Document.Create(id: "doc_3", db: port)).Propose());
                    var unwired = missing.Accept(new ProposalAcceptedPayload { DocumentId = "doc_3" }, null);
                    if (unwired.IsSuccess || unwired.Error?.Kind != DomainFailureKind.MissingHandler)
                        return "unwired accept did not fail MissingHandler";
                    if (!missing.Accepted || missing.CurrentStage != ProposalStage.Accepted)
                        return "unwired accept did not retain plain effects";

                    var feed = Must(DocumentFeed.Create(id: "feed_1", db: port));
                    var failedJoin = feed.Join(new FailingEntryHandler());
                    if (failedJoin.IsSuccess || failedJoin.Error?.Kind != DomainFailureKind.Constraint)
                        return "failing join handler did not return Constraint failure";
                    if (feed.EntryCount != 1 || feed.Entries.Count != 1)
                        return $"failed join did not retain plain effects: count={feed.EntryCount} entries={feed.Entries.Count}";
                    var okFeed = Must(DocumentFeed.Create(id: "feed_2", db: port));
                    if (!okFeed.Join(new SucceedingEntryHandler()).IsSuccess
                        || okFeed.EntryCount != 1 || okFeed.Entries.Count != 1)
                        return "fresh join did not succeed";

                    var parity = Must(ParityReport.Create(id: "parity_1", db: port));
                    var parityFail = new FailingParityHandler();
                    var failedComplete = parity.Complete(parityFail);
                    if (failedComplete.IsSuccess || failedComplete.Error?.Kind != DomainFailureKind.Constraint)
                        return "failed parity complete did not return Constraint failure";
                    if (!parity.Completed)
                        return "failed parity complete did not retain plain effect";
                    if (parityFail.Versions.Count != 1 || parityFail.Versions[0] != 1)
                        return $"failing parity handler saw wrong version: {string.Join(",", parityFail.Versions)}";
                    var freshParity = Must(ParityReport.Create(id: "parity_2", db: port));
                    var paritySuccess = new SucceedingParityHandler();
                    var parityOk = freshParity.Complete(paritySuccess);
                    if (!parityOk.IsSuccess || !freshParity.Completed)
                        return "fresh parity complete failed";
                    if (paritySuccess.Versions.Count != 1 || paritySuccess.Versions[0] != 1)
                        return "fresh parity complete saw wrong event version";

                    var run = Must(DecompositionRun.Create(id: "decomp_1", db: port));
                    var draftFail = new FailingDraftHandler();
                    var failedDraft = run.PublishDraft(draftFail);
                    if (failedDraft.IsSuccess || failedDraft.Error?.Kind != DomainFailureKind.Constraint)
                        return "failed publish did not return Constraint failure";
                    if (!run.Published)
                        return "failed publish did not retain plain effect";
                    if (draftFail.Versions.Count != 1 || draftFail.Versions[0] != 1)
                        return $"failing draft handler saw wrong version: {string.Join(",", draftFail.Versions)}";
                    var freshRun = Must(DecompositionRun.Create(id: "decomp_2", db: port));
                    var draftSuccess = new SucceedingDraftHandler();
                    var draftOk = freshRun.PublishDraft(draftSuccess);
                    if (!draftOk.IsSuccess || !freshRun.Published)
                        return "fresh publish failed";
                    if (draftSuccess.Versions.Count != 1 || draftSuccess.Versions[0] != 1)
                        return "fresh publish saw wrong event version";
                    return "ok";
                }

                private sealed class SucceedingEntryHandler : IEntryJoinedHandler
                {
                    public DomainResult Handle(string aggregateId, long version, long entryCount) =>
                        DomainResult.Success();
                }

                private sealed class SucceedingParityHandler : IParityCompletedHandler
                {
                    public List<long> Versions = new();
                    public DomainResult Handle(string aggregateId, long version, bool completed)
                    {
                        Versions.Add(version);
                        return DomainResult.Success();
                    }
                }

                private sealed class SucceedingDraftHandler : IDraftRecordedHandler
                {
                    public List<long> Versions = new();
                    public DomainResult Handle(string aggregateId, long version, bool published)
                    {
                        Versions.Add(version);
                        return DomainResult.Success();
                    }
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        var proposalSource = files["Events/Proposal.cs"];
        await Assert.That(proposalSource).DoesNotContain("CaptureActionState");
        await Assert.That(proposalSource).DoesNotContain("RestoreActionState");
        await Assert.That(proposalSource).DoesNotContain("ActionState");
        await Assert.That(proposalSource).DoesNotContain("__succeeded");
        var acceptStart = proposalSource.IndexOf("public DomainResult Accept(", StringComparison.Ordinal);
        var acceptEnd = proposalSource.IndexOf("\n    private DomainResult __BodyOfAccept", acceptStart, StringComparison.Ordinal);
        var accept = proposalSource[acceptStart..acceptEnd];
        await Assert.That(accept).DoesNotContain("CaptureActionState");
        await Assert.That(accept).DoesNotContain("finally");
        await Assert.That(files["Events/Poly.Types.cs"]).DoesNotContain("ActionState");
    }

    [Test]
    public async Task NestedInvokedActionRelatedMutation_LeavesPlainInMemoryMutation_AndSimulatorRollsBack() {
        var compiled = Compile(("nested-related.poly", NestedRelated));
        const string probe = """
            using System;
            using NestedRelated;
            using Poly.Runtime;

            namespace AtomicityProbe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    var parent = Must(Parent.Create());
                    var kid = Must(parent.AddKid());
                    var grandchild = Must(kid.AddGrandchild());
                    var failed = parent.Do();
                    if (failed.IsSuccess)
                        return "failing action succeeded";
                    if (parent.Count != 0)
                        return $"failed action changed parent count {parent.Count}";
                    if (grandchild.Count != 1)
                        return $"plain action did not retain grandchild count {grandchild.Count}";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");

        var simulator = new WorkspaceSimulator(compiled);
        var created = simulator.Create("nestedrelated", "Parent");
        await Assert.That(created.Succeeded).IsTrue().Because(created.Message ?? "");
        var parentId = created.InstanceId!;
        var addedKid = simulator.Invoke("nestedrelated", parentId, "AddKid", new Dictionary<string, object?>());
        await Assert.That(addedKid.Succeeded).IsTrue().Because(addedKid.Message ?? "");
        var kid = simulator.Instances("nestedrelated").Single(instance => instance.EntityName == "Kid");
        var addedGrandchild = simulator.Invoke("nestedrelated", kid.Id, "AddGrandchild",
            new Dictionary<string, object?>());
        await Assert.That(addedGrandchild.Succeeded).IsTrue().Because(addedGrandchild.Message ?? "");
        var failedStep = simulator.Invoke("nestedrelated", parentId, "Do", new Dictionary<string, object?>());
        await Assert.That(failedStep.Succeeded).IsFalse();
        var parentAfter = simulator.FindInstance("nestedrelated", parentId)!;
        await Assert.That(Convert.ToInt64(parentAfter.Properties["Count"])).IsEqualTo(0L);
        var grandchild = simulator.Instances("nestedrelated").Single(instance => instance.EntityName == "Grandchild");
        await Assert.That(Convert.ToInt64(grandchild.Properties["Count"])).IsEqualTo(0L);
    }

    [Test]
    public async Task ReadinessProbeStyleConstructor_SeedsStageFromLifecycleOutcome() {
        var compiled = Compile(("readiness.poly", Readiness));
        const string probe = """
            using System;
            using Readiness;
            using Poly.Runtime;

            namespace AtomicityProbe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    var profile = Must(Profile.Create());
                    var shipped = Must(profile.Record(Outcome.Shipped));
                    if (shipped.Outcome != Outcome.Shipped || shipped.CurrentStage != ProbeStage.Shipped)
                        return $"seeded shipped probe has outcome={shipped.Outcome} stage={shipped.CurrentStage}";
                    var pending = Must(profile.Record(Outcome.Pending));
                    if (pending.Outcome != Outcome.Pending || pending.CurrentStage != ProbeStage.Pending)
                        return $"seeded pending probe has outcome={pending.Outcome} stage={pending.CurrentStage}";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
    }
}
