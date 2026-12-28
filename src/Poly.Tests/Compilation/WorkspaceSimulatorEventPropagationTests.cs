using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.Product;

namespace Poly.Tests.Compilation;

/// <summary>
/// WorkspaceSimulator event propagation through the shared subscriber plan: stateless handlers
/// need no rows, stateful handlers hydrate only the consumer rows whose derived stored key matches the
/// event's producer key through the handler's direct relationship, zero related rows is a
/// successful no-op, and a failing handler rolls the whole step back atomically. Unrelated entity
/// types stay untouched. All ids are independently prefixed like the ui-backend workspace.
/// </summary>
public sealed class WorkspaceSimulatorEventPropagationTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite

        public value ProposalAcceptedPayload {
          Id: Text
          baseRevision: Number
          reviewerDisplayName: Text
          at: DateTime
        }

        public entity Proposal key(Id) {
          Id: Text unique prefixed("prop_")
          AcceptedRevision: Number default(0)
          Open: stage {
            public action Accept (request: ProposalAcceptedPayload) {
              transition to Accepted
            }
          }
          Accepted: stage { }
        }

        ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accepted
        """;

    private const string Realtime = """
        domain Realtime
        uses sqlite
        uses authoring

        DocumentFeed: entity key(Id) {
          Id: Text unique prefixed("doc_")
          revision: Number default(0)
          OnProposalAccepted: action (request: ProposalAcceptedPayload) {
          }
        }

        ObserveProposalAccepted: bind Authoring ProposalAccepted to OnProposalAccepted request
        """;

    private const string DecompositionStateless = """
        domain Decomposition
        uses sqlite
        uses authoring

        DecompositionWorkspace: entity key(Id) {
          Id: Text unique prefixed("dws_")
          OnProposalAccepted: action (request: ProposalAcceptedPayload) {
          }
        }

        ObserveProposalAccepted: bind Authoring ProposalAccepted to OnProposalAccepted request
        """;

    private const string DecompositionProducer = """
        domain Decomposition
        uses sqlite

        public value DraftRecordedPayload {
          domainName: Text
          tableCount: Number
          draftSuccess: Boolean
          errorCount: Number
          published: Boolean
        }

        public entity DecompositionRun key(Id) {
          Id: Text unique prefixed("drun_")
          published: Boolean default(false)
          public action PublishDraft (request: DraftRecordedPayload) {
            assign published to true
          }
        }

        DraftRecorded: event DraftRecordedPayload on DecompositionRun.PublishDraft
        """;

    private const string Projection = """
        domain Projection
        uses sqlite
        uses decomposition

        ProjectionResult: entity key(Id) {
          Id: Text unique prefixed("proj_")
          run: DecompositionRun optional
          draftRecorded: Boolean default(false)
          OnDraftRecorded: action (request: DraftRecordedPayload) {
            assign draftRecorded to true
          }
        }

        AuditNote: entity key(Id) {
          Id: Text unique prefixed("note_")
          marked: Boolean default(false)
        }

        ObserveDraftRecorded: bind Decomposition DraftRecorded to OnDraftRecorded request
        """;

    private const string ParityProducer = """
        domain Parity
        uses sqlite

        public value ParityCompletedPayload {
          documentRevision: Text
          rowCount: Number
          completed: Boolean
        }

        public entity ParityReport key(Id) {
          Id: Text unique prefixed("parity_")
          completed: Boolean default(false)
          public action Complete (request: ParityCompletedPayload) {
            assign completed to true
          }
        }

        ParityCompleted: event ParityCompletedPayload on ParityReport.Complete
        """;

    private const string Cutover = """
        domain Cutover
        uses sqlite
        uses parity

        CutoverPlan: entity key(Id) {
          Id: Text unique prefixed("cutover_")
          report: ParityReport optional
          parityLinked: Boolean default(false)
          OnParityCompleted: action (request: ParityCompletedPayload) {
            assign parityLinked to true
          }
        }

        CutoverSlice: entity key(Id) {
          Id: Text unique prefixed("cslice_")
          moved: Boolean default(false)
        }

        ObserveParityCompleted: bind Parity ParityCompleted to OnParityCompleted request
        """;

    private const string FilterProducer = """
        domain Producer
        uses sqlite

        public value FilterPayload {
          targetSlot: Text
          note: Text
          extra: Text
        }

        public entity Run key(Id) {
          Id: Text unique prefixed("run_")
          fired: Boolean default(false)
          public action Fire (request: FilterPayload) {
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
          run: Run optional
          slot: Text default("")
          note: Text default("")
          OnFire: action (request: FilterPayload) require Length(request.targetSlot) > 0 {
            assign note to request.note
          }
        }

        Unrelated: entity key(Id) {
          Id: Text unique prefixed("other_")
          note: Text default("")
        }

        Observe: bind Producer Fired to OnFire request
        """;

    private const string ConditionalFilterConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        Row: entity key(Id) {
          Id: Text unique prefixed("row_")
          run: Run optional
          slot: Text
          seen: Number default(0)
          hits: Number default(0)
          OnFire: action (request: FilterPayload) {
            assign seen to seen + 1
            if (request.targetSlot == slot) {
              assign hits to hits + 1
            }
          }
        }

        Observe: bind Producer Fired to OnFire request
        """;

    private const string FailingProducer = """
        domain Producer
        uses sqlite

        public value FailurePayload {
          note: Text
        }

        public entity Run key(Id) {
          Id: Text unique prefixed("run_")
          fired: Boolean default(false)
          public action Fire (request: FailurePayload) {
            assign fired to true
          }
        }

        Fired: event FailurePayload on Run.Fire
        """;

    private const string FailingConsumer = """
        domain Consumer
        uses sqlite
        uses producer

        Row: entity key(Id) {
          Id: Text
          run: Run optional
          flag: Boolean default(false)
          status: Text default("")
          Allowed: policy { not flag }
          OnFire: action (request: FailurePayload) require Allowed {
            assign status to "done"
          }
        }

        Observe: bind Producer Fired to OnFire request
        """;

    private static WorkspaceCompileResult CompileRaw(params (string File, string Source)[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = CompileRaw(documents);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(diagnostic => diagnostic.IsError)
                    .Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static Dictionary<string, object?> ProposalPayload() => new() {
        ["request"] = new Dictionary<string, object?> {
            ["Id"] = "prop_42",
            ["baseRevision"] = 7L,
            ["reviewerDisplayName"] = "Ada",
            ["at"] = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc),
        },
    };

    private static Dictionary<string, object?> DraftPayload() => new() {
        ["request"] = new Dictionary<string, object?> {
            ["domainName"] = "orders",
            ["tableCount"] = 3L,
            ["draftSuccess"] = true,
            ["errorCount"] = 0L,
            ["published"] = true,
        },
    };

    [Test]
    public async Task Simulator_ProposalAccepted_StatelessHandlersNeedNoConsumerRows() {
        var compiled = Compile(
            ("authoring.poly", Authoring),
            ("realtime.poly", Realtime),
            ("decomposition.poly", DecompositionStateless));
        var simulator = new WorkspaceSimulator(compiled);
        var proposal = simulator.Create("authoring", "Proposal");
        await Assert.That(proposal.Succeeded).IsTrue().Because(proposal.Message ?? "");
        var proposalId = Convert.ToString(simulator.FindInstance("authoring", proposal.InstanceId!)!.Properties["Id"])!;
        await Assert.That(proposalId).StartsWith("prop_");
        await Assert.That(simulator.Instances("realtime")).IsEmpty();
        await Assert.That(simulator.Instances("decomposition")).IsEmpty();

        var accepted = simulator.Invoke("authoring", proposal.InstanceId!, "Accept", ProposalPayload());

        await Assert.That(accepted.Succeeded).IsTrue().Because(accepted.Message ?? "");
        await Assert.That(accepted.Deliveries.Count).IsEqualTo(2);
        await Assert.That(accepted.Deliveries.All(delivery => delivery.Succeeded)).IsTrue();
        await Assert.That(accepted.Deliveries.All(delivery => delivery.InstanceId is null)).IsTrue();
        await Assert.That(accepted.Deliveries.Select(delivery => delivery.ConsumerDomain).ToList())
            .IsEquivalentTo(["realtime", "decomposition"]);
        await Assert.That(simulator.Instances("realtime")).IsEmpty();
        await Assert.That(simulator.Instances("decomposition")).IsEmpty();
    }

    [Test]
    public async Task Simulator_DraftRecorded_RelationshipUpdatesOnlyRelatedRowsAndLeavesOtherEntitiesUntouched() {
        var compiled = Compile(
            ("decomposition.poly", DecompositionProducer),
            ("projection.poly", Projection));
        var handlers = compiled.Documents.Single(document => document.DomainName == "Projection")
            .Files.Single(file => file.FileName == "ProjectionHandlers.cs").Source;
        var eventStart = handlers.IndexOf("__EventOnDraftRecordedAsync", StringComparison.Ordinal);
        await Assert.That(eventStart).IsGreaterThan(-1);
        var eventTail = handlers[eventStart..];
        var nextMethod = eventTail.IndexOf("\n    public ", 1, StringComparison.Ordinal);
        var eventMethod = nextMethod > 0 ? eventTail[..nextMethod] : eventTail;
        await Assert.That(eventMethod).Contains(".Where(");
        await Assert.That(eventMethod).Contains("x.RunId == aggregateId");
        await Assert.That(eventMethod).Contains("if (_db.Database.IsRelational())");
        await Assert.That(eventMethod).Contains(".ExecuteUpdateAsync(");
        await Assert.That(eventMethod).Contains("SetProperty(x => x.DraftRecorded, true)");
        await Assert.That(eventMethod).Contains("+ 1L)");
        await Assert.That(eventMethod).DoesNotContain("MissingTarget");
        await Assert.That(eventMethod).Contains("string aggregateId");
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("decomposition", "DecompositionRun");
        await Assert.That(run.Succeeded).IsTrue().Because(run.Message ?? "");
        var runId = Convert.ToString(simulator.FindInstance("decomposition", run.InstanceId!)!.Properties["Id"])!;
        await Assert.That(runId).StartsWith("drun_");
        var first = simulator.Create("projection", "ProjectionResult", new Dictionary<string, object?> { ["runId"] = runId });
        var second = simulator.Create("projection", "ProjectionResult", new Dictionary<string, object?> { ["runId"] = runId });
        var third = simulator.Create("projection", "ProjectionResult", new Dictionary<string, object?> { ["runId"] = runId });
        var unrelatedRun = simulator.Create("projection", "ProjectionResult", new Dictionary<string, object?> { ["runId"] = "drun_other" });
        var unlinked = simulator.Create("projection", "ProjectionResult");
        var unrelated = simulator.Create("projection", "AuditNote");
        await Assert.That(first.Succeeded && second.Succeeded && third.Succeeded && unrelatedRun.Succeeded
            && unlinked.Succeeded && unrelated.Succeeded)
            .IsTrue().Because($"{first.Message} {second.Message} {third.Message} {unrelatedRun.Message} {unlinked.Message} {unrelated.Message}");
        foreach (var result in new[] { first, second, third, unrelatedRun, unlinked }) {
            var id = Convert.ToString(simulator.FindInstance("projection", result.InstanceId!)!.Properties["Id"])!;
            await Assert.That(id).StartsWith("proj_");
        }

        var published = simulator.Invoke("decomposition", run.InstanceId!, "PublishDraft", DraftPayload());

        await Assert.That(published.Succeeded).IsTrue().Because(published.Message ?? "");
        await Assert.That(published.Deliveries.Count).IsEqualTo(3);
        await Assert.That(published.Deliveries.All(delivery => delivery.Succeeded)).IsTrue();
        foreach (var result in new[] { first, second, third })
            await Assert.That(Convert.ToBoolean(simulator.FindInstance("projection", result.InstanceId!)!.Properties["draftRecorded"]))
                .IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("projection", unrelatedRun.InstanceId!)!.Properties["draftRecorded"]))
            .IsFalse();
        await Assert.That(simulator.FindInstance("projection", unlinked.InstanceId!)!.Properties["runId"]).IsNull();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("projection", unlinked.InstanceId!)!.Properties["draftRecorded"]))
            .IsFalse();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("projection", unrelated.InstanceId!)!.Properties["marked"]))
            .IsFalse();

        // Zero related rows is a successful no-op, never MissingTarget.
        simulator.Reset();
        var emptyRun = simulator.Create("decomposition", "DecompositionRun");
        await Assert.That(emptyRun.Succeeded).IsTrue();
        var noop = simulator.Invoke("decomposition", emptyRun.InstanceId!, "PublishDraft", DraftPayload());
        await Assert.That(noop.Succeeded).IsTrue().Because(noop.Message ?? "");
        await Assert.That(noop.Deliveries.Count).IsEqualTo(1);
        await Assert.That(noop.Deliveries[0].Succeeded).IsTrue();
        await Assert.That(noop.Deliveries[0].InstanceId).IsNull();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("decomposition", emptyRun.InstanceId!)!.Properties["published"]))
            .IsTrue();
    }

    [Test]
    public async Task Simulator_ParityCompleted_RelationshipUpdatesOnlyRelatedCutoverPlansAndLeavesOtherEntitiesUntouched() {
        var compiled = Compile(
            ("parity.poly", ParityProducer),
            ("cutover.poly", Cutover));
        var simulator = new WorkspaceSimulator(compiled);
        var report = simulator.Create("parity", "ParityReport");
        await Assert.That(report.Succeeded).IsTrue().Because(report.Message ?? "");
        var reportId = Convert.ToString(simulator.FindInstance("parity", report.InstanceId!)!.Properties["Id"])!;
        await Assert.That(reportId).StartsWith("parity_");
        var firstPlan = simulator.Create("cutover", "CutoverPlan", new Dictionary<string, object?> { ["reportId"] = reportId });
        var secondPlan = simulator.Create("cutover", "CutoverPlan", new Dictionary<string, object?> { ["reportId"] = reportId });
        var unrelatedPlan = simulator.Create("cutover", "CutoverPlan", new Dictionary<string, object?> { ["reportId"] = "parity_other" });
        var slice = simulator.Create("cutover", "CutoverSlice");
        await Assert.That(firstPlan.Succeeded && secondPlan.Succeeded && unrelatedPlan.Succeeded && slice.Succeeded).IsTrue();
        foreach (var plan in new[] { firstPlan, secondPlan, unrelatedPlan }) {
            var id = Convert.ToString(simulator.FindInstance("cutover", plan.InstanceId!)!.Properties["Id"])!;
            await Assert.That(id).StartsWith("cutover_");
            await Assert.That(id).IsNotEqualTo(reportId);
        }

        var completed = simulator.Invoke("parity", report.InstanceId!, "Complete", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> {
                ["documentRevision"] = "r12",
                ["rowCount"] = 2L,
                ["completed"] = true,
            },
        });

        await Assert.That(completed.Succeeded).IsTrue().Because(completed.Message ?? "");
        await Assert.That(completed.Deliveries.Count).IsEqualTo(2);
        await Assert.That(completed.Deliveries.All(delivery => delivery.Succeeded)).IsTrue();
        foreach (var plan in new[] { firstPlan, secondPlan })
            await Assert.That(Convert.ToBoolean(simulator.FindInstance("cutover", plan.InstanceId!)!.Properties["parityLinked"]))
                .IsTrue();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("cutover", unrelatedPlan.InstanceId!)!.Properties["parityLinked"]))
            .IsFalse();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("cutover", slice.InstanceId!)!.Properties["moved"]))
            .IsFalse();
    }

    [Test]
    public async Task Simulator_RelationshipHandler_UpdatesOnlyRelatedRows_AndZeroRelatedIsNoOp() {
        var compiled = Compile(
            ("producer.poly", FilterProducer),
            ("consumer.poly", FilterConsumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run");
        await Assert.That(run.Succeeded).IsTrue().Because(run.Message ?? "");
        var runId = Convert.ToString(simulator.FindInstance("producer", run.InstanceId!)!.Properties["Id"])!;
        var rowA1 = simulator.Create("consumer", "Row", new Dictionary<string, object?> { ["runId"] = runId, ["slot"] = "a" });
        var rowB1 = simulator.Create("consumer", "Row", new Dictionary<string, object?> { ["runId"] = runId, ["slot"] = "b" });
        var rowA2 = simulator.Create("consumer", "Row", new Dictionary<string, object?> { ["runId"] = "run_other", ["slot"] = "a" });
        var rowB2 = simulator.Create("consumer", "Row", new Dictionary<string, object?> { ["runId"] = "run_other", ["slot"] = "b" });
        var unlinked = simulator.Create("consumer", "Row", new Dictionary<string, object?> { ["slot"] = "b" });
        var unrelated = simulator.Create("consumer", "Unrelated");
        await Assert.That(rowA1.Succeeded && rowB1.Succeeded && rowA2.Succeeded
            && rowB2.Succeeded && unlinked.Succeeded && unrelated.Succeeded).IsTrue();

        var matched = simulator.Invoke("producer", run.InstanceId!, "Fire", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> {
                ["targetSlot"] = "b",
                ["note"] = "changed",
                ["extra"] = "ignored",
            },
        });

        await Assert.That(matched.Succeeded).IsTrue().Because(matched.Message ?? "");
        await Assert.That(matched.Deliveries.Count).IsEqualTo(2);
        await Assert.That(matched.Deliveries.All(delivery => delivery.Succeeded)).IsTrue();
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", rowB1.InstanceId!)!.Properties["note"]))
            .IsEqualTo("changed");
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", rowA1.InstanceId!)!.Properties["note"]))
            .IsEqualTo("changed");
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", rowA2.InstanceId!)!.Properties["note"]))
            .IsEqualTo("");
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", rowB2.InstanceId!)!.Properties["note"]))
            .IsEqualTo("");
        await Assert.That(simulator.FindInstance("consumer", unlinked.InstanceId!)!.Properties["runId"]).IsNull();
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", unlinked.InstanceId!)!.Properties["note"]))
            .IsEqualTo("");
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", unrelated.InstanceId!)!.Properties["note"]))
            .IsEqualTo("");
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", run.InstanceId!)!.Properties["fired"]))
            .IsTrue();

        var secondRun = simulator.Create("producer", "Run");
        await Assert.That(secondRun.Succeeded).IsTrue();
        var missing = simulator.Invoke("producer", secondRun.InstanceId!, "Fire", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> {
                ["targetSlot"] = "missing",
                ["note"] = "nope",
                ["extra"] = "ignored",
            },
        });

        await Assert.That(missing.Succeeded).IsTrue().Because(missing.Message ?? "");
        await Assert.That(missing.Deliveries.Count).IsEqualTo(1);
        await Assert.That(missing.Deliveries[0].Succeeded).IsTrue();
        await Assert.That(missing.Deliveries[0].InstanceId).IsNull();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", secondRun.InstanceId!)!.Properties["fired"]))
            .IsTrue();
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", rowB1.InstanceId!)!.Properties["note"]))
            .IsEqualTo("changed");
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", rowA2.InstanceId!)!.Properties["note"]))
            .IsEqualTo("");
    }

    [Test]
    public async Task Simulator_RelatedRows_ConditionalActionSeesOnlyRelatedRows() {
        var compiled = Compile(
            ("producer.poly", FilterProducer),
            ("consumer.poly", ConditionalFilterConsumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run");
        await Assert.That(run.Succeeded).IsTrue().Because(run.Message ?? "");
        var runId = Convert.ToString(simulator.FindInstance("producer", run.InstanceId!)!.Properties["Id"])!;
        var rowA1 = simulator.Create("consumer", "Row", new Dictionary<string, object?> { ["runId"] = runId, ["slot"] = "a" });
        var rowB = simulator.Create("consumer", "Row", new Dictionary<string, object?> { ["runId"] = runId, ["slot"] = "b" });
        var rowA2 = simulator.Create("consumer", "Row", new Dictionary<string, object?> { ["runId"] = runId, ["slot"] = "a" });
        var unrelated = simulator.Create("consumer", "Row", new Dictionary<string, object?> { ["runId"] = "run_other", ["slot"] = "a" });
        await Assert.That(rowA1.Succeeded && rowB.Succeeded && rowA2.Succeeded && unrelated.Succeeded).IsTrue();

        var first = simulator.Invoke("producer", run.InstanceId!, "Fire", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> {
                ["targetSlot"] = "a",
                ["note"] = "changed",
                ["extra"] = "ignored",
            },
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
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", unrelated.InstanceId!)!.Properties["seen"])).IsEqualTo(0L);

        var second = simulator.Invoke("producer", run.InstanceId!, "Fire", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> {
                ["targetSlot"] = "b",
                ["note"] = "second",
                ["extra"] = "ignored",
            },
        });

        await Assert.That(second.Succeeded).IsTrue().Because(second.Message ?? "");
        foreach (var row in new[] { rowA1, rowB, rowA2 }) {
            var snapshot = simulator.FindInstance("consumer", row.InstanceId!)!;
            await Assert.That(Convert.ToInt64(snapshot.Properties["seen"])).IsEqualTo(2L);
        }
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", rowA1.InstanceId!)!.Properties["hits"])).IsEqualTo(1L);
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", rowB.InstanceId!)!.Properties["hits"])).IsEqualTo(1L);
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", rowA2.InstanceId!)!.Properties["hits"])).IsEqualTo(1L);
        await Assert.That(Convert.ToInt64(simulator.FindInstance("consumer", unrelated.InstanceId!)!.Properties["seen"])).IsEqualTo(0L);
    }

    [Test]
    public async Task Simulator_HandlerFailure_FailsFastAndRollsBackProducerAndRelatedRows() {
        var compiled = Compile(
            ("producer.poly", FailingProducer),
            ("consumer.poly", FailingConsumer));
        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run");
        await Assert.That(run.Succeeded).IsTrue().Because(run.Message ?? "");
        var runId = Convert.ToString(simulator.FindInstance("producer", run.InstanceId!)!.Properties["Id"])!;
        var first = simulator.Create("consumer", "Row", new Dictionary<string, object?> {
            ["Id"] = "a",
            ["runId"] = runId,
        });
        var blocked = simulator.Create("consumer", "Row", new Dictionary<string, object?> {
            ["Id"] = "b",
            ["runId"] = runId,
            ["flag"] = true,
        });
        var later = simulator.Create("consumer", "Row", new Dictionary<string, object?> {
            ["Id"] = "c",
            ["runId"] = runId,
        });
        await Assert.That(first.Succeeded && blocked.Succeeded && later.Succeeded).IsTrue()
            .Because($"{first.Message} {blocked.Message} {later.Message}");

        var fired = simulator.Invoke("producer", run.InstanceId!, "Fire", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["note"] = "nope" },
        });

        await Assert.That(fired.Succeeded).IsFalse();
        await Assert.That(fired.HasDeliveryFailure).IsTrue();
        await Assert.That(fired.Deliveries.Count).IsEqualTo(2);
        await Assert.That(fired.Deliveries[0].Succeeded).IsTrue();
        await Assert.That(fired.Deliveries[1].Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", run.InstanceId!)!.Properties["fired"]))
            .IsFalse();
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", first.InstanceId!)!.Properties["status"]))
            .IsEqualTo("");
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", blocked.InstanceId!)!.Properties["status"]))
            .IsEqualTo("");
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", later.InstanceId!)!.Properties["status"]))
            .IsEqualTo("");
    }

    [Test]
    public async Task Compile_StatefulHandlerWithoutRelationship_FailsClosedDmcon026() {
        const string consumer = """
            domain Consumer
            uses producer

            Row: entity key(Id) {
              Id: Text unique prefixed("row_")
              seen: Number default(0)
              OnFire: action (request: FilterPayload) {
                assign seen to seen + 1
              }
            }

            Observe: bind Producer Fired to OnFire request
            """;
        var result = CompileRaw(("producer.poly", FilterProducer), ("consumer.poly", consumer));
        var document = result.Documents.Single(candidate => candidate.DomainName == "Consumer");
        await Assert.That(document.Succeeded).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverUnidentified
            && candidate.IsError);
        var bindLine = Array.FindIndex(consumer.Split('\n'),
            line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1;
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Line).IsEqualTo(bindLine);
        await Assert.That(diagnostic.Column).IsEqualTo(1);
    }

    [Test]
    public async Task Simulator_RelationshipTargetsOnlyRelatedRows_ZeroRelatedNoOp_GeneratorParity() {
        var compiled = Compile(
            ("producer.poly", FilterProducer),
            ("consumer.poly", FilterConsumer));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var internalEvents = plan.Files.Single(file => file.RelativePath == "Contracts/InternalEvents.cs").Text;
        await Assert.That(internalEvents).Contains("public sealed record ConsumerObserveInternalEvent");
        await Assert.That(internalEvents).Contains("public required string TargetSlot { get; init; }");
        await Assert.That(internalEvents).Contains("public required string Note { get; init; }");
        await Assert.That(internalEvents).DoesNotContain("Extra");
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains(
            "var result = await actions.__EventOnFireAsync(__internalEvent, envelope.AggregateId, ct).ConfigureAwait(false);");
        await Assert.That(integration).Contains("var result = actions.__EventOnFire(payload, aggregateId);");
        await Assert.That(integration).DoesNotContain("__EventOnFireAsync(envelope.AggregateId,");
        await Assert.That(integration).DoesNotContain("GetAwaiter().GetResult()");
        var handlers = compiled.Documents.Single(document => document.DomainName == "Consumer")
            .Files.Single(file => file.FileName == "ConsumerHandlers.cs").Source;
        var eventStart = handlers.IndexOf("__EventOnFireAsync", StringComparison.Ordinal);
        await Assert.That(eventStart).IsGreaterThan(-1);
        var eventTail = handlers[eventStart..];
        var nextMethod = eventTail.IndexOf("\n    public ", 1, StringComparison.Ordinal);
        var eventMethod = nextMethod > 0 ? eventTail[..nextMethod] : eventTail;
        await Assert.That(eventMethod).Contains(".Where(");
        await Assert.That(eventMethod).Contains("x.RunId == aggregateId");
        await Assert.That(eventMethod).DoesNotContain("MissingTarget");

        var simulator = new WorkspaceSimulator(compiled);
        var run = simulator.Create("producer", "Run");
        await Assert.That(run.Succeeded).IsTrue().Because(run.Message ?? "");
        var runId = Convert.ToString(simulator.FindInstance("producer", run.InstanceId!)!.Properties["Id"])!;
        var related = simulator.Create("consumer", "Row", new Dictionary<string, object?> {
            ["runId"] = runId,
            ["slot"] = "a",
        });
        var unrelated = simulator.Create("consumer", "Row", new Dictionary<string, object?> {
            ["runId"] = "run_other",
            ["slot"] = "a",
        });
        var unrelatedEntity = simulator.Create("consumer", "Unrelated");
        await Assert.That(related.Succeeded && unrelated.Succeeded && unrelatedEntity.Succeeded).IsTrue()
            .Because($"{related.Message} {unrelated.Message} {unrelatedEntity.Message}");

        var matched = simulator.Invoke("producer", run.InstanceId!, "Fire", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> {
                ["targetSlot"] = "b",
                ["note"] = "changed",
                ["extra"] = "ignored",
            },
        });

        await Assert.That(matched.Succeeded).IsTrue().Because(matched.Message ?? "");
        await Assert.That(matched.Deliveries.Count).IsEqualTo(1);
        await Assert.That(matched.Deliveries.All(delivery => delivery.Succeeded)).IsTrue();
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", related.InstanceId!)!.Properties["note"]))
            .IsEqualTo("changed");
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", unrelated.InstanceId!)!.Properties["note"]))
            .IsEqualTo("");
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", unrelatedEntity.InstanceId!)!.Properties["note"]))
            .IsEqualTo("");

        var secondRun = simulator.Create("producer", "Run");
        await Assert.That(secondRun.Succeeded).IsTrue();
        var missing = simulator.Invoke("producer", secondRun.InstanceId!, "Fire", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> {
                ["targetSlot"] = "missing",
                ["note"] = "nope",
                ["extra"] = "ignored",
            },
        });

        await Assert.That(missing.Succeeded).IsTrue().Because(missing.Message ?? "");
        await Assert.That(missing.Deliveries.Count).IsEqualTo(1);
        await Assert.That(missing.Deliveries[0].Succeeded).IsTrue();
        await Assert.That(missing.Deliveries[0].InstanceId).IsNull();
        await Assert.That(Convert.ToBoolean(simulator.FindInstance("producer", secondRun.InstanceId!)!.Properties["fired"]))
            .IsTrue();
        await Assert.That(Convert.ToString(simulator.FindInstance("consumer", unrelated.InstanceId!)!.Properties["note"]))
            .IsEqualTo("");
    }
}
