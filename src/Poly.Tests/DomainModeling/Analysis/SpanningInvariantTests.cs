using Poly.AbstractSyntax.Analysis;
using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.Product;

using Action = Poly.DomainModeling.Ontology.Action;
using DomainTestFactory = Poly.DomainModeling.DomainTestFactory;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// A boundary subscription must refuse a spanning invariant: a producer commit-time guarantee
/// that depends on subscriber-written state. Later subscriber action requires are not producer
/// commit-time guarantees and stay allowed.
/// </summary>
public sealed class SpanningInvariantTests {
    private static WorkspaceCompileResult Analyze(params (string File, string Source)[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);

    private static CompileResult Document(WorkspaceCompileResult result, string file) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == file);

    [Test]
    public async Task Classifier_ProducerActionPolicyOnSubscriberState_IsConflict() {
        var consumer = new Entity("Tracker",
            [new Property("flag", new DomainTypeReference("Boolean"), [])], [], [], []);
        var consumerDomain = DomainTestFactory.Create("Consumer", [consumer]);
        var publish = new Action("Publish", InvocationResult.Void, [], [
            new StageTransitionEffect(new StageReference("Published")),
        ], [
            new Policy("Linked", new RelationshipNavigation("tracker", new PropertyAccess("flag"))),
        ]);
        var producerRun = new Entity("Run",
            [new Property("Id", new DomainTypeReference("Text"), [])],
            [],
            [],
            [
                new Stage("Draft", [publish], [], [], []),
                new Stage("Published", [], [], [], []),
            ]) {
            Navigations = [
                new Relationship("tracker", new DomainTypeReference("Run"), new DomainTypeReference("Tracker"),
                    RelationshipCardinality.ManyToOne, []) { IsOptional = true },
            ],
        };
        var producerDomain = DomainTestFactory.Create("Producer",
            [new Entity("Tracker", [new Property("flag", new DomainTypeReference("Boolean"), [])], [], [], []), producerRun]);
        var effects = new Effect[] {
            new AssignEffect(new PropertyAccess("flag"), new Literal(true)),
        };

        var conflicts = SpanningInvariantFacts.FindConflicts(
            consumerDomain, consumer, "Run", null,
            "Published", effects,
            producerDomain, producerRun);

        await Assert.That(conflicts.Count).IsEqualTo(1);
        await Assert.That(conflicts[0].Detail).Contains("spanning invariant").And.Contains("Tracker.flag");
        await Assert.That(conflicts[0].Guarantee).Contains("Run.Publish");
    }

    [Test]
    public async Task Classifier_ProducerStagePolicyOnSubscriberState_IsConflict() {
        var consumer = new Entity("Tracker",
            [new Property("flag", new DomainTypeReference("Boolean"), [])], [], [], []);
        var consumerDomain = DomainTestFactory.Create("Consumer", [consumer]);
        var publish = new Action("Publish", InvocationResult.Void, [], [
            new StageTransitionEffect(new StageReference("Published")),
        ], []);
        var producerRun = new Entity("Run",
            [new Property("Id", new DomainTypeReference("Text"), [])],
            [], [], [
                new Stage("Draft", [publish], [], [], []),
                new Stage("Published", [], [
                    new Policy("Linked", new RelationshipNavigation("tracker", new PropertyAccess("flag"))),
                ], [], []),
            ]) {
            Navigations = [
                new Relationship("tracker", new DomainTypeReference("Run"), new DomainTypeReference("Tracker"),
                    RelationshipCardinality.ManyToOne, []) { IsOptional = true },
            ],
        };
        var producerDomain = DomainTestFactory.Create("Producer",
            [new Entity("Tracker", [new Property("flag", new DomainTypeReference("Boolean"), [])], [], [], []), producerRun]);
        var effects = new Effect[] {
            new AssignEffect(new PropertyAccess("flag"), new Literal(true)),
        };

        var conflicts = SpanningInvariantFacts.FindConflicts(
            consumerDomain, consumer, "Run", null,
            "Published", effects,
            producerDomain, producerRun);

        await Assert.That(conflicts.Count).IsEqualTo(1);
        await Assert.That(conflicts[0].Detail).Contains("spanning invariant").And.Contains("Tracker.flag");
        await Assert.That(conflicts[0].Guarantee).Contains("Run.Published");
    }

    [Test]
    public async Task Classifier_ProducerBarePropertyWithSameName_DoesNotMatchSubscriberState() {
        var consumer = new Entity("Tracker",
            [new Property("flag", new DomainTypeReference("Boolean"), [])], [], [], []);
        var consumerDomain = DomainTestFactory.Create("Consumer", [consumer]);
        var publish = new Action("Publish", InvocationResult.Void, [], [
            new StageTransitionEffect(new StageReference("Published")),
        ], [
            new Policy("OwnFlag", new PropertyAccess("flag")),
        ]);
        var producerRun = new Entity("Run",
            [new Property("flag", new DomainTypeReference("Boolean"), [])],
            [], [], [
                new Stage("Draft", [publish], [], [], []),
                new Stage("Published", [], [], [], []),
            ]);
        var producerDomain = DomainTestFactory.Create("Producer", [producerRun]);
        var effects = new Effect[] {
            new AssignEffect(new PropertyAccess("flag"), new Literal(true)),
        };

        var conflicts = SpanningInvariantFacts.FindConflicts(
            consumerDomain, consumer, "Run", null,
            "Published", effects,
            producerDomain, producerRun);

        await Assert.That(conflicts).IsEmpty();
    }

    [Test]
    public async Task Analyze_BoundarySubscriptionWithProducerPreconditionOnSubscriberState_EmitsConflict() {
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
        var compiled = Analyze(("producer.poly", producer), ("consumer.poly", consumer));
        await Assert.That(Document(compiled, "consumer.poly").Succeeded).IsTrue();
        var unit = Document(compiled, "consumer.poly");
        var domain = unit.Domain!;
        var session = unit.Session!;
        var contract = domain.ImportedContracts.Single();
        var surface = contract.EntitySurfaces.Single(candidate => candidate.Entity == "Run");
        var publish = surface.Actions.Single(action => action.Name == "Publish");
        var precondition = new Policy("Linked",
            new MemberAccess(new PropertyAccess("Tracker"), "flag"));
        var modifiedSurface = surface with {
            Actions = [.. surface.Actions.Select(action =>
                action.Name == "Publish" ? action with { Preconditions = [precondition] } : action)],
        };
        var modifiedContract = contract with {
            EntitySurfaces = [.. contract.EntitySurfaces.Select(candidate =>
                candidate.Entity == "Run" ? modifiedSurface : candidate)],
        };
        var modified = domain with {
            ImportedContracts = [.. domain.ImportedContracts.Select(candidate =>
                ReferenceEquals(candidate, contract) ? modifiedContract : candidate)],
        };

        var analysis = session.Analyze(modified);
        var entry = analysis.GetMetadata<DomainSubscriptionPlanMetadata>(modified)!.Entries.Single();
        await Assert.That(entry.IsBoundary).IsTrue();
        await Assert.That(entry.SpanningInvariantConflict).IsTrue();
        await Assert.That(entry.SpanningInvariantDetail).Contains("spanning invariant").And.Contains("Tracker.flag");

        var error = analysis.Diagnostics.SingleOrDefault(diagnostic =>
            diagnostic.Code == DomainModelDiagnosticCodes.SubscriptionSpanningInvariantConflict);
        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(error.Node is DomainObject).IsTrue();
        await Assert.That(error.Message).Contains("spanning invariant");
    }

    [Test]
    public async Task Analyze_BoundarySubscriptionWithLaterSubscriberActionRequire_IsNotConflict() {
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
              DraftLinked: policy { flag }
              when run Published { assign flag to true }
              ApplyReview: action require DraftLinked { }
            }
            """;
        var result = Analyze(("producer.poly", producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(
            string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var entry = document.Analysis!.GetMetadata<DomainSubscriptionPlanMetadata>(document.Domain!)!.Entries.Single();
        await Assert.That(entry.IsBoundary).IsTrue();
        await Assert.That(entry.SpanningInvariantConflict).IsFalse();
        await Assert.That(entry.SpanningInvariantDetail).IsNull();
        await Assert.That(result.Diagnostics.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SubscriptionSpanningInvariantConflict)).IsFalse();
    }

    [Test]
    public async Task Analyze_BoundarySubscriptionWithUnresolvedRelationshipPrecondition_DoesNotMatchByName() {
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
        var compiled = Analyze(("producer.poly", producer), ("consumer.poly", consumer));
        var document = Document(compiled, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var contract = document.Domain!.ImportedContracts.Single();
        var surface = contract.EntitySurfaces.Single(candidate => candidate.Entity == "Run");
        var precondition = new Policy("Linked",
            new RelationshipNavigation("tracker", new PropertyAccess("flag")));
        var modifiedSurface = surface with {
            Actions = [.. surface.Actions.Select(action =>
                action.Name == "Publish" ? action with { Preconditions = [precondition] } : action)],
        };
        var modifiedContract = contract with {
            EntitySurfaces = [.. contract.EntitySurfaces.Select(candidate =>
                candidate.Entity == "Run" ? modifiedSurface : candidate)],
        };
        var modified = document.Domain with {
            ImportedContracts = [.. document.Domain.ImportedContracts.Select(candidate =>
                ReferenceEquals(candidate, contract) ? modifiedContract : candidate)],
        };

        var analysis = document.Session!.Analyze(modified);
        var entry = analysis.GetMetadata<DomainSubscriptionPlanMetadata>(modified)!.Entries.Single();
        await Assert.That(entry.IsBoundary).IsTrue();
        await Assert.That(entry.SpanningInvariantConflict).IsFalse();
        await Assert.That(analysis.Diagnostics.Any(diagnostic =>
            diagnostic.Code == DomainModelDiagnosticCodes.SubscriptionSpanningInvariantConflict)).IsFalse();
    }

    [Test]
    public async Task Analyze_BoundarySubscription_ProducerOwnRelationshipPolicyWithSamePropertyName_Compiles() {
        const string producer = """
            domain Producer
            uses sqlite

            Owner: internal entity key(Id) {
              Id: Text
              flag: Boolean default(false)
            }

            Run: internal entity key(Id) {
              Id: Text
              owner: Owner optional
              OwnerFlagged: policy { owner flag }
              Draft: stage {
                Publish: internal action require OwnerFlagged { transition to Published }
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
        var compiled = Analyze(("producer.poly", producer), ("consumer.poly", consumer));
        var document = Document(compiled, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var entry = document.Analysis!
            .GetMetadata<DomainSubscriptionPlanMetadata>(document.Domain!)!.Entries.Single();
        await Assert.That(entry.IsBoundary).IsTrue();
        await Assert.That(entry.SpanningInvariantConflict).IsFalse();
        await Assert.That(compiled.Diagnostics.Any(diagnostic =>
            diagnostic.Code == DomainModelDiagnosticCodes.SubscriptionSpanningInvariantConflict)).IsFalse();
    }
}
