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
/// completions, consumer event binds, deterministic multi-domain simulation with synchronous
/// in-context delivery by default and an explicit deferred external-relay mode, generated Host
/// synchronous dispatch/transactional-outbox boundaries, and read-only operation dispatch.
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
          sourceProposal: Proposal optional
          Revision: Number default(0)
          ProposalId: Text default("")
          DocumentId: Text default("")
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
    public async Task Producer_EventOnKeylessEntityWithoutId_IsDmcon025() {
        const string invalid = """
            domain Authoring
            public value NotePayload { documentId: Text }
            public entity Proposal {
              public action Accept (request: NotePayload) { }
            }
            Note: event NotePayload on Proposal.Accept
            """;
        var result = Compile(("authoring.poly", invalid));
        var authoring = File(result, "authoring.poly");
        await Assert.That(authoring.Succeeded).IsFalse();
        var diagnostic = authoring.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventProducerKey && candidate.IsError);
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Message).Contains("Proposal");
        await Assert.That(diagnostic.Message).Contains("key");

        const string validWithId = """
            domain Authoring
            public value NotePayload { documentId: Text }
            public entity Proposal {
              Id: Text
              public action Accept (request: NotePayload) { }
            }
            Note: event NotePayload on Proposal.Accept
            """;
        var valid = Compile(("authoring.poly", validWithId));
        await Assert.That(valid.Succeeded).IsTrue().Because(
            string.Join("; ", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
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
    public async Task Simulator_ActionCompletionDeliversSynchronouslyInContextByDefault() {
        var compiled = Compile(("authoring.poly", Authoring), ("realtime.poly", Realtime));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        await Assert.That(simulator.DeliveryMode).IsEqualTo(WorkspaceDeliveryMode.Synchronous);
        var producer = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p1" });
        await Assert.That(producer.Succeeded).IsTrue().Because(producer.Message ?? "");
        var feed = simulator.Create("realtime", "DocumentFeed", new Dictionary<string, object?> { ["Id"] = "p1", ["sourceProposalId"] = "p1", ["DocumentId"] = "doc_1" });
        await Assert.That(feed.Succeeded).IsTrue().Because(feed.Message ?? "");

        var accepted = simulator.Invoke("authoring", producer.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_1", ["revision"] = 42L },
        });
        await Assert.That(accepted.Succeeded).IsTrue().Because(accepted.Message ?? "");
        await Assert.That(accepted.Events.Count).IsEqualTo(1);
        var observed = accepted.Events.Single();
        await Assert.That(observed.ProducerDomain).IsEqualTo("authoring");
        await Assert.That(observed.EventName).IsEqualTo("ProposalAccepted");
        await Assert.That(observed.ObservableName).IsEqualTo("Accepted");
        await Assert.That(Convert.ToString(observed.Payload["documentId"])).IsEqualTo("doc_1");
        await Assert.That(Convert.ToString(observed.Payload["revision"])).IsEqualTo("42");
        await Assert.That(observed.IdempotencyKey).IsEqualTo("9:authoring16:ProposalAccepted8:Proposal2:p11:1");
        await Assert.That(simulator.PendingEventCount).IsEqualTo(0);
        await Assert.That(accepted.Deliveries.Count).IsEqualTo(1);
        await Assert.That(accepted.Deliveries[0].Succeeded).IsTrue().Because(accepted.Deliveries[0].Message ?? "");
        await Assert.That(accepted.Deliveries[0].ConsumerDomain).IsEqualTo("realtime");
        await Assert.That(accepted.Deliveries[0].HandlerAction).IsEqualTo("Accepted");

        // Consumer handler state changed in its own domain instance in the same step.
        var consumer = simulator.FindInstance("realtime", feed.InstanceId!)!;
        await Assert.That(Convert.ToString(consumer.Properties["Revision"])).IsEqualTo("7");
        await Assert.That(Convert.ToString(consumer.Properties["ProposalId"])).IsEqualTo("doc_1");
        // Owned-domain synchronous mode has no external relay queue to drain.
        await Assert.That(() => simulator.Drain()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Simulator_EventKeys_IncludeAggregateIdAndPerInstanceTransitionVersion() {
        var compiled = Compile(("authoring.poly", Authoring), ("realtime.poly", Realtime));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        var first = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p1" });
        var second = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p2" });
        var feed = simulator.Create("realtime", "DocumentFeed", new Dictionary<string, object?> { ["Id"] = "p1", ["sourceProposalId"] = "p1", ["DocumentId"] = "doc_1" });
        var secondFeed = simulator.Create("realtime", "DocumentFeed", new Dictionary<string, object?> { ["Id"] = "p2", ["sourceProposalId"] = "p2", ["DocumentId"] = "doc_1" });
        await Assert.That(first.Succeeded && second.Succeeded && feed.Succeeded && secondFeed.Succeeded).IsTrue();

        var payload = new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_1", ["revision"] = 41L },
        };
        var acceptFirst = simulator.Invoke("authoring", first.InstanceId!, "Accept", payload);
        var acceptSecond = simulator.Invoke("authoring", second.InstanceId!, "Accept", payload);
        var reviseFirst = simulator.Invoke("authoring", first.InstanceId!, "Revise", payload);
        await Assert.That(acceptFirst.Succeeded && acceptSecond.Succeeded && reviseFirst.Succeeded).IsTrue()
            .Because($"{acceptFirst.Message} {acceptSecond.Message} {reviseFirst.Message}");

        var keys = new[] {
            acceptFirst.Events.Single().IdempotencyKey,
            acceptSecond.Events.Single().IdempotencyKey,
            reviseFirst.Events.Single().IdempotencyKey,
        };
        await Assert.That(keys.Distinct().Count()).IsEqualTo(3);
        await Assert.That(keys[0]).Contains("9:authoring16:ProposalAccepted8:Proposal2:p11:1");
        await Assert.That(keys[1]).Contains("9:authoring16:ProposalAccepted8:Proposal2:p21:1");
        await Assert.That(keys[2]).Contains("9:authoring15:ProposalRevised8:Proposal2:p11:2");
    }

    [Test]
    public async Task Simulator_ActionObservableEventDeliversToBoundHandlerAndUpdatesConsumerState() {
        var compiled = Compile(("authoring.poly", Authoring), ("realtime.poly", Realtime));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        var producer = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p2" });
        await Assert.That(producer.Succeeded).IsTrue();
        var feed = simulator.Create("realtime", "DocumentFeed", new Dictionary<string, object?> { ["Id"] = "p2", ["sourceProposalId"] = "p2", ["DocumentId"] = "doc_2" });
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
        var simulator = new WorkspaceSimulator(compiled) {
            DeliveryMode = WorkspaceDeliveryMode.DeferredExternalRelay,
        };
        var producer = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p5" });
        var feed = simulator.Create("realtime", "DocumentFeed", new Dictionary<string, object?> { ["Id"] = "p5", ["sourceProposalId"] = "p5", ["DocumentId"] = "doc_5" });
        await Assert.That(producer.Succeeded && feed.Succeeded).IsTrue();
        var accepted = simulator.Invoke("authoring", producer.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_5", ["revision"] = 5L },
        });
        await Assert.That(accepted.Succeeded).IsTrue();
        await Assert.That(accepted.Deliveries).IsEmpty();
        await Assert.That(simulator.PendingEventCount).IsEqualTo(1);
        await Assert.That(simulator.FindInstance("realtime", feed.InstanceId!)!.Properties["Revision"]).IsEqualTo(0L);
        await Assert.That(() => simulator.DeliveryMode = WorkspaceDeliveryMode.Synchronous)
            .Throws<InvalidOperationException>();

        var deliveries = simulator.Drain();
        await Assert.That(deliveries.Count).IsEqualTo(1);
        await Assert.That(deliveries[0].Succeeded).IsTrue();
        await Assert.That(simulator.FindInstance("realtime", feed.InstanceId!)!.Properties["Revision"]).IsEqualTo(7L);

        simulator.Reset();
        await Assert.That(simulator.PendingEventCount).IsEqualTo(0);
        await Assert.That(simulator.FindInstance("realtime", feed.InstanceId!)).IsNull();
    }

    [Test]
    public async Task Simulator_DirectInvokeFailure_TranslatesProducerFailureAndSkipsConsumerBody() {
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
              entitlement: Entitlement optional
              LastLimit: Number default(0)
              Check: action (request: UsageCharge) {
                assign LastLimit to 5
                invoke entitlement.View(request: request)
              }
            }
            """;
        var compiled = Compile(("billing.poly", billing), ("mcp.poly", mcp));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        var entitlement = simulator.Create("billing", "Entitlement", new Dictionary<string, object?> {
            ["Id"] = "ent_0",
            ["Limit"] = 0L,
        });
        var quota = simulator.Create("mcp", "Quota", new Dictionary<string, object?> {
            ["Id"] = "q0",
            ["entitlementId"] = "ent_0",
        });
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
    public async Task Simulator_FailedConsumerHandlerRollsBackProducerAtomically() {
        const string realtimeFail = """
            domain Realtime
            uses authoring

            DocumentFeed: entity {
              Id: Text
              proposal: Proposal optional
              Revision: Number default(0)
              DocumentId: Text default("")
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
        var feed = simulator.Create("realtime", "DocumentFeed", new Dictionary<string, object?> { ["Id"] = "f3", ["proposalId"] = "p3", ["DocumentId"] = "doc_3" });
        await Assert.That(feed.Succeeded).IsTrue();
        var accepted = simulator.Invoke("authoring", producer.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_3", ["revision"] = 9L },
        });
        await Assert.That(accepted.Succeeded).IsFalse();
        await Assert.That(accepted.Events).IsEmpty();
        await Assert.That(accepted.Deliveries.Count).IsEqualTo(1);
        await Assert.That(accepted.Deliveries[0].Succeeded).IsFalse();
        await Assert.That(accepted.Deliveries[0].Failure).IsNotNull();
        // A failed synchronous handler rolls the whole step back, producer included (#1578).
        var producerAfter = simulator.FindInstance("authoring", producer.InstanceId!)!;
        await Assert.That(producerAfter.Stage).IsEqualTo("Open");
        await Assert.That(simulator.RecordedEvents).IsEmpty();
        // The entity is still fully usable after the rolled-back step.
        var retry = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p4" });
        await Assert.That(retry.Succeeded).IsTrue();
    }

    [Test]
    public async Task Simulator_DirectReadOnlyInvoke_DispatchesToProducer() {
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
              entitlement: Entitlement optional
              LastLimit: Number default(0)
              Check: action (request: UsageCharge) {
                assign LastLimit to 5
                invoke entitlement.View(request: request)
              }
            }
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
        var quota = simulator.Create("mcp", "Quota", new Dictionary<string, object?> {
            ["Id"] = "q1",
            ["entitlementId"] = "ent_1",
        });
        await Assert.That(quota.Succeeded).IsTrue().Because(quota.Message ?? "");
        var check = simulator.Invoke("mcp", quota.InstanceId!, "Check", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["Meter"] = "Documents", ["Quantity"] = 3L },
        });
        await Assert.That(check.Succeeded).IsTrue().Because(check.Message ?? "");
        await Assert.That(check.Failure).IsNull();
        await Assert.That(check.Deliveries).IsEmpty();
        await Assert.That(simulator.FindInstance("mcp", quota.InstanceId!)!.Properties["LastLimit"]).IsEqualTo(5L);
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
              {"op":"create","domain":"realtime","entity":"DocumentFeed","properties":{"Id":"p1","sourceProposalId":"p1","DocumentId":"doc_1"},"as":"f"},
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
    public async Task Simulator_DirectInvoke_MultipleProducerInstances_MatchByRelationshipKey() {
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
              entitlement: Entitlement optional
              Last: Text default("")
              Check: action (request: EntitlementQuery) {
                assign Last to "ran"
                invoke entitlement.View(request: request)
              }
            }
            """;
        var compiled = Compile(("billing.poly", billing), ("mcp.poly", mcp));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        await Assert.That(simulator.Create("billing", "Entitlement", new Dictionary<string, object?> { ["Id"] = "e1", ["Meter"] = "Documents" }).Succeeded).IsTrue();
        await Assert.That(simulator.Create("billing", "Entitlement", new Dictionary<string, object?> { ["Id"] = "e2", ["Meter"] = "Writes" }).Succeeded).IsTrue();
        var mismatch = simulator.Create("mcp", "Quota", new Dictionary<string, object?> { ["Id"] = "q1", ["entitlementId"] = "missing" });
        await Assert.That(mismatch.Succeeded).IsTrue();
        var missing = simulator.Invoke("mcp", mismatch.InstanceId!, "Check", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["Id"] = "missing", ["Meter"] = "Documents" },
        });
        await Assert.That(missing.Succeeded).IsFalse();
        await Assert.That(missing.Failure).IsNotNull();
        await Assert.That(simulator.FindInstance("mcp", mismatch.InstanceId!)!.Properties["Last"]).IsEqualTo("");
        var match = simulator.Create("mcp", "Quota", new Dictionary<string, object?> { ["Id"] = "q2", ["entitlementId"] = "e2" });
        await Assert.That(match.Succeeded).IsTrue();
        var matched = simulator.Invoke("mcp", match.InstanceId!, "Check", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["Id"] = "e2", ["Meter"] = "Writes" },
        });
        await Assert.That(matched.Succeeded).IsTrue().Because(matched.Message ?? "");
        await Assert.That(simulator.FindInstance("mcp", match.InstanceId!)!.Properties["Last"]).IsEqualTo("ran");
    }

    [Test]
    public async Task Mcp_WorkspacePath_ExplicitDeferredExternalRelay_QueuesUntilDrain() {
        var dir = HostingTestSupport.TempDir();
        await System.IO.File.WriteAllTextAsync(Path.Combine(dir, "authoring.poly"), Authoring);
        await System.IO.File.WriteAllTextAsync(Path.Combine(dir, "realtime.poly"), Realtime);
        var harness = PolySurfaceHarness.New();
        var opened = harness.Workspace(path: dir);
        await Assert.That(opened.Success).IsTrue().Because(opened.Summary);
        var workspace = opened.Workspace!;
        var steps = """
            [
              {"op":"create","domain":"authoring","entity":"Proposal","properties":{"Id":"p1"},"as":"p"},
              {"op":"create","domain":"realtime","entity":"DocumentFeed","properties":{"Id":"p1","sourceProposalId":"p1","DocumentId":"doc_1"},"as":"f"},
              {"op":"invoke","domain":"authoring","instanceId":"p","action":"Accept","args":{"request":{"documentId":"doc_1","revision":42}}},
              {"op":"get","domain":"realtime","instanceId":"f"},
              {"op":"drain"},
              {"op":"get","domain":"realtime","instanceId":"f"}
            ]
            """;

        var simulated = harness.Simulate(workspace, steps, autoDeliver: false);

        await Assert.That(simulated.Success).IsTrue().Because(simulated.Summary);
        var stepsRun = simulated.Steps;
        var invoke = stepsRun.Single(step => step.Op == "invoke");
        await Assert.That(invoke.Ok).IsTrue().Because(invoke.Summary);
        var gets = stepsRun.Where(step => step.Op == "get").ToList();
        await Assert.That(gets[0].Data?["Properties"]?["Revision"]?.ToString()).IsEqualTo("0");
        await Assert.That(gets[1].Data?["Properties"]?["Revision"]?.ToString()).IsEqualTo("7");
        var drain = stepsRun.Single(step => step.Op == "drain");
        await Assert.That(drain.Ok).IsTrue().Because(drain.Summary);
    }

    private const string AlphaCascade = """
        domain Alpha
        uses authoring

        public value AlphaPing {
          Tag: Text
        }

        public entity AlphaFeed key(Id) {
          Id: Text
          proposal: Proposal optional
          Tag: Text default("alpha")
          State: Text default("")
          Revision: Number default(0)
          DocumentId: Text default("")
          Open: stage {
            Accepted: action (request: ProposalAcceptedPayload) {
              assign State to "alpha"
              assign Revision to 1
              transition to Fired
            }
          }
          Fired: stage { }
        }

        AlphaAccepted: event AlphaPing on AlphaFeed.Fired
        ObserveProposalAccepted: bind Authoring ProposalAccepted to Accepted request
        """;

    private const string BetaCascade = """
        domain Beta
        uses alpha

        Sink: entity {
          Id: Text
          feed: AlphaFeed optional
          Tag: Text default("")
          State: Text default("")
          HandleAlpha: action (request: AlphaPing) {
            assign State to "beta"
          }
        }

        ObserveAlphaAccepted: bind Alpha AlphaAccepted to HandleAlpha request
        """;

    private const string ZetaSuccess = """
        domain Zeta
        uses authoring

        AuditLog: entity {
          Id: Text
          proposal: Proposal optional
          State: Text default("")
          Revision: Number default(0)
          DocumentId: Text default("")
          Accepted: action (request: ProposalAcceptedPayload) {
            assign State to "zeta"
            assign Revision to 11
          }
        }

        ObserveProposalAccepted: bind Authoring ProposalAccepted to Accepted request
        """;

    [Test]
    public async Task Simulator_SynchronousFailure_StopsRemainingHandlersAndRollsBackProducer() {
        const string failingAlpha = """
            domain Alpha
            uses authoring

            Feed: entity {
              Id: Text
              proposal: Proposal optional
              State: Number default(0)
              DocumentId: Text default("")
              Accepted: action (request: ProposalAcceptedPayload) require Never {
                assign State to 1
              }
              Never: policy { State < 0 }
            }

            ObserveProposalAccepted: bind Authoring ProposalAccepted to Accepted request
            """;
        var compiled = Compile(
            ("authoring.poly", Authoring),
            ("alpha.poly", failingAlpha),
            ("zeta.poly", ZetaSuccess));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        var producer = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p1" });
        var alpha = simulator.Create("alpha", "Feed", new Dictionary<string, object?> { ["Id"] = "p1", ["proposalId"] = "p1", ["DocumentId"] = "doc_1" });
        var zeta = simulator.Create("zeta", "AuditLog", new Dictionary<string, object?> { ["Id"] = "p1", ["proposalId"] = "p1", ["DocumentId"] = "doc_1" });
        await Assert.That(producer.Succeeded && alpha.Succeeded && zeta.Succeeded).IsTrue().Because(
            $"{producer.Message} {alpha.Message} {zeta.Message}");

        var accepted = simulator.Invoke("authoring", producer.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_1", ["revision"] = 42L },
        });

        await Assert.That(accepted.Succeeded).IsFalse();
        await Assert.That(accepted.HasDeliveryFailure).IsTrue();
        await Assert.That(accepted.Deliveries.Count).IsEqualTo(1);
        await Assert.That(accepted.Deliveries[0].ConsumerDomain).IsEqualTo("alpha");
        await Assert.That(accepted.Deliveries[0].Succeeded).IsFalse();
        await Assert.That(accepted.Deliveries[0].Failure).IsNotNull();
        await Assert.That(simulator.FindInstance("zeta", zeta.InstanceId!)!.Properties["State"]).IsEqualTo("");
        await Assert.That(simulator.FindInstance("alpha", alpha.InstanceId!)!.Properties["State"]).IsEqualTo(0L);
        await Assert.That(simulator.FindInstance("authoring", producer.InstanceId!)!.Stage).IsEqualTo("Open");
    }

    [Test]
    public async Task Simulator_ZeroRelatedRows_NoOpDoesNotBlockOtherHandlers() {
        const string relatedZeta = """
            domain Zeta
            uses authoring

            AuditLog: entity {
              Id: Text
              proposal: Proposal optional
              State: Text default("")
              Accepted: action (request: ProposalAcceptedPayload) {
                assign State to "zeta"
              }
            }

            ObserveProposalAccepted: bind Authoring ProposalAccepted to Accepted request
            """;
        var compiled = Compile(
            ("authoring.poly", Authoring),
            ("alpha.poly", AlphaCascade),
            ("zeta.poly", relatedZeta));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        var producer = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p1" });
        var alpha = simulator.Create("alpha", "AlphaFeed", new Dictionary<string, object?> { ["Id"] = "p1", ["proposalId"] = "p1", ["DocumentId"] = "doc_1" });
        var zeta = simulator.Create("zeta", "AuditLog", new Dictionary<string, object?> { ["Id"] = "unrelated", ["proposalId"] = "other" });
        await Assert.That(producer.Succeeded && alpha.Succeeded && zeta.Succeeded).IsTrue().Because(
            $"{producer.Message} {alpha.Message} {zeta.Message}");
        // zeta has no related AuditLog row: delivery is a successful no-op, alpha still runs.
        var accepted = simulator.Invoke("authoring", producer.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_1", ["revision"] = 42L },
        });
        await Assert.That(accepted.Succeeded).IsTrue().Because(accepted.Message ?? "");
        await Assert.That(accepted.Deliveries.Count).IsEqualTo(2);
        await Assert.That(accepted.Deliveries.All(delivery => delivery.Succeeded)).IsTrue();
        await Assert.That(accepted.Deliveries.Select(delivery => delivery.ConsumerDomain).ToList())
            .IsEquivalentTo(["alpha", "zeta"]);
        await Assert.That(simulator.FindInstance("alpha", alpha.InstanceId!)!.Properties["State"]).IsEqualTo("alpha");
        await Assert.That(accepted.Deliveries.Single(delivery => delivery.ConsumerDomain == "zeta").InstanceId).IsNull();
        await Assert.That(simulator.FindInstance("zeta", zeta.InstanceId!)!.Properties["State"]).IsEqualTo("");
        await Assert.That(simulator.FindInstance("authoring", producer.InstanceId!)!.Stage).IsEqualTo("Accepted");
    }

    [Test]
    public async Task Simulator_SynchronousEventCascade_IsDepthFirstInContext() {
        var compiled = Compile(
            ("authoring.poly", Authoring),
            ("alpha.poly", AlphaCascade),
            ("beta.poly", BetaCascade),
            ("zeta.poly", ZetaSuccess));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        var producer = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p1" });
        var alpha = simulator.Create("alpha", "AlphaFeed", new Dictionary<string, object?> { ["Id"] = "p1", ["proposalId"] = "p1", ["DocumentId"] = "doc_1" });
        var beta = simulator.Create("beta", "Sink", new Dictionary<string, object?> { ["Id"] = "p1", ["feedId"] = "p1", ["Tag"] = "alpha" });
        var zeta = simulator.Create("zeta", "AuditLog", new Dictionary<string, object?> { ["Id"] = "p1", ["proposalId"] = "p1", ["DocumentId"] = "doc_1" });
        await Assert.That(producer.Succeeded && alpha.Succeeded && beta.Succeeded && zeta.Succeeded).IsTrue();

        var accepted = simulator.Invoke("authoring", producer.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_1", ["revision"] = 42L },
        });

        await Assert.That(accepted.Succeeded).IsTrue().Because(accepted.Message ?? "");
        await Assert.That(string.Join(",", accepted.Deliveries.Select(delivery => delivery.ConsumerDomain)))
            .IsEqualTo("alpha,beta,zeta");
        await Assert.That(accepted.Deliveries.All(delivery => delivery.Succeeded)).IsTrue();
        await Assert.That(simulator.FindInstance("alpha", alpha.InstanceId!)!.Properties["State"]).IsEqualTo("alpha");
        await Assert.That(simulator.FindInstance("beta", beta.InstanceId!)!.Properties["State"]).IsEqualTo("beta");
        await Assert.That(simulator.FindInstance("zeta", zeta.InstanceId!)!.Properties["State"]).IsEqualTo("zeta");
    }

    [Test]
    public async Task Mcp_WorkspacePath_SynchronousHandlerFailure_MarksStepFailedAndRunsLaterHandlers() {
        const string failingAlpha = """
            domain Alpha
            uses authoring

            Feed: entity {
              Id: Text
              proposal: Proposal optional
              State: Number default(0)
              DocumentId: Text default("")
              Accepted: action (request: ProposalAcceptedPayload) require Never {
                assign State to 1
              }
              Never: policy { State < 0 }
            }

            ObserveProposalAccepted: bind Authoring ProposalAccepted to Accepted request
            """;
        var dir = HostingTestSupport.TempDir();
        await System.IO.File.WriteAllTextAsync(Path.Combine(dir, "authoring.poly"), Authoring);
        await System.IO.File.WriteAllTextAsync(Path.Combine(dir, "alpha.poly"), failingAlpha);
        await System.IO.File.WriteAllTextAsync(Path.Combine(dir, "zeta.poly"), ZetaSuccess);
        var harness = PolySurfaceHarness.New();
        var opened = harness.Workspace(path: dir);
        await Assert.That(opened.Success).IsTrue().Because(opened.Summary);
        var steps = """
            [
              {"op":"create","domain":"authoring","entity":"Proposal","properties":{"Id":"p1"},"as":"p"},
              {"op":"create","domain":"alpha","entity":"Feed","properties":{"Id":"p1","proposalId":"p1","DocumentId":"doc_1"},"as":"f"},
              {"op":"create","domain":"zeta","entity":"AuditLog","properties":{"Id":"p1","proposalId":"p1","DocumentId":"doc_1"},"as":"z"},
              {"op":"invoke","domain":"authoring","instanceId":"p","action":"Accept","args":{"request":{"documentId":"doc_1","revision":42}}},
              {"op":"get","domain":"zeta","instanceId":"z"}
            ]
            """;

        var simulated = harness.Simulate(opened.Workspace!, steps, reset: false, stopOnError: false);

        await Assert.That(simulated.Success).IsTrue().Because(simulated.Summary);
        var invoke = simulated.Steps.Single(step => step.Op == "invoke");
        await Assert.That(invoke.Ok).IsFalse();
        await Assert.That(invoke.Data?["deliveries"]!.AsArray().Count).IsEqualTo(1);
        var get = simulated.Steps.Single(step => step.Op == "get");
        await Assert.That(get.Data?["Properties"]?["State"]?.ToString()).IsEqualTo("");
    }

    [Test]
    public async Task Mcp_WorkspacePath_ModeSwitchWithPendingExternalRelay_RefusesAndResetRecovers() {
        var dir = HostingTestSupport.TempDir();
        await System.IO.File.WriteAllTextAsync(Path.Combine(dir, "authoring.poly"), Authoring);
        await System.IO.File.WriteAllTextAsync(Path.Combine(dir, "realtime.poly"), Realtime);
        var harness = PolySurfaceHarness.New();
        var opened = harness.Workspace(path: dir);
        await Assert.That(opened.Success).IsTrue().Because(opened.Summary);
        var workspace = opened.Workspace!;
        var produce = """
            [
              {"op":"create","domain":"authoring","entity":"Proposal","properties":{"Id":"p1"},"as":"p"},
              {"op":"create","domain":"realtime","entity":"DocumentFeed","properties":{"Id":"p1","sourceProposalId":"p1","DocumentId":"doc_1"},"as":"f"},
              {"op":"invoke","domain":"authoring","instanceId":"p","action":"Accept","args":{"request":{"documentId":"doc_1","revision":42}}}
            ]
            """;
        var deferred = harness.Simulate(workspace, produce, autoDeliver: false);
        await Assert.That(deferred.Success).IsTrue().Because(deferred.Summary);

        var refused = harness.Simulate(workspace, """[{"op":"list","domain":"realtime"}]""", reset: false, autoDeliver: true);
        await Assert.That(refused.Success).IsFalse();

        var recovered = harness.Simulate(workspace, """
            [
              {"op":"create","domain":"authoring","entity":"Proposal","properties":{"Id":"p2"},"as":"p"},
              {"op":"create","domain":"realtime","entity":"DocumentFeed","properties":{"Id":"p2","sourceProposalId":"p2","DocumentId":"doc_2"},"as":"f"},
              {"op":"invoke","domain":"authoring","instanceId":"p","action":"Accept","args":{"request":{"documentId":"doc_2","revision":9}}},
              {"op":"get","domain":"realtime","instanceId":"f"}
            ]
            """, reset: true, autoDeliver: true);
        await Assert.That(recovered.Success).IsTrue().Because(recovered.Summary);
        var invoke = recovered.Steps.Single(step => step.Op == "invoke");
        await Assert.That(invoke.Ok).IsTrue().Because(invoke.Summary);
        var get = recovered.Steps.Single(step => step.Op == "get");
        await Assert.That(get.Data?["Properties"]?["Revision"]?.ToString()).IsEqualTo("7");
    }

    [Test]
    public async Task GeneratedHost_DefaultSynchronousDispatchAndTransactionalOutboxBoundaries_Runtime() {
        var compiled = Compile(
            ("authoring.poly", Authoring),
            ("realtime.poly", Realtime),
            ("billing.poly", """
                domain Billing
                public enum Meter { Documents, Writes }
                public value UsageCharge { Meter: Meter Quantity: Number }
                public entity Entitlement key(Id) {
                  Id: Text
                  Limit: Number default(0)
                  public action View (request: UsageCharge) { }
                  public action Bump { assign Limit to Limit + 1 }
                }
                """),
            ("mcp.poly", """
                domain Mcp
                uses billing
                Quota: entity {
                  Id: Text
                  entitlement: Entitlement optional
                  Last: Number default(0)
                  LimitRead: Number default(0)
                  Check: action (request: UsageCharge) {
                    assign Last to 5
                    invoke entitlement.View(request: request)
                    assign LimitRead to entitlement.Limit
                    invoke entitlement.Bump
                  }
                }
                """));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var host = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceHost.cs").Text;
        var contracts = plan.Files.Single(file => file.RelativePath == "Contracts/Contracts.cs").Text;
        await Assert.That(host).DoesNotContain("WorkspaceExecutionContext");
        await Assert.That(host).DoesNotContain("AsyncLocal");
        await Assert.That(host).Contains("AuthoringProposalAcceptedEventDispatcher");
        await Assert.That(host).DoesNotContain("BillingOperationsAdapter");
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains("RealtimeObserveProposalAcceptedEventHandler");
        await Assert.That(integration).Contains("public sealed class BillingEntitlementAccessAdapter : global::Poly.Generated.Billing.IBillingEntitlementAccess");
        await Assert.That(integration).Contains("PolyRuntimeStorage.JoinAmbientTransaction(db);");
        await Assert.That(integration).DoesNotContain("GetAwaiter().GetResult()");
        var billingContract = plan.Files.Single(file => file.RelativePath == "Contracts/Billing.cs").Text;
        await Assert.That(billingContract).Contains("public interface IBillingEntitlementAccess");
        await Assert.That(billingContract).Contains("Task<DomainResult> ViewAsync(string Id, UsageCharge request, CancellationToken ct = default);");
        await Assert.That(billingContract).Contains("Task<DomainResult<long>> ReadLimitAsync(string Id, CancellationToken ct = default);");
        var quotaSource = File(compiled, "mcp.poly").Files.Single(file => file.FileName == "Quota.cs").Source;
        await Assert.That(quotaSource).Contains("public async Task<DomainResult> CheckAsync(");
        await Assert.That(quotaSource).Contains("await billingEntitlementAccess.ViewAsync(this.EntitlementId!, request, ct)");
        await Assert.That(quotaSource).Contains("await billingEntitlementAccess.BumpAsync(this.EntitlementId!, ct)");
        await Assert.That(quotaSource).DoesNotContain("__BindOperation_");
        foreach (var file in plan.Files)
            await Assert.That(file.Text).DoesNotContain("GetAwaiter().GetResult()");
        await Assert.That(host).DoesNotContain("WorkspaceOutbox");
        await Assert.That(host).DoesNotContain("IOutbox");
        await Assert.That(host).DoesNotContain("OutboxIntent");
        await Assert.That(contracts).Contains("TransactionalOutbox");
        await Assert.That(contracts).Contains("TransactionalOutboxBoundary");
        await Assert.That(contracts).Contains("TransactionalOutboxRecord");
        await Assert.That(contracts).Contains("string? AggregateType = null");
        await Assert.That(contracts).Contains("string? AggregateId = null");
        await Assert.That(contracts).Contains("string? EntitySnapshotJson = null");
        await Assert.That(contracts).Contains("ThirdPartyApi");
        await Assert.That(contracts).Contains("CrossServiceRelay");
        await Assert.That(contracts).DoesNotContain("OwnedInProcess");
        await Assert.That(contracts).DoesNotContain("IOutbox {");
        await Assert.That(contracts).DoesNotContain("OutboxIntent");
        var outboxSnapshots = plan.Files.Single(file => file.RelativePath == "Contracts/OutboxSnapshots.cs").Text;
        await Assert.That(outboxSnapshots).Contains("namespace Poly.Generated.Internal;");
        await Assert.That(outboxSnapshots).Contains("public sealed record ProposalOutboxSnapshot(");
        var outboxHelper = plan.Files.Single(file => file.RelativePath == "Authoring/AuthoringOutbox.cs").Text;
        await Assert.That(outboxHelper).Contains("public static class AuthoringOutbox");
        await Assert.That(outboxHelper).Contains("CreateProposalAcceptedRecord(");
        await Assert.That(outboxHelper).Contains("TransactionalOutboxRecord");
        await Assert.That(outboxHelper).Contains("ProposalOutboxSnapshot");

        const string probe = """
            using System;
            using Poly.Generated.Authoring;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            namespace Probe;
            public static class Probe {
                public static string Run() {
                    var calls = 0;
                    EventEnvelope<ProposalAcceptedPayload>? seen = null;
                    var dispatcher = new AuthoringProposalAcceptedEventDispatcher {
                        RealtimeObserveProposalAcceptedHandler = envelope => {
                            calls++;
                            seen = envelope;
                            return ContractCallResult.Success();
                        },
                    };
                    var payload = new ProposalAcceptedPayload { DocumentId = "doc_1", Revision = 42 };
                    var ok = dispatcher.Dispatch(new EventEnvelope<ProposalAcceptedPayload>("e1", "authoring", "ProposalAccepted", "key1", payload));
                    if (!ok.Succeeded || calls != 1 || seen?.IdempotencyKey != "key1")
                        return $"sync failed: {ok.ErrorMessage} calls={calls}";
                    var failed = new AuthoringProposalAcceptedEventDispatcher {
                        RealtimeObserveProposalAcceptedHandler = _ => ContractCallResult.Failure("boom", DomainFailureKind.Constraint),
                    };
                    var failure = failed.Dispatch(new EventEnvelope<ProposalAcceptedPayload>("e2", "authoring", "ProposalAccepted", "key2", payload));
                    if (failure.Succeeded || failure.ErrorMessage != "boom" || failure.ErrorKind != DomainFailureKind.Constraint)
                        return "failure propagation failed";
                    var missing = new AuthoringProposalAcceptedEventDispatcher {
                        RealtimeObserveProposalAcceptedHandler = null!,
                    }.Dispatch(new EventEnvelope<ProposalAcceptedPayload>("e3", "authoring", "ProposalAccepted", "key3", payload));
                    if (missing.Succeeded || missing.ErrorKind != DomainFailureKind.MissingHandler)
                        return "missing handler did not fail closed";
                    try {
                        TransactionalOutboxBoundary.RequireExternal((OutboxBoundaryKind)0);
                        return "invalid boundary accepted";
                    }
                    catch (ArgumentOutOfRangeException) { }
                    try {
                        _ = new ProbeOutbox((OutboxBoundaryKind)0);
                        return "invalid outbox boundary accepted";
                    }
                    catch (ArgumentOutOfRangeException) { }
                    var outbox = new ProbeOutbox(OutboxBoundaryKind.CrossServiceRelay);
                    try {
                        outbox.AppendInTransaction(new ProbeUow { IsActive = false },
                            new TransactionalOutboxRecord("e1", "authoring", "ProposalAccepted", "key", "Payload", "{}"));
                        return "inactive unit of work accepted";
                    }
                    catch (InvalidOperationException) { }
                    if (outbox.Appends != 0)
                        return "inactive append reached store";
                    outbox.AppendInTransaction(new ProbeUow { IsActive = true },
                        new TransactionalOutboxRecord("e2", "authoring", "ProposalAccepted", "key2", "Payload", "{}"));
                    if (outbox.Appends != 1 || outbox.Boundary != OutboxBoundaryKind.CrossServiceRelay)
                        return "active append did not reach store";
                    return "ok";
                }
                private sealed class ProbeUow : IStorageUnitOfWork {
                    public bool IsActive { get; init; }
                }
                private sealed class ProbeOutbox : TransactionalOutbox {
                    public ProbeOutbox(OutboxBoundaryKind boundary) : base(boundary) { }
                    public int Appends { get; private set; }
                    protected override void AppendCore(IStorageUnitOfWork unitOfWork, TransactionalOutboxRecord record) {
                        Appends++;
                    }
                }
            }
            """;
        var files = plan.Files
            .Where(file => file.RelativePath != "Host/WorkspaceIntegration.cs"
                && !file.RelativePath.EndsWith("Outbox.cs", StringComparison.Ordinal))
            .Select(file => (FileName: file.RelativePath, Source: file.Text))
            .ToList();
        files.Add(("Probe.cs", probe));
        var assembly = ExportedCSharp.CompileAndLoad([.. files]);
        var result = assembly.GetType("Probe.Probe")!.GetMethod("Run")!.Invoke(null, null);
        await Assert.That(result).IsEqualTo("ok");
    }

    [Test]
    public async Task GeneratedHost_ContinueAfterFailureAndDepthFirstCascade_Runtime() {
        var compiled = Compile(
            ("authoring.poly", Authoring),
            ("alpha.poly", AlphaCascade),
            ("beta.poly", BetaCascade),
            ("zeta.poly", ZetaSuccess));
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        const string probe = """
            using System;
            using System.Collections.Generic;
            using Poly.Generated.Alpha;
            using Poly.Generated.Authoring;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            namespace ProbeCascade;
            public static class Probe {
                public static string Run() {
                    var order = new List<string>();
                    var payload = new ProposalAcceptedPayload { DocumentId = "doc_1", Revision = 42 };
                    var alphaDispatcher = new AlphaAcceptedEventDispatcher() {
                        BetaObserveAlphaAcceptedHandler = _ => {
                            order.Add("beta");
                            return ContractCallResult.Success();
                        },
                    };
                    var dispatcher = new AuthoringProposalAcceptedEventDispatcher() {
                        AlphaObserveProposalAcceptedHandler = _ => {
                            order.Add("alpha");
                            return alphaDispatcher.Dispatch(new EventEnvelope<AlphaPing>(
                                "a1", "alpha", "AlphaAccepted", "key-alpha", new AlphaPing { Tag = "alpha" }));
                        },
                        ZetaObserveProposalAcceptedHandler = _ => {
                            order.Add("zeta");
                            return ContractCallResult.Success();
                        },
                    };
                    var ok = dispatcher.Dispatch(new EventEnvelope<ProposalAcceptedPayload>(
                        "e1", "authoring", "ProposalAccepted", "key1", payload));
                    if (!ok.Succeeded || string.Join(",", order) != "alpha,beta,zeta")
                        return "cascade failed: " + string.Join(",", order);
                    var failureOrder = new List<string>();
                    var failing = new AuthoringProposalAcceptedEventDispatcher() {
                        AlphaObserveProposalAcceptedHandler = _ => {
                            failureOrder.Add("alpha");
                            return ContractCallResult.Failure("boom", DomainFailureKind.Constraint);
                        },
                        ZetaObserveProposalAcceptedHandler = _ => {
                            failureOrder.Add("zeta");
                            return ContractCallResult.Success();
                        },
                    };
                    var failure = failing.Dispatch(new EventEnvelope<ProposalAcceptedPayload>(
                        "e2", "authoring", "ProposalAccepted", "key2", payload));
                    if (failure.Succeeded || failure.ErrorKind != DomainFailureKind.Constraint
                        || string.Join(",", failureOrder) != "alpha")
                        return "failure did not stop at first handler: " + string.Join(",", failureOrder);
                    var preflightOrder = new List<string>();
                    var missing = new AuthoringProposalAcceptedEventDispatcher() {
                        AlphaObserveProposalAcceptedHandler = null!,
                        ZetaObserveProposalAcceptedHandler = _ => {
                            preflightOrder.Add("zeta");
                            return ContractCallResult.Success();
                        },
                    };
                    var missingResult = missing.Dispatch(new EventEnvelope<ProposalAcceptedPayload>(
                        "e3", "authoring", "ProposalAccepted", "key3", payload));
                    if (missingResult.Succeeded || missingResult.ErrorKind != DomainFailureKind.MissingHandler
                        || preflightOrder.Count != 0)
                        return "missing handler was not refused before any handler ran";
                    return "ok";
                }
            }
            """;
        var files = plan.Files
            .Where(file => file.RelativePath != "Host/WorkspaceIntegration.cs"
                && !file.RelativePath.EndsWith("Outbox.cs", StringComparison.Ordinal))
            .Select(file => (FileName: file.RelativePath, Source: file.Text))
            .ToList();
        files.Add(("Probe.cs", probe));
        var assembly = ExportedCSharp.CompileAndLoad([.. files]);
        var result = assembly.GetType("ProbeCascade.Probe")!.GetMethod("Run")!.Invoke(null, null);
        await Assert.That(result).IsEqualTo("ok");
    }
}