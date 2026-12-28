using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Slice 1 of derived direct-relationship keys: the relationship alone derives its stored key
/// property in analysis metadata and effective properties, without adding it to the authored
/// <see cref="Entity.Properties"/> or the printed model.
/// </summary>
public sealed class DirectRelationshipDerivedKeyTests {
    private const string Producer = """
        domain Authoring

        public value ProposalAcceptedPayload {
          documentId: Text
          revision: Number
        }

        public entity Proposal key(Id) {
          Id: Text unique prefixed("prop_")
          public action Accept (request: ProposalAcceptedPayload) { }
        }

        ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accept
        """;

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);

    private static CompileResult Document(WorkspaceCompileResult result, string file) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == file);

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    [Test]
    public async Task Compile_RelationshipOnly_PublishesDerivedPropertyAtRelationshipPosition() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              label: Text default("")
              Handle: action (request: ProposalAcceptedPayload) {
                assign label to request.documentId
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
        var domain = document.Domain!;
        var entity = domain.Types.OfType<Entity>().Single(candidate => candidate.Name == "Feed");
        await Assert.That(entity.Properties.Any(property => property.Name == "draftId")).IsFalse();

        var relationship = entity.Navigations.Single(navigation => navigation.Name == "draft");
        await Assert.That(DirectRelationshipFacts.IsCrossDomain(domain, relationship)).IsTrue();
        await Assert.That(DirectRelationshipFacts.TryGetDerivedProperty(domain, relationship, document.Analysis, out var derived)).IsTrue();
        await Assert.That(derived.Name).IsEqualTo("draftId");
        await Assert.That(derived.Type.TypeName).IsEqualTo("Text");
        await Assert.That(derived.Constraints.Count).IsEqualTo(1);
        await Assert.That(derived.Constraints.Single()).IsTypeOf<OptionalConstraint>();
        await Assert.That(derived.Location).IsEqualTo(relationship.Location);

        var effective = DirectRelationshipFacts.GetProperties(domain, entity, document.Analysis);
        await Assert.That(effective.Select(property => property.Name).ToList())
            .IsEquivalentTo(["Id", "draftId", "label"]);
        var fallback = DirectRelationshipFacts.GetProperties(domain, entity);
        await Assert.That(fallback.Select(property => property.Name).ToList())
            .IsEquivalentTo(["Id", "draftId", "label"]);
        await Assert.That(DirectRelationshipFacts.TryGetProperty(domain, entity, "draftId", document.Analysis, out var found)).IsTrue();
        await Assert.That(found.Name).IsEqualTo("draftId");
        await Assert.That(DirectRelationshipFacts.TryGetProperty(domain, entity, "missing", document.Analysis, out _)).IsFalse();

        var structure = document.Analysis!.GetStructure(entity)!;
        var slots = structure.CreateSlots;
        await Assert.That(slots.Select(slot => slot.Name).ToList()).IsEquivalentTo(["Id", "draftId", "label"]);
        var derivedSlot = slots.Single(slot => slot.Name == "draftId");
        await Assert.That(derivedSlot.Kind).IsEqualTo(CreateSlotKind.Optional);
        await Assert.That(derivedSlot.Shape).IsEqualTo(CreateSlotShape.Scalar);
        await Assert.That(derivedSlot.Type.TypeName).IsEqualTo("Text");
        await Assert.That(structure.RequiredPropertyNames.Contains("draftId")).IsFalse();
        await Assert.That(structure.EnumPropertyNames?.ContainsKey("draftId") ?? false).IsFalse();
    }

    [Test]
    public async Task Compile_RequiredRelationship_PublishesRequiredDerivedProperty() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal
              label: Text default("")
              Handle: action (request: ProposalAcceptedPayload) {
                assign label to request.documentId
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
        var domain = document.Domain!;
        var entity = domain.Types.OfType<Entity>().Single(candidate => candidate.Name == "Feed");
        var relationship = entity.Navigations.Single(navigation => navigation.Name == "draft");
        await Assert.That(DirectRelationshipFacts.TryGetDerivedProperty(domain, relationship, document.Analysis, out var derived)).IsTrue();
        await Assert.That(derived.Constraints).IsEmpty();

        var structure = document.Analysis!.GetStructure(entity)!;
        var derivedSlot = structure.CreateSlots.Single(slot => slot.Name == "draftId");
        await Assert.That(derivedSlot.Kind).IsEqualTo(CreateSlotKind.Required);
        await Assert.That(structure.RequiredPropertyNames.Contains("draftId")).IsTrue();
    }

    [Test]
    public async Task Analyze_KeyDesignation_CanNameDerivedProperty() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity key(draftId) {
              draft: Proposal
              label: Text default("")
              Handle: action (request: ProposalAcceptedPayload) {
                assign label to request.documentId
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
        var entity = document.Domain!.Types.OfType<Entity>().Single(candidate => candidate.Name == "Feed");
        var structure = document.Analysis!.GetStructure(entity)!;
        await Assert.That(structure.KeyProperties).IsEquivalentTo(["draftId"]);
        await Assert.That(document.Diagnostics.Any(diagnostic => diagnostic.Code == DomainModelDiagnosticCodes.InvalidKeyDesignation)).IsFalse();
    }

    [Test]
    public async Task Analyze_DerivedProperty_RejectsExplicitCompanionProperty() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              draftId: Text default("")
              Handle: action (request: ProposalAcceptedPayload) {
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var line = Array.FindIndex(consumer.Split('\n'),
            candidate => candidate.TrimStart().StartsWith("draftId:", StringComparison.Ordinal)) + 1;
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError
            && candidate.Line == line);
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Message.Contains("draftId")).IsTrue();
    }

    [Test]
    public async Task Analyze_PolicyAndEffects_ResolveDerivedProperty() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              draft: Proposal
              label: Text default("")
              HasKey: policy { draftId != "" }
              Handle: action (request: ProposalAcceptedPayload) require draftId != "blocked" {
                assign label to draftId
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
        var entity = document.Domain!.Types.OfType<Entity>().Single(candidate => candidate.Name == "Feed");
        var binding = document.Domain!.ContractBindings.Single(candidate => candidate.Name == "Observe");
        var action = entity.Actions.Single(candidate => candidate.Name == "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(document.Domain!, binding, entity, action, document.Analysis);
        await Assert.That(plan.RelationshipError).IsNull();
        await Assert.That(plan.Relationship!.ConsumerPropertyName).IsEqualTo("draftId");
        await Assert.That(plan.Relationship.TypeName).IsEqualTo("Text");
    }

    [Test]
    public async Task Compile_ProducerKeyLength_IsMirroredOnDerivedPropertyAndContractSchema() {
        const string producer = """
            domain Authoring

            public entity Proposal key(Id) {
              Id: Text unique length(1, 64) prefixed("prop_")
            }
            """;
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              draft: Proposal optional
            }
            """;
        var result = Compile(("authoring.poly", producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsTrue().Because(Diagnostics(result));
        var domain = document.Domain!;

        var keyField = domain.ImportedContracts.Single()
            .EntityKeys.Single().KeyFields.Single();
        await Assert.That(keyField.MinLength).IsEqualTo(1);
        await Assert.That(keyField.MaxLength).IsEqualTo(64);

        var entity = domain.Types.OfType<Entity>().Single(candidate => candidate.Name == "Feed");
        var relationship = entity.Navigations.Single(navigation => navigation.Name == "draft");
        await Assert.That(DirectRelationshipFacts.TryGetDerivedProperty(domain, relationship, document.Analysis, out var derived)).IsTrue();
        var length = derived.Constraints.OfType<LengthConstraint>().Single();
        await Assert.That(length.MinLength).IsEqualTo(1);
        await Assert.That(length.MaxLength).IsEqualTo(64);
        await Assert.That(derived.Constraints.Count).IsEqualTo(2);
        await Assert.That(derived.Constraints.OfType<OptionalConstraint>().Count()).IsEqualTo(1);
        await Assert.That(derived.Location).IsEqualTo(relationship.Location);

        var fallback = DirectRelationshipFacts.GetProperties(domain, entity)
            .Single(property => property.Name == "draftId");
        var fallbackLength = fallback.Constraints.OfType<LengthConstraint>().Single();
        await Assert.That(fallbackLength.MinLength).IsEqualTo(1);
        await Assert.That(fallbackLength.MaxLength).IsEqualTo(64);
    }

    [Test]
    public async Task SurfaceFingerprint_ChangesWhenProducerKeyLengthChanges() {
        const string bounded = """
            domain Authoring

            public entity Proposal key(Id) {
              Id: Text unique length(1, 64) prefixed("prop_")
            }
            """;
        const string unbounded = """
            domain Authoring

            public entity Proposal key(Id) {
              Id: Text unique prefixed("prop_")
            }
            """;
        var boundedResult = Compile(("authoring.poly", bounded));
        var unboundedResult = Compile(("authoring.poly", unbounded));
        var boundedDocument = Document(boundedResult, "authoring.poly");
        var unboundedDocument = Document(unboundedResult, "authoring.poly");
        await Assert.That(boundedDocument.Succeeded).IsTrue().Because(Diagnostics(boundedResult));
        await Assert.That(unboundedDocument.Succeeded).IsTrue().Because(Diagnostics(unboundedResult));

        var boundedContract = new InternalDomainProducer().Produce(boundedDocument.Domain!);
        var unboundedContract = new InternalDomainProducer().Produce(unboundedDocument.Domain!);

        await Assert.That(boundedContract.Fingerprint).IsNotEqualTo(unboundedContract.Fingerprint);
    }

    [Test]
    public async Task Compile_CollectionCrossDomainNavigation_RemainsDmcon020() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              drafts: many Proposal
              label: Text default("")
              Handle: action (request: ProposalAcceptedPayload) {
                assign label to request.documentId
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var result = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ImportedEntityReadOnlyReference
            && candidate.IsError)).IsTrue();
        var entity = document.Domain?.Types.OfType<Entity>().SingleOrDefault(candidate => candidate.Name == "Feed");
        if (entity is not null)
            await Assert.That(DirectRelationshipFacts.TryGetDerivedProperty(document.Domain!, entity.Navigations.Single(), null, out _)).IsFalse();
    }
}
