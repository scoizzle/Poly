using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Subscriber-only subscription observables: stage entry resolution, cross-domain public
/// entities, action-name refusal, missing/wrong-entity refusals, carried fields, commit groups
/// and cycle metadata.
/// </summary>
public sealed class SubscriberObservableAnalysisTests {
    private static Domain ParseDomain(string poly) {
        var parser = new PolyDslParser(poly, TestCatalogs.Core.Authoring);
        var changes = parser.Parse();
        var empty = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, empty).ApplyAndAnalyze(changes);
        if (!result.Succeeded)
            throw new InvalidOperationException("Domain evolution failed: " + string.Join("; ",
                result.Analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => $"{d.Code}: {d.Message}")));
        return result.Root!;
    }

    private static AnalysisResult AnalyzeDsl(string poly) {
        var parser = new PolyDslParser(poly, TestCatalogs.Core.Authoring);
        var changes = parser.Parse();
        var empty = DomainTestFactory.Create("_", [], []);
        return new DomainEvolution(TestCatalogs.Core, empty).ApplyAndAnalyze(changes).Analysis;
    }

    private static Domain ApplyWithoutAnalysis(string poly) {
        var parser = new PolyDslParser(poly, TestCatalogs.Core.Authoring);
        var changes = parser.Parse();
        var empty = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, empty).Apply(changes);
        if (!result.Succeeded)
            throw new InvalidOperationException("Domain evolution failed: " + result.FailureSummary);
        return result.Root;
    }

    private static IReadOnlyList<Diagnostic> Errors(AnalysisResult analysis) =>
        analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);

    private static CompileResult Document(WorkspaceCompileResult result, string file) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == file);

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}"));

    [Test]
    public async Task Parse_StageSubscription_RoundTripsAndPrints() {
        const string source = """
            domain Test

            Run: entity {
              Id: Text
              Draft: stage {
                PublishDraft: action { transition to Published }
              }
              Published: stage { }
            }

            Tracker: entity {
              draftRecorded: Boolean default(false)
              run: Run optional
              when run Published { assign draftRecorded to true }
            }
            """;
        var domain = ParseDomain(source);
        var tracker = domain.Types.OfType<Entity>().Single(e => e.Name == "Tracker");
        var sub = tracker.Subscriptions.Single();
        await Assert.That(sub.StageNames).IsEquivalentTo(["Published"]);

        var printed = new DomainDslPrinter().Print(domain);
        await Assert.That(printed).Contains("when run Published");
        var reparsed = ParseDomain(printed);
        var reparsedSub = reparsed.Types.OfType<Entity>().Single(e => e.Name == "Tracker").Subscriptions.Single();
        await Assert.That(reparsedSub.StageNames).IsEquivalentTo(["Published"]);
        await Assert.That(Errors(TestCatalogs.Analyze(domain))).IsEmpty();
    }

    [Test]
    public async Task Analyze_ActionNameSubscription_EmitsDMSS015WithStageSuggestion() {
        const string source = """
            domain Test

            Run: entity {
              Id: Text
              Draft: stage {
                PublishDraft: action { transition to Published }
              }
              Published: stage { }
            }

            Tracker: entity {
              draftRecorded: Boolean default(false)
              run: Run optional
              when run PublishDraft { assign draftRecorded to true }
            }
            """;
        var analysis = AnalyzeDsl(source);
        var error = Errors(analysis).Single(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionActionObservableNotSupported);
        await Assert.That(error.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(error.Node is StageSubscription).IsTrue();
        var domain = ApplyWithoutAnalysis(source);
        var tracker = domain.Types.OfType<Entity>().Single(entity => entity.Name == "Tracker");
        await Assert.That(SubscriptionPlanFacts.TryResolveRelationship(domain, tracker, "run", null, out var relation)).IsTrue();
        await Assert.That(SubscriptionPlanFacts.SuggestStage(relation, "PublishDraft")).IsEqualTo("Published");
    }

    [Test]
    public async Task SuggestStage_ActionNameWithDraftSuffix_StripsSuffixForStageSuggestion() {
        const string source = """
            domain Test

            Run: entity {
              Id: Text
              PublishDraft: action { }
            }

            Tracker: entity {
              draftRecorded: Boolean default(false)
              run: Run optional
              when run PublishDraft { assign draftRecorded to true }
            }
            """;
        var domain = ApplyWithoutAnalysis(source);
        var tracker = domain.Types.OfType<Entity>().Single(entity => entity.Name == "Tracker");
        await Assert.That(SubscriptionPlanFacts.TryResolveRelationship(domain, tracker, "run", null, out var relation)).IsTrue();
        await Assert.That(SubscriptionPlanFacts.SuggestStage(relation, "PublishDraft")).IsEqualTo("Publish");
    }

    [Test]
    public async Task Analyze_StageObservable_SameDomain_PublishesStagePlanEntry() {
        const string source = """
            domain Test

            Run: entity key(Id) {
              Id: Text
              Draft: stage {
                PublishDraft: action { transition to Published }
              }
              Published: stage { }
            }

            Tracker: entity {
              draftRecorded: Boolean default(false)
              run: Run optional
              when run Published { assign draftRecorded to true }
            }
            """;
        var domain = ParseDomain(source);
        var analysis = TestCatalogs.Analyze(domain);
        await Assert.That(Errors(analysis)).IsEmpty().Because(string.Join("; ", Errors(analysis).Select(d => d.Message)));

        var plan = analysis.GetMetadata<DomainSubscriptionPlanMetadata>(domain);
        await Assert.That(plan).IsNotNull();
        var entry = plan!.Entries.Single();
        await Assert.That(entry.ObservableKind).IsEqualTo(SubscriptionObservableKind.Stage);
        await Assert.That(entry.ObservableName).IsEqualTo("Published");
        await Assert.That(entry.ProducerEntityName).IsEqualTo("Run");
        await Assert.That(entry.ProducerKeyPropertyName).IsEqualTo("Id");
        await Assert.That(entry.ReceiverKeyPropertyName).IsNull();
        await Assert.That(entry.ReceiverRelationshipRequired).IsFalse();
        await Assert.That(entry.FiresOnCreate).IsFalse();
        await Assert.That(entry.IsStateless).IsFalse();
        await Assert.That(entry.CommitGroup).IsEqualTo("inline:Test.Run.Published");
        await Assert.That(entry.IsBoundary).IsFalse();
        await Assert.That(entry.SpanningInvariantConflict).IsFalse();
        await Assert.That(entry.CycleTerminationProven).IsTrue();
        await Assert.That(entry.RequiresCycleBackstop).IsFalse();

        var dispatch = analysis.GetMetadata<SubscriptionDispatchPlanMetadata>(
            domain.Types.OfType<Entity>().Single(e => e.Name == "Tracker"));
        var dispatchEntry = dispatch!.ByRelationshipName["run"].Single();
        await Assert.That(dispatchEntry.StageNames).Contains("Published");
        await Assert.That(dispatchEntry.Observables.Single().Kind).IsEqualTo(SubscriptionObservableKind.Stage);
    }

    [Test]
    public async Task Analyze_StageNameCollidingWithAction_ResolvesStage() {
        var domain = ParseDomain("""
            domain Test
            Target: entity {
              Done: stage { Done: action { } }
            }
            Watcher: entity {
              target: Target optional
              when target Done { }
            }
            """);
        var analysis = TestCatalogs.Analyze(domain);
        await Assert.That(Errors(analysis)).IsEmpty().Because(string.Join("; ", Errors(analysis).Select(d => d.Message)));
        var entry = analysis.GetMetadata<DomainSubscriptionPlanMetadata>(domain)!.Entries.Single();
        await Assert.That(entry.ObservableKind).IsEqualTo(SubscriptionObservableKind.Stage);
        await Assert.That(entry.ObservableName).IsEqualTo("Done");
    }

    [Test]
    public async Task Analyze_MissingObservable_RefusedWithClearCode() {
        var diags = AnalyzeDsl("""
            domain Test
            Target: entity {
              Ping: action { }
              Done: stage { }
            }
            Watcher: entity {
              target: Target optional
              when target Ghost { }
            }
            """).Diagnostics;
        await Assert.That(diags.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionObservableNotFound
            && d.Severity == DiagnosticSeverity.Error)).IsTrue();
    }

    [Test]
    public async Task Analyze_ObservableOnWrongEntity_RefusedWithClearCode() {
        var diags = AnalyzeDsl("""
            domain Test
            Target: entity {
              Ping: action { }
              Done: stage { }
            }
            Other: entity {
              Elsewhere: stage { }
            }
            Watcher: entity {
              target: Target optional
              when target Elsewhere { }
            }
            """).Diagnostics;
        await Assert.That(diags.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionObservableWrongEntity
            && d.Message.Contains("Other"))).IsTrue();
    }

    [Test]
    public async Task Analyze_DuplicateIdenticalEffects_Refused_DifferentEffectsWarnOnly() {
        var identicalDiags = AnalyzeDsl("""
            domain Test
            Target: entity { Done: stage { } }
            Watcher: entity {
              Note: Text optional
              target: Target optional
              when target Done { assign Note to "same" }
              when target Done { assign Note to "same" }
            }
            """).Diagnostics;
        await Assert.That(identicalDiags.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionDuplicateObservable
            && d.Severity == DiagnosticSeverity.Error)).IsTrue();

        var differentDiags = AnalyzeDsl("""
            domain Test
            Target: entity { Done: stage { } }
            Watcher: entity {
              Note: Text optional
              target: Target optional
              when target Done { assign Note to "a" }
              when target Done { assign Note to "b" }
            }
            """).Diagnostics;
        await Assert.That(differentDiags.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionDuplicateObservable)).IsFalse();
        await Assert.That(differentDiags.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionDuplicateHandler)).IsTrue();
    }

    [Test]
    public async Task Analyze_CarriedFields_AreDeterministicOrdinalOrder() {
        const string source = """
            domain Test
            Target: entity {
              Zeta: Text
              Alpha: Text
              Done: stage { }
            }
            Watcher: entity {
              copied: Text default("")
              target: Target optional
              when target Done as p {
                assign copied to p Zeta
                if (p Alpha == "x") { assign copied to p Zeta }
              }
            }
            """;
        var domain = ParseDomain(source);
        var analysis = TestCatalogs.Analyze(domain);
        await Assert.That(Errors(analysis)).IsEmpty().Because(string.Join("; ", Errors(analysis).Select(d => d.Message)));
        var entry = analysis.GetMetadata<DomainSubscriptionPlanMetadata>(domain)!.Entries.Single();
        await Assert.That(entry.CarriedFields).IsEquivalentTo(["Alpha", "Zeta"]);
        await Assert.That(entry.CarriedFields.SequenceEqual(["Alpha", "Zeta"])).IsTrue();
    }

    [Test]
    public async Task Analyze_FiresOnCreate_TrueOnlyForInitialStageObservable() {
        var domain = ParseDomain("""
            domain Test
            Target: entity initial(Ready) {
              Draft: stage { }
              Ready: stage { Done: action { } }
              Later: stage { }
            }
            Watcher: entity {
              Note: Text optional
              target: Target optional
              when target Ready { assign Note to "ready" }
              when target Later { assign Note to "later" }
            }
            """);
        var analysis = TestCatalogs.Analyze(domain);
        await Assert.That(Errors(analysis)).IsEmpty().Because(string.Join("; ", Errors(analysis).Select(d => d.Message)));
        var entries = analysis.GetMetadata<DomainSubscriptionPlanMetadata>(domain)!.Entries;
        await Assert.That(entries.Single(e => e.ObservableName == "Ready").FiresOnCreate).IsTrue();
        await Assert.That(entries.Single(e => e.ObservableName == "Later").ObservableKind)
            .IsEqualTo(SubscriptionObservableKind.Stage);
        await Assert.That(entries.Single(e => e.ObservableName == "Later").FiresOnCreate).IsFalse();
    }

    private const string Producer = """
        domain Authoring

        Proposal: public entity key(Id) {
          Id: Text
          Title: Text
          Draft: stage {
            Publish: public action { transition to Published }
          }
          Published: stage { }
        }
        """;

    [Test]
    public async Task Analyze_CrossDomainStageObservable_ResolvesSurfaceAndKey() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              run: Proposal optional
              titleCopy: Text default("")
              when run Published as p { assign titleCopy to p Title }
            }
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
        var domain = document.Domain!;
        var plan = document.Analysis!.GetMetadata<DomainSubscriptionPlanMetadata>(domain);
        await Assert.That(plan).IsNotNull();
        var stage = plan!.Entries.Single(e => e.ObservableKind == SubscriptionObservableKind.Stage);
        await Assert.That(stage.ObservableName).IsEqualTo("Published");
        await Assert.That(stage.ProducerDomainName).IsEqualTo("Authoring");
        await Assert.That(stage.ProducerContractName).IsEqualTo("Authoring");
        await Assert.That(stage.ProducerEntityName).IsEqualTo("Proposal");
        await Assert.That(stage.ProducerKeyPropertyName).IsEqualTo("Id");
        await Assert.That(stage.ReceiverKeyPropertyName).IsEqualTo("runId");
        await Assert.That(stage.ReceiverRelationshipRequired).IsFalse();
        await Assert.That(stage.CommitGroup).IsEqualTo("inline:Authoring.Proposal.Published");
        await Assert.That(stage.FiresOnCreate).IsFalse();
        await Assert.That(stage.PeerBinding).IsEqualTo("p");
        await Assert.That(stage.CarriedFields).IsEquivalentTo(["Title"]);

        var contract = domain.ImportedContracts.Single(c => c.Name == "Authoring");
        var surface = contract.EntitySurfaces.Single(s => s.Entity == "Proposal");
        await Assert.That(surface.Stages).IsEquivalentTo(["Draft", "Published"]);
        await Assert.That(surface.InitialStage).IsEqualTo("Draft");
    }

    [Test]
    public async Task Analyze_CrossDomainActionObservable_RefusedWithStageSuggestion() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              run: Proposal optional
              draftRecorded: Boolean default(false)
              when run Publish { assign draftRecorded to true }
            }
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var error = document.Diagnostics.Single(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionActionObservableNotSupported);
        await Assert.That(error.IsError).IsTrue();
        await Assert.That(error.Message).Contains("Publish");
        await Assert.That(error.Message).Contains("Proposal");
        await Assert.That(error.Message).Contains("Published");
        await Assert.That(error.Message).Contains("stage entry");
    }

    [Test]
    public async Task Analyze_CrossDomainRequiredReceiverKey_ReportsRequiredDerivedKey() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              run: Proposal
              draftRecorded: Boolean default(false)
              when run Published { assign draftRecorded to true }
            }
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
        var entry = document.Analysis!.GetMetadata<DomainSubscriptionPlanMetadata>(document.Domain!)!.Entries.Single();
        await Assert.That(entry.ReceiverKeyPropertyName).IsEqualTo("runId");
        await Assert.That(entry.ReceiverRelationshipRequired).IsTrue();
    }

    [Test]
    public async Task Analyze_CrossDomainPeerDotFieldRead_ResolvesPublicField() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              run: Proposal optional
              titleCopy: Text default("")
              when run Published as p { assign titleCopy to p.Title }
            }
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
        var entry = document.Analysis!.GetMetadata<DomainSubscriptionPlanMetadata>(document.Domain!)!.Entries.Single();
        await Assert.That(entry.CarriedFields).IsEquivalentTo(["Title"]);
    }

    [Test]
    public async Task Analyze_CrossDomainWrongEntityAndMissingObservable_Refused() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              run: Proposal optional
              when run Missing { }
            }
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionObservableNotFound && d.IsError)).IsTrue();
    }

    [Test]
    public async Task Analyze_CrossDomainStageExportedFingerprintChangesWithStages() {
        var one = Compile(("authoring.poly", Producer), ("consumer.poly", "domain Consumer\nuses authoring\nFeed: entity { Id: Text }\n"));
        var two = Compile(("authoring.poly", Producer.Replace("Published: stage { }", "Published: stage { }\n  Archived: stage { }")),
            ("consumer.poly", "domain Consumer\nuses authoring\nFeed: entity { Id: Text }\n"));
        var oneDomain = one.Documents.Single(d => d.DomainName == "Authoring").Domain!;
        var twoDomain = two.Documents.Single(d => d.DomainName == "Authoring").Domain!;
        var oneContract = new Poly.DomainModeling.ContractFill.InternalDomainProducer().Produce(oneDomain);
        var twoContract = new Poly.DomainModeling.ContractFill.InternalDomainProducer().Produce(twoDomain);
        await Assert.That(oneContract.Fingerprint).IsNotEqualTo(twoContract.Fingerprint);
    }

    [Test]
    public async Task Analyze_TerminatingSubscriptionCycle_MarksTerminationProven() {
        var domain = ParseDomain("""
            domain Test

            A: entity {
              bs: many B
              One: stage { when bs Two { transition to Two } }
              Two: stage { }
            }

            B: entity {
              a: A via bs optional
              One: stage { when a Two { transition to Two } }
              Two: stage { }
            }
            """);
        var analysis = TestCatalogs.Analyze(domain);
        await Assert.That(Errors(analysis)).IsEmpty().Because(string.Join("; ", Errors(analysis).Select(d => d.Message)));
        var entries = analysis.GetMetadata<DomainSubscriptionPlanMetadata>(domain)!.Entries;
        await Assert.That(entries.Count).IsEqualTo(2);
        await Assert.That(entries.All(e => e.CycleTerminationProven)).IsTrue();
        await Assert.That(entries.All(e => !e.RequiresCycleBackstop)).IsTrue();
    }

    [Test]
    public async Task Analyze_ProvablyNonTerminatingCycle_IsRefusedWithPositionedError() {
        var analysis = AnalyzeDsl("""
            domain Test

            A: entity {
              kids: many A via parent
              parent: A optional
              Count: Number default(0)
              One: stage {
                when parent One { transition to One }
              }
              Two: stage { }
            }
            """);
        var error = Errors(analysis).SingleOrDefault(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionNonTerminatingCycle);
        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(error.Node is DomainObject).IsTrue();
        await Assert.That(error.Message).Contains("non-terminating");
    }

    [Test]
    public async Task Analyze_GuardedCycle_IsAllowedWithBackstopRequired() {
        var domain = ParseDomain("""
            domain Test

            A: entity {
              kids: many A via parent
              parent: A optional
              Count: Number default(0)
              One: stage {
                when parent One {
                  if (Count >= 0) {
                    assign Count to Count + 1
                    transition to One
                  }
                }
              }
              Two: stage { }
            }
            """);
        var analysis = TestCatalogs.Analyze(domain);
        await Assert.That(Errors(analysis)).IsEmpty().Because(string.Join("; ", Errors(analysis).Select(d => d.Message)));
        var entry = analysis.GetMetadata<DomainSubscriptionPlanMetadata>(domain)!.Entries.Single();
        await Assert.That(entry.RequiresCycleBackstop).IsTrue();
        await Assert.That(entry.CycleTerminationProven).IsFalse();
    }

    [Test]
    public async Task Analyze_CrossVendorSubscription_IsBoundaryWithReasonAndWarning() {
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlserver
            uses producer

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var result = Compile(("producer.poly", producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
        var entry = document.Analysis!.GetMetadata<DomainSubscriptionPlanMetadata>(document.Domain!)!.Entries.Single();
        await Assert.That(entry.IsBoundary).IsTrue();
        await Assert.That(entry.BoundaryReason).Contains("sqlite").And.Contains("sqlserver").And.Contains("atomically");
        await Assert.That(entry.CommitGroup).StartsWith("boundary:");
        var warning = document.Diagnostics.SingleOrDefault(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionStorageBoundary);
        await Assert.That(warning).IsNotNull();
        await Assert.That(warning!.IsWarning).IsTrue();
    }

    [Test]
    public async Task Analyze_BoundarySubscriptionReadingActor_IsRefused() {
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlserver
            uses producer

            Employee: actor {
              Email: Text key length(1, 64)
            }

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              ClosedBy: Text optional length(1, 64)
              when run Published { assign ClosedBy to actor.Id }
            }
            """;
        var result = Compile(("producer.poly", producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        var refusal = document.Diagnostics.SingleOrDefault(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionBoundaryReadsActor);
        await Assert.That(refusal).IsNotNull().Because(Diagnostics(result));
        await Assert.That(refusal!.IsError).IsTrue();
        await Assert.That(refusal.Line).IsGreaterThan(0);
    }

    [Test]
    public async Task Analyze_BoundarySubscriptionOnEntityWithActorStagePolicy_IsRefused() {
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlserver
            uses producer

            Employee: actor {
              Email: Text key length(1, 64)
            }

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              flag: Boolean default(false)
              Admins: policy { actor has role "admin" }
              Watching: stage require Admins { }
              when run Published { assign flag to true }
            }
            """;
        var result = Compile(("producer.poly", producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Diagnostics.Select(d => d.Code))
            .Contains(DomainModelDiagnosticCodes.SubscriptionBoundaryReadsActor).Because(Diagnostics(result));
    }

    [Test]
    public async Task Analyze_BoundarySubscriptionInvokingActorActionThroughLoopBinder_IsRefused() {
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlserver
            uses producer

            Employee: actor {
              Email: Text key length(1, 64)
            }

            Task: entity key(Id) {
              Id: Text length(1, 64)
              Note: Text optional length(1, 64)
              Ping: action { assign Note to actor.Id }
            }

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              tasks: many Task
              when run Published {
                for t in tasks { invoke t.Ping }
              }
            }
            """;
        var result = Compile(("producer.poly", producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Diagnostics.Select(d => d.Code))
            .Contains(DomainModelDiagnosticCodes.SubscriptionBoundaryReadsActor).Because(Diagnostics(result));
    }
}
