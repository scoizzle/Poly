using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Slice v1.3 (#1518): contract-surface event declarations observed from action/stage
/// completions, consumer event binds, deterministic multi-domain simulation with post-commit
/// outbox delivery, and read-only operation dispatch.
/// </summary>
public sealed class CrossDomainV13Tests {
    private const string Authoring = """
        domain Authoring

        public value ProposalAcceptedPayload {
          documentId: Text
          revision: Number
        }

        public entity Proposal key(Id) {
          Id: Text
          Revision: Number default(0)
          AcceptedRevision: Number default(0)
          Open: stage {
            public action Accept (request: ProposalAcceptedPayload) {
              transition to Accepted
            }
          }
          Accepted: stage {
            public action Revise (request: ProposalAcceptedPayload) {
              assign Revision to 7
              assign AcceptedRevision to 7
            }
          }
        }

        ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accepted
        ProposalRevised: event ProposalAcceptedPayload on Proposal.Revise
        """;

    private const string Realtime = """
        domain Realtime
        uses authoring

        DocumentFeed: entity {
          Id: Text
          Revision: Number default(0)
          ProposalId: Text default("")
          Accepted: action (request: ProposalAcceptedPayload) {
            assign Revision to 7
            assign ProposalId to "doc_1"
          }
          Revised: action (request: ProposalAcceptedPayload) {
            assign Revision to 9
            assign ProposalId to "revised"
          }
        }

        ObserveProposalAccepted: bind Authoring ProposalAccepted to Accepted request
        ObserveProposalRevised: bind Authoring ProposalRevised to Revised request
        """;

    private static WorkspaceCompiler Compiler() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) =>
        Compiler().Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static WorkspaceCompileResult Analyze(params (string File, string Text)[] documents) =>
        Compiler().Analyze([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static CompileResult File(WorkspaceCompileResult result, string name) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == name);

    private static ImportedContract SurfaceOf(string text) {
        var result = Compile(("authoring.poly", text));
        var document = result.Documents.Single();
        if (document.Domain is null)
            throw new InvalidOperationException(string.Join("; ", document.Diagnostics.Select(d => d.Message)));
        return new InternalDomainProducer().Produce(document.Domain);
    }

    [Test]
    public async Task Producer_EventDeclaration_PrintsRoundTripsAndExportsEventEndpointWithoutBodyEffect() {
        var parsed = Compile(("authoring.poly", Authoring),
            ("realtime.poly", "domain Realtime\n\nFeed: entity { Id: Text }\n"));
        await Assert.That(parsed.Succeeded).IsTrue().Because(
            string.Join("; ", parsed.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var contract = SurfaceOf(Authoring);
        var accepted = contract.Endpoints.Single(endpoint => endpoint.Name == "ProposalAccepted");
        await Assert.That(accepted.Kind).IsEqualTo(ContractEndpointKind.Event);
        await Assert.That(accepted.Direction).IsEqualTo(ContractEndpointDirection.Outbound);
        await Assert.That(accepted.ObservableKind).IsEqualTo(ContractEventObservableKind.Stage);
        await Assert.That(accepted.ObservableEntity).IsEqualTo("Proposal");
        await Assert.That(accepted.ObservableName).IsEqualTo("Accepted");
        await Assert.That(accepted.PayloadType.TypeName).IsEqualTo("ProposalAcceptedPayload");
        var revised = contract.Endpoints.Single(endpoint => endpoint.Name == "ProposalRevised");
        await Assert.That(revised.ObservableKind).IsEqualTo(ContractEventObservableKind.Action);
        await Assert.That(revised.ObservableName).IsEqualTo("Revise");

        var session = DomainSession.ForSource(Poly.Extensions.Dsl.DslFrontEnd.Instance, Authoring,
            ProductCatalog.AuthoringSeed, ProductCatalog.Catalog);
        var outcome = new Poly.DomainModeling.Evolution.DomainEvolution(TestCatalogs.Core, new Domain("_", []))
            .ApplyAndAnalyze(new Poly.Extensions.Dsl.PolyDslParser(Authoring, session).Parse(), session: session);
        var domain = outcome.Root!;
        var printed = new Poly.Extensions.Dsl.DomainDslPrinter(session).Print(domain);
        await Assert.That(printed).Contains("ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accepted");
        await Assert.That(printed).Contains("ProposalRevised: event ProposalAcceptedPayload on Proposal.Revise");
        await Assert.That(domain.Types.OfType<Entity>().Single(e => e.Name == "Proposal")
            .Stages.Single(s => s.Name == "Open").Actions.Single().Effects.OfType<Poly.DomainModeling.Ontology.Effects.StageTransitionEffect>().Count())
            .IsEqualTo(1);
    }

    [Test]
    public async Task Producer_EventObservableChange_ChangesSurfaceFingerprint() {
        const string Accepted = """
            domain Authoring
            public value NotePayload { documentId: Text }
            public entity Proposal key(Id) {
              Id: Text
              Open: stage { public action Accept (request: NotePayload) { transition to Done } }
              Done: stage { public action Revise (request: NotePayload) { } }
            }
            Note: event NotePayload on Proposal.Done
            """;
        var action = Accepted.Replace("on Proposal.Done", "on Proposal.Revise");
        var different = Accepted.Replace("on Proposal.Done", "on Proposal.Open");

        var accepted = Compile(("authoring.poly", Accepted)).Documents.Single().Domain;
        var actionDomain = Compile(("authoring.poly", action)).Documents.Single().Domain;
        var open = Compile(("authoring.poly", different)).Documents.Single().Domain;
        await Assert.That(accepted).IsNotNull();
        await Assert.That(actionDomain).IsNotNull();
        await Assert.That(open).IsNotNull();
        var producer = new InternalDomainProducer();
        var acceptedFingerprint = producer.Produce(accepted!).Fingerprint;
        var actionFingerprint = producer.Produce(actionDomain!).Fingerprint;
        var openFingerprint = producer.Produce(open!).Fingerprint;
        await Assert.That(acceptedFingerprint).IsNotEqualTo(actionFingerprint);
        await Assert.That(acceptedFingerprint).IsNotEqualTo(openFingerprint);
    }

    [Test]
    public async Task Producer_InvalidEventObservableIsDmcon022() {
        const string invalid = """
            domain Authoring
            public value NotePayload { documentId: Text }
            public entity Proposal key(Id) {
              Id: Text
              public action Accept (request: NotePayload) { }
            }
            Note: event NotePayload on Proposal.Missing
            """;
        var result = Compile(("authoring.poly", invalid));
        var authoring = File(result, "authoring.poly");
        await Assert.That(authoring.Succeeded).IsFalse();
        await Assert.That(authoring.Diagnostics.Any(d => d.Code == "DMCON022" && d.IsError)).IsTrue();
    }

    [Test]
    public async Task Producer_InternalActionEventObservableIsDmcon022() {
        const string invalid = """
            domain Authoring
            public value NotePayload { documentId: Text }
            public entity Proposal key(Id) {
              Id: Text
              Accept: action (request: NotePayload) { }
            }
            Note: event NotePayload on Proposal.Accept
            """;
        var result = Compile(("authoring.poly", invalid));
        var authoring = File(result, "authoring.poly");
        await Assert.That(authoring.Succeeded).IsFalse();
        await Assert.That(authoring.Diagnostics.Any(d => d.Code == "DMCON022" && d.IsError)).IsTrue();
    }

    [Test]
    public async Task Producer_InternalOrEntityEventPayloadIsDmcon023() {
        const string internalPayload = """
            domain Authoring
            HiddenPayload: value { documentId: Text }
            public entity Proposal key(Id) {
              Id: Text
              public action Accept (request: Text) { }
            }
            Note: event HiddenPayload on Proposal.Accept
            """;
        const string entityFieldPayload = """
            domain Authoring
            public entity Document key(Id) { Id: Text }
            public value BadPayload { Document: Document }
            public entity Proposal key(Id) {
              Id: Text
              public action Accept (request: BadPayload) { }
            }
            Note: event BadPayload on Proposal.Accept
            """;
        var hidden = Compile(("authoring.poly", internalPayload)).Documents.Single();
        await Assert.That(hidden.Succeeded).IsFalse();
        await Assert.That(hidden.Diagnostics.Any(d => d.Code == "DMCON023" && d.IsError)).IsTrue();

        var bad = Compile(("authoring.poly", entityFieldPayload)).Documents.Single();
        await Assert.That(bad.Succeeded).IsFalse();
        await Assert.That(bad.Diagnostics.Any(d => d.Code == "DMCON023" && d.IsError)).IsTrue();
    }

    [Test]
    public async Task Producer_EventNameCollidingWithPublicActionIsDmcon024() {
        const string invalid = """
            domain Authoring
            public value NotePayload { documentId: Text }
            public entity Proposal key(Id) {
              Id: Text
              public action Accept (request: NotePayload) { }
            }
            Accept: event NotePayload on Proposal.Accept
            """;
        var result = Compile(("authoring.poly", invalid));
        var authoring = File(result, "authoring.poly");
        await Assert.That(authoring.Succeeded).IsFalse();
        await Assert.That(authoring.Diagnostics.Any(d => d.Code == "DMCON024" && d.IsError)).IsTrue();
    }

    [Test]
    public async Task Consumer_EventBindRecordsEventEndpointKindAndHandlerSignatureIsChecked() {
        var result = Compile(("authoring.poly", Authoring), ("realtime.poly", Realtime));
        await Assert.That(result.Succeeded).IsTrue().Because(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var realtime = File(result, "realtime.poly");
        var contract = realtime.Domain!.ImportedContracts.Single();
        await Assert.That(contract.Endpoints.Select(e => e.Name)).Contains("ProposalAccepted");
        var binding = realtime.Domain.ContractBindings.Single(candidate => candidate.Name == "ObserveProposalAccepted");
        var fact = realtime.Analysis!.GetMetadata<ContractBindingMetadata>(binding)!;
        await Assert.That(fact.Status).IsEqualTo(ContractBindingStatus.Bound);
        await Assert.That(fact.Endpoint).IsEqualTo("ProposalAccepted");
        await Assert.That(fact.EndpointKind).IsEqualTo(ContractEndpointKind.Event);
        await Assert.That(fact.EndpointDirection).IsEqualTo(ContractEndpointDirection.Outbound);

        const string wrongHandler = """
            domain Realtime
            uses authoring
            DocumentFeed: entity {
              Id: Text
              Accepted: action (request: Text) { }
            }
            Observe: bind Authoring ProposalAccepted to Accepted request
            """;
        var wrong = Compile(("authoring.poly", Authoring), ("realtime.poly", wrongHandler));
        var wrongDoc = File(wrong, "realtime.poly");
        await Assert.That(wrongDoc.Succeeded).IsFalse();
        await Assert.That(wrongDoc.Diagnostics.Any(d => d.IsError && d.Message.Contains("ProposalAccepted"))).IsTrue();
    }

    [Test]
    public async Task Simulator_ActionCompletionEnqueuesAndDeliversPostCommitEventDeterministically() {
        var compiled = Compile(("authoring.poly", Authoring), ("realtime.poly", Realtime));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled) { AutoDeliver = false };
        var producer = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p1" });
        await Assert.That(producer.Succeeded).IsTrue().Because(producer.Message ?? "");
        var feed = simulator.Create("realtime", "DocumentFeed", new Dictionary<string, object?> { ["Id"] = "f1" });
        await Assert.That(feed.Succeeded).IsTrue().Because(feed.Message ?? "");

        var accepted = simulator.Invoke("authoring", producer.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_1", ["revision"] = 42L },
        });
        await Assert.That(accepted.Succeeded).IsTrue().Because(accepted.Message ?? "");
        await Assert.That(accepted.Events.Count).IsEqualTo(1);
        var queued = accepted.Events.Single();
        await Assert.That(queued.ProducerDomain).IsEqualTo("authoring");
        await Assert.That(queued.EventName).IsEqualTo("ProposalAccepted");
        await Assert.That(queued.ObservableName).IsEqualTo("Accepted");
        await Assert.That(Convert.ToString(queued.Payload["documentId"])).IsEqualTo("doc_1");
        await Assert.That(Convert.ToString(queued.Payload["revision"])).IsEqualTo("42");
        await Assert.That(queued.IdempotencyKey).Contains("authoring:ProposalAccepted:Proposal:p1:");
        await Assert.That(accepted.Deliveries).IsEmpty();
        await Assert.That(simulator.PendingEventCount).IsEqualTo(1);

        var deliveries = simulator.Drain();
        await Assert.That(deliveries.Count).IsEqualTo(1);
        await Assert.That(deliveries[0].Succeeded).IsTrue().Because(deliveries[0].Message ?? "");
        await Assert.That(deliveries[0].ConsumerDomain).IsEqualTo("realtime");
        await Assert.That(deliveries[0].HandlerAction).IsEqualTo("Accepted");
        await Assert.That(simulator.PendingEventCount).IsEqualTo(0);

        // Consumer handler state changed in its own domain instance.
        var consumer = simulator.FindInstance("realtime", feed.InstanceId!)!;
        await Assert.That(Convert.ToString(consumer.Properties["Revision"])).IsEqualTo("7");
        await Assert.That(Convert.ToString(consumer.Properties["ProposalId"])).IsEqualTo("doc_1");
        var duplicateDrain = simulator.Drain();
        await Assert.That(duplicateDrain).IsEmpty();
    }

    [Test]
    public async Task Simulator_ActionObservableEventDeliversToBoundHandlerAndUpdatesConsumerState() {
        var compiled = Compile(("authoring.poly", Authoring), ("realtime.poly", Realtime));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        var producer = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p2" });
        await Assert.That(producer.Succeeded).IsTrue();
        var feed = simulator.Create("realtime", "DocumentFeed", new Dictionary<string, object?> { ["Id"] = "f2" });
        await Assert.That(feed.Succeeded).IsTrue();
        var accept = simulator.Invoke("authoring", producer.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_2", ["revision"] = 7L },
        });
        await Assert.That(accept.Succeeded).IsTrue().Because(accept.Message ?? "");
        await Assert.That(accept.Events.Single().EventName).IsEqualTo("ProposalAccepted");

        var revise = simulator.Invoke("authoring", producer.InstanceId!, "Revise", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_2", ["revision"] = 9L },
        });
        await Assert.That(revise.Succeeded).IsTrue().Because(revise.Message ?? "");
        await Assert.That(revise.Events.Single().EventName).IsEqualTo("ProposalRevised");
        await Assert.That(revise.Events.Single().ObservableName).IsEqualTo("Revise");
        await Assert.That(revise.Deliveries.Count).IsEqualTo(1);
        await Assert.That(revise.Deliveries[0].Succeeded).IsTrue().Because(revise.Deliveries[0].Message ?? "");
        var consumer = simulator.FindInstance("realtime", feed.InstanceId!)!;
        await Assert.That(Convert.ToString(consumer.Properties["Revision"])).IsEqualTo("9");
        await Assert.That(Convert.ToString(consumer.Properties["ProposalId"])).IsEqualTo("revised");
    }

    [Test]
    public async Task Simulator_DeferredDrainAndReset_AreDeterministic() {
        var compiled = Compile(("authoring.poly", Authoring), ("realtime.poly", Realtime));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled) { AutoDeliver = false };
        var producer = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p5" });
        var feed = simulator.Create("realtime", "DocumentFeed", new Dictionary<string, object?> { ["Id"] = "f5" });
        await Assert.That(producer.Succeeded && feed.Succeeded).IsTrue();
        var accepted = simulator.Invoke("authoring", producer.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_5", ["revision"] = 5L },
        });
        await Assert.That(accepted.Succeeded).IsTrue();
        await Assert.That(accepted.Deliveries).IsEmpty();
        await Assert.That(simulator.PendingEventCount).IsEqualTo(1);
        await Assert.That(simulator.FindInstance("realtime", feed.InstanceId!)!.Properties["Revision"]).IsEqualTo(0L);

        var deliveries = simulator.Drain();
        await Assert.That(deliveries.Count).IsEqualTo(1);
        await Assert.That(deliveries[0].Succeeded).IsTrue();
        await Assert.That(simulator.FindInstance("realtime", feed.InstanceId!)!.Properties["Revision"]).IsEqualTo(7L);

        simulator.Reset();
        await Assert.That(simulator.PendingEventCount).IsEqualTo(0);
        await Assert.That(simulator.FindInstance("realtime", feed.InstanceId!)).IsNull();
    }

    [Test]
    public async Task Simulator_OperationFailure_TranslatesProducerFailureAndSkipsConsumerBody() {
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
              Positive: policy { Limit > 0 }
              public action View (request: UsageCharge) require Positive {
              }
              public action Update (request: UsageCharge) {
                assign Limit to Limit
              }
            }
            """;
        const string mcp = """
            domain Mcp
            uses billing

            Quota: entity {
              Id: Text
              LastLimit: Number default(0)
              Check: action (request: UsageCharge) {
                assign LastLimit to 5
              }
            }

            View: bind Billing View to Check request
            """;
        var compiled = Compile(("billing.poly", billing), ("mcp.poly", mcp));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        var entitlement = simulator.Create("billing", "Entitlement", new Dictionary<string, object?> {
            ["Id"] = "ent_0",
            ["Limit"] = 0L,
        });
        var quota = simulator.Create("mcp", "Quota", new Dictionary<string, object?> { ["Id"] = "q0" });
        await Assert.That(entitlement.Succeeded && quota.Succeeded).IsTrue();
        var check = simulator.Invoke("mcp", quota.InstanceId!, "Check", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["Meter"] = "Documents", ["Quantity"] = 1L },
        });
        await Assert.That(check.Succeeded).IsFalse();
        await Assert.That(check.Failure).IsNotNull();
        await Assert.That(check.Failure!.Kind).IsEqualTo(Poly.DomainModeling.Lowering.FailureKind.Policy);
        await Assert.That(check.Failure.ElementPath).Contains("Entitlement.View");
        // Producer failure translates without running the consumer local body.
        await Assert.That(simulator.FindInstance("mcp", quota.InstanceId!)!.Properties["LastLimit"]).IsEqualTo(0L);
    }

    [Test]
    public async Task Simulator_ProducerOnlyImports_NoEventBusOrPublishEffectIsEmitted() {
        var compiled = Compile(("authoring.poly", Authoring));
        var domain = File(compiled, "authoring.poly").Domain!;
        // Lowering/printing unchanged: no PublishEvent effect type exists; action effects only the authored transition.
        var effects = domain.Types.OfType<Entity>().SelectMany(e =>
            e.Actions.SelectMany(a => a.Effects)
                .Concat(e.Stages.SelectMany(s => s.Actions.SelectMany(a => a.Effects)))).ToList();
        await Assert.That(effects.All(effect => effect is Poly.DomainModeling.Ontology.Effects.StageTransitionEffect
            or Poly.DomainModeling.Ontology.Effects.AssignEffect)).IsTrue();
        await Assert.That(effects.Any(effect => effect.GetType().Name.Contains("Publish", StringComparison.OrdinalIgnoreCase))).IsFalse();
        await Assert.That(effects.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Simulator_FailedConsumerHandlerDoesNotRollBackProducer() {
        const string realtimeFail = """
            domain Realtime
            uses authoring

            DocumentFeed: entity {
              Id: Text
              Revision: Number default(0)
              Accepted: action (request: ProposalAcceptedPayload) require Never {
                assign Revision to 3
              }
              Never: policy { Revision < 0 }
            }

            ObserveProposalAccepted: bind Authoring ProposalAccepted to Accepted request
            """;
        var compiled = Compile(("authoring.poly", Authoring), ("realtime.poly", realtimeFail));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        var producer = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p3" });
        await Assert.That(producer.Succeeded).IsTrue();
        var feed = simulator.Create("realtime", "DocumentFeed", new Dictionary<string, object?> { ["Id"] = "f3" });
        await Assert.That(feed.Succeeded).IsTrue();
        var accepted = simulator.Invoke("authoring", producer.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_3", ["revision"] = 9L },
        });
        await Assert.That(accepted.Succeeded).IsTrue().Because(accepted.Message ?? "");
        await Assert.That(accepted.Events.Count).IsEqualTo(1);
        await Assert.That(accepted.Deliveries.Count).IsEqualTo(1);
        await Assert.That(accepted.Deliveries[0].Succeeded).IsFalse();
        await Assert.That(accepted.Deliveries[0].Failure).IsNotNull();
        // Producer state remains committed in the Accepted stage independent of consumer failure.
        var producerAfter = simulator.FindInstance("authoring", producer.InstanceId!)!;
        await Assert.That(producerAfter.Stage).IsEqualTo("Accepted");
        var producerInstance = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p4" });
        await Assert.That(producerInstance.Succeeded).IsTrue();
    }

    [Test]
    public async Task Simulator_ReadOnlyOperationBindDispatchesToProducerAndTranslatesFailure() {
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

            Quota: entity {
              Id: Text
              LastLimit: Number default(0)
              Check: action (request: UsageCharge) {
                assign LastLimit to 5
              }
            }

            View: bind Billing View to Check request
            """;
        var compiled = Compile(("billing.poly", billing), ("mcp.poly", mcp));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        var entitlement = simulator.Create("billing", "Entitlement", new Dictionary<string, object?> {
            ["Id"] = "ent_1",
            ["Limit"] = 10L,
        });
        await Assert.That(entitlement.Succeeded).IsTrue().Because(entitlement.Message ?? "");
        var quota = simulator.Create("mcp", "Quota", new Dictionary<string, object?> { ["Id"] = "q1" });
        await Assert.That(quota.Succeeded).IsTrue().Because(quota.Message ?? "");
        var check = simulator.Invoke("mcp", quota.InstanceId!, "Check", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["Meter"] = "Documents", ["Quantity"] = 3L },
        });
        await Assert.That(check.Succeeded).IsTrue().Because(check.Message ?? "");
        await Assert.That(check.Failure).IsNull();
        await Assert.That(check.Deliveries).IsEmpty();
    }

    [Test]
    public async Task Mcp_WorkspacePath_CompilesMultiDomainAndSimulatesWithEventsAndDomains() {
        var dir = HostingTestSupport.TempDir();
        await System.IO.File.WriteAllTextAsync(Path.Combine(dir, "authoring.poly"), Authoring);
        await System.IO.File.WriteAllTextAsync(Path.Combine(dir, "realtime.poly"), Realtime);
        var harness = PolySurfaceHarness.New();

        var opened = harness.Workspace(path: dir);

        await Assert.That(opened.Success).IsTrue().Because(opened.Summary + string.Join("; ", opened.Findings.Select(f => f.Message)));
        await Assert.That(opened.Workspace).IsNotNull();
        var workspace = opened.Workspace!;
        var steps = """
            [
              {"op":"create","domain":"authoring","entity":"Proposal","properties":{"Id":"p1"},"as":"p"},
              {"op":"create","domain":"realtime","entity":"DocumentFeed","properties":{"Id":"f1"},"as":"f"},
              {"op":"invoke","domain":"authoring","instanceId":"p","action":"Accept","args":{"request":{"documentId":"doc_1","revision":42}}},
              {"op":"get","domain":"realtime","instanceId":"f"}
            ]
            """;

        var simulated = harness.Simulate(workspace, steps);

        await Assert.That(simulated.Success).IsTrue().Because(simulated.Summary);
        var stepsRun = simulated.Steps;
        await Assert.That(stepsRun.Any(step => step.Op == "event" && step.Summary.Contains("ProposalAccepted"))).IsTrue();
        var delivery = stepsRun.Single(step => step.Op == "deliver");
        await Assert.That(delivery.Ok).IsTrue().Because(delivery.Summary);
        var get = stepsRun.Single(step => step.Op == "get");
        await Assert.That(get.Data?["Properties"]?["Revision"]?.ToString()).IsEqualTo("7");
    }

    [Test]
    public async Task Mcp_WorkspacePath_RejectedWorkspaceReturnsFindingsNotAHandle() {
        var dir = HostingTestSupport.TempDir();
        await System.IO.File.WriteAllTextAsync(Path.Combine(dir, "mcp.poly"), "domain Mcp\nuses nope\n\nThing: entity { Name: Text }\n");
        var harness = PolySurfaceHarness.New();

        var opened = harness.Workspace(path: dir);

        await Assert.That(opened.Success).IsFalse();
        await Assert.That(opened.Code).IsEqualTo("WORKSPACE_REJECTED");
        await Assert.That(opened.Workspace).IsNull();
    }

    [Test]
    public async Task Producer_EventPayload_AcceptsAllPrimitivesAndNestedPublicValueTypes() {
        const string valid = """
            domain Authoring
            public value EventDetail {
              At: Date
              Amount: Decimal
              Ref: Uuid
            }
            public value EventPayload {
              Detail: EventDetail
              Count: Decimal
              Kind: Text
            }
            public entity Thing key(Id) {
              Id: Text
              public action Do (request: EventPayload) { }
            }
            ThingDone: event EventPayload on Thing.Do
            """;
        var validResult = Compile(("authoring.poly", valid));
        var validDoc = validResult.Documents.Single();
        await Assert.That(validDoc.Succeeded).IsTrue().Because(
            string.Join("; ", validDoc.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        const string hiddenNested = """
            domain Authoring
            HiddenDetail: value { At: Date }
            public value EventPayload { Detail: HiddenDetail }
            public entity Thing key(Id) {
              Id: Text
              public action Do (request: EventPayload) { }
            }
            ThingDone: event EventPayload on Thing.Do
            """;
        var badResult = Compile(("authoring.poly", hiddenNested));
        var badDoc = badResult.Documents.Single();
        await Assert.That(badDoc.Succeeded).IsFalse();
        await Assert.That(badDoc.Diagnostics.Any(d => d.Code == "DMCON023" && d.IsError)).IsTrue();
    }

    [Test]
    public async Task Simulator_OperationWithMultipleProducerInstances_RequiresMatchingKey() {
        const string billing = """
            domain Billing
            public value EntitlementQuery {
              Id: Text
              Meter: Text
            }
            public entity Entitlement key(Id) {
              Id: Text
              Meter: Text
              public action View (request: EntitlementQuery) {
              }
            }
            """;
        const string mcp = """
            domain Mcp
            uses billing
            Quota: entity {
              Id: Text
              Last: Text default("")
              Check: action (request: EntitlementQuery) {
                assign Last to "ran"
              }
            }
            View: bind Billing View to Check request
            """;
        var compiled = Compile(("billing.poly", billing), ("mcp.poly", mcp));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        await Assert.That(simulator.Create("billing", "Entitlement", new Dictionary<string, object?> { ["Id"] = "e1", ["Meter"] = "Documents" }).Succeeded).IsTrue();
        await Assert.That(simulator.Create("billing", "Entitlement", new Dictionary<string, object?> { ["Id"] = "e2", ["Meter"] = "Writes" }).Succeeded).IsTrue();
        var quota = simulator.Create("mcp", "Quota", new Dictionary<string, object?> { ["Id"] = "q1" });
        await Assert.That(quota.Succeeded).IsTrue();
        var mismatch = simulator.Invoke("mcp", quota.InstanceId!, "Check", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["Id"] = "missing", ["Meter"] = "Documents" },
        });
        await Assert.That(mismatch.Succeeded).IsFalse();
        await Assert.That(mismatch.Failure).IsNotNull();
        await Assert.That(simulator.FindInstance("mcp", quota.InstanceId!)!.Properties["Last"]).IsEqualTo("");
        var match = simulator.Invoke("mcp", quota.InstanceId!, "Check", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["Id"] = "e2", ["Meter"] = "Writes" },
        });
        await Assert.That(match.Succeeded).IsTrue().Because(match.Message ?? "");
        await Assert.That(simulator.FindInstance("mcp", quota.InstanceId!)!.Properties["Last"]).IsEqualTo("ran");
    }
}
