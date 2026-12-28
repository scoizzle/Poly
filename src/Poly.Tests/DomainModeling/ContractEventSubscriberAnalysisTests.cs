using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Tests.DomainModeling;

/// <summary>
/// Shared contract-event subscriber analysis under the direct-relationship model: used payload
/// fields, stateless handlers, the single direct relationship and companion key scalar, enum/type
/// shapes, field maps, forwarding, and fail-closed DMCON026/DMCON027 diagnostics.
/// </summary>
public sealed class ContractEventSubscriberAnalysisTests {
    private const string Producer = """
        domain Authoring

        public enum Priority { Low, High }

        public value ProposalAcceptedPayload {
          documentId: Text
          revision: Number
          priority: Priority
          note: Text
        }

        public entity Proposal key(Id) {
          Id: Text unique prefixed("prop_")
          public action Accept (request: ProposalAcceptedPayload) { }
        }

        ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accept
        """;

    private const string DirectRelationship = """
            draft: Proposal optional
            draftId: Text default("")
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

    private static CompileResult Document(WorkspaceCompileResult result, string file) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == file);

    private static Domain DomainOf(WorkspaceCompileResult compiled, string domainName) =>
        compiled.Documents.Single(document => document.DomainName == domainName).Domain
        ?? throw new InvalidOperationException($"Domain '{domainName}' did not compile.");

    private static (Domain Consumer, ContractBinding Binding, Entity Entity, Action Action) Subscriber(
        string consumerSource, string actionName, string bindingName = "Observe") {
        var (domain, binding, entity, actions) = SubscriberVariants(consumerSource, actionName, bindingName);
        return (domain, binding, entity, actions.Single());
    }

    private static (Domain Consumer, ContractBinding Binding, Entity Entity, IReadOnlyList<Action> Actions)
        SubscriberVariants(string consumerSource, string actionName, string bindingName = "Observe") {
        var compiled = Compile(("authoring.poly", Producer), ("consumer.poly", consumerSource));
        var domain = DomainOf(compiled, "Consumer");
        var entity = domain.Types.OfType<Entity>().Single(candidate =>
            candidate.Actions.Any(action => action.Name == actionName)
            || candidate.Stages.Any(stage => stage.Actions.Any(action => action.Name == actionName)));
        var actions = entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .Where(candidate => candidate.Name == actionName)
            .ToList();
        var binding = domain.ContractBindings.Single(candidate => candidate.Name == bindingName);
        return (domain, binding, entity, actions);
    }

    [Test]
    public async Task Analyze_UsedFieldSubset_IsInPayloadDeclarationOrder() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              draftId: Text default("")
              label: Text default("")
              revision: Number default(0)
              priority: Priority
              note: Text default("")
              Handle: action (request: ProposalAcceptedPayload) require request.revision > 0 {
                assign label to request.documentId
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.ContractName).IsEqualTo("Authoring");
        await Assert.That(plan.ProducerDomainName).IsEqualTo("Authoring");
        await Assert.That(plan.EventName).IsEqualTo("ProposalAccepted");
        await Assert.That(plan.PayloadTypeName).IsEqualTo("ProposalAcceptedPayload");
        await Assert.That(plan.PayloadParameterName).IsEqualTo("request");
        await Assert.That(plan.IsStateless).IsFalse();
        await Assert.That(plan.RelationshipError).IsNull();
        await Assert.That(plan.Relationship).IsNotNull();
        await Assert.That(plan.Relationship!.RelationshipName).IsEqualTo("draft");
        await Assert.That(plan.Relationship.ProducerEntityName).IsEqualTo("Proposal");
        await Assert.That(plan.Relationship.ProducerContractName).IsEqualTo("Authoring");
        await Assert.That(plan.Relationship.ProducerKeyName).IsEqualTo("Id");
        await Assert.That(plan.Relationship.ConsumerPropertyName).IsEqualTo("draftId");
        await Assert.That(plan.Relationship.TypeName).IsEqualTo("Text");
        await Assert.That(plan.UsedFields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId", "revision"]);
        await Assert.That(plan.Fields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId", "revision"]);
        await Assert.That(plan.UsedFields[0].DomainName).IsEqualTo("documentId");
        await Assert.That(plan.UsedFields[1].DomainName).IsEqualTo("revision");
    }

    [Test]
    public async Task Analyze_MultipleRowsRead_CarriesEveryUsedFieldInDeclarationOrder() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              draftId: Text default("")
              label: Text default("")
              revision: Number default(0)
              priority: Priority
              note: Text default("")
              Handle: action (request: ProposalAcceptedPayload) {
                assign label to request.documentId
                assign revision to request.revision
                assign priority to request.priority
                assign note to request.note
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.UsedFields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId", "revision", "priority", "note"]);
        await Assert.That(plan.Fields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId", "revision", "priority", "note"]);
    }

    [Test]
    public async Task Analyze_EmptyStatelessHandler_HasNoRelationshipAndNoFields() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              Handle: action (request: ProposalAcceptedPayload) {
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.IsStateless).IsTrue();
        await Assert.That(plan.Relationship).IsNull();
        await Assert.That(plan.RelationshipError).IsNull();
        await Assert.That(plan.UsedFields).IsEmpty();
        await Assert.That(plan.Fields).IsEmpty();
    }

    [Test]
    public async Task Analyze_StatelessHandlerWithDirectRelationship_LeavesRelationshipNull() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              draftId: Text default("")
              Handle: action (request: ProposalAcceptedPayload) require request.revision > 0 {
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.IsStateless).IsTrue();
        await Assert.That(plan.Relationship).IsNull();
        await Assert.That(plan.RelationshipError).IsNull();
        await Assert.That(plan.UsedFields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["revision"]);
    }

    [Test]
    public async Task Analyze_EnumAndPrimitiveFieldShapes_UseContractValueShapeNames() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              draftId: Text default("")
              label: Text default("")
              revision: Number default(0)
              priority: Priority
              note: Text default("")
              Handle: action (request: ProposalAcceptedPayload) {
                assign label to request.documentId
                assign revision to request.revision
                assign priority to request.priority
                assign note to request.note
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        var documentField = plan.Fields.Single(field => field.SourceMemberName == "documentId");
        await Assert.That(documentField.MemberName).IsEqualTo("DocumentId");
        await Assert.That(documentField.DomainName).IsEqualTo("documentId");
        await Assert.That(documentField.TypeName).IsEqualTo("Text");
        await Assert.That(documentField.IsEnum).IsFalse();

        var enumField = plan.Fields.Single(field => field.SourceMemberName == "priority");
        await Assert.That(enumField.MemberName).IsEqualTo("Priority");
        await Assert.That(enumField.DomainName).IsEqualTo("priority");
        await Assert.That(enumField.TypeName).IsEqualTo("Priority");
        await Assert.That(enumField.IsEnum).IsTrue();

        var numberField = plan.Fields.Single(field => field.SourceMemberName == "revision");
        await Assert.That(numberField.MemberName).IsEqualTo("Revision");
        await Assert.That(numberField.TypeName).IsEqualTo("Number");
        await Assert.That(numberField.IsEnum).IsFalse();
    }

    [Test]
    public async Task Analyze_FieldMaps_MapProducerSourceMemberToLocalConsumerMember() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              draftId: Text default("")
              label: Text default("")
              Handle: action (request: ProposalAcceptedPayload) require request.documentId == draftId {
                assign label to request.documentId
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var (compiledDomain, binding, entity, action) = Subscriber(consumer, "Handle");
        var mappedBinding = binding with {
            FieldMaps = [new Poly.Interpretation.Contracts.ContractFieldMap("documentId", "localDocumentId")],
        };
        var mappedDomain = compiledDomain with { ContractBindings = [mappedBinding] };
        var plan = ContractEventSubscriberAnalysis.Analyze(mappedDomain, mappedBinding, entity, action);

        await Assert.That(plan.Fields.Count).IsEqualTo(1);
        var field = plan.Fields[0];
        await Assert.That(field.SourceMemberName).IsEqualTo("documentId");
        await Assert.That(field.DomainName).IsEqualTo("localDocumentId");
        await Assert.That(field.MemberName).IsEqualTo("LocalDocumentId");
        await Assert.That(field.TypeName).IsEqualTo("Text");
        await Assert.That(plan.Relationship).IsNotNull();
    }

    [Test]
    public async Task Analyze_InvokedSameDomainAction_ForwardsPayloadFieldUse() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              draftId: Text default("")
              label: Text default("")
              Handle: action (request: ProposalAcceptedPayload) {
                invoke Apply(value: request.documentId)
              }
              Apply: action (value: Text) {
                assign label to value
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.UsedFields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId"]);
        await Assert.That(plan.Relationship).IsNotNull();
    }

    [Test]
    public async Task Analyze_StageVariants_UnionUsedPayloadFields() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity key(Id) {
              Id: Text
              draft: Proposal optional
              draftId: Text default("")
              label: Text default("")
              revision: Number default(0)
              priority: Priority
              Open: stage {
                Handle: action (request: ProposalAcceptedPayload) {
                  assign label to request.documentId
                }
              }
              Closed: stage {
                Handle: action (request: ProposalAcceptedPayload) {
                  assign revision to request.revision
                  assign priority to request.priority
                }
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var (domain, binding, entity, actions) = SubscriberVariants(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, actions);

        await Assert.That(actions.Count).IsEqualTo(2);
        await Assert.That(plan.IsStateless).IsFalse();
        await Assert.That(plan.Relationship).IsNotNull();
        await Assert.That(plan.Relationship!.ConsumerPropertyName).IsEqualTo("draftId");
        await Assert.That(plan.UsedFields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId", "revision", "priority"]);
    }

    [Test]
    public async Task Analyze_UnresolvedContract_ThrowsInvalidOperationException() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              Handle: action (request: ProposalAcceptedPayload) { }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var missing = binding with { ContractName = "Missing" };
        await Assert.That(() => ContractEventSubscriberAnalysis.Analyze(domain, missing, entity, action))
            .Throws<InvalidOperationException>();
        var missingEndpoint = binding with { EndpointName = "Missing" };
        await Assert.That(() => ContractEventSubscriberAnalysis.Analyze(domain, missingEndpoint, entity, action))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Compile_StatefulHandlerWithoutDirectRelationship_IsDmcon026AtBind() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              revision: Number default(0)
              Mark: action (request: ProposalAcceptedPayload) {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverUnidentified
            && candidate.IsError);
        var bindLine = Array.FindIndex(consumer.Split('\n'),
            line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1;
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Line).IsEqualTo(bindLine);
        await Assert.That(diagnostic.Column).IsEqualTo(1);
        await Assert.That(document.Files).IsEmpty();
        await Assert.That(() => new WorkspaceSimulator(result)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Compile_StatefulHandlerWithInlineEquality_StillNeedsDirectRelationship_Dmcon026() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              revision: Number default(0)
              Mark: action (request: ProposalAcceptedPayload) require request.documentId == slot {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverUnidentified
            && candidate.IsError)).IsTrue();
    }

    [Test]
    public async Task Compile_AmbiguousDirectRelationships_IsDmcon027AtBind() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              draftId: Text default("")
              backup: Proposal optional
              backupId: Text default("")
              revision: Number default(0)
              Mark: action (request: ProposalAcceptedPayload) {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError
            && candidate.Line == Array.FindIndex(consumer.Split('\n'),
                line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1);
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Column).IsEqualTo(1);
    }

    [Test]
    public async Task Compile_MissingCompanionProperty_IsDmcon027OnNavAndBind() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              revision: Number default(0)
              Mark: action (request: ProposalAcceptedPayload) {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var diagnostics = document.Diagnostics.Where(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError).ToList();
        await Assert.That(diagnostics.Count).IsGreaterThanOrEqualTo(2);
        await Assert.That(diagnostics.Any(diagnostic =>
            diagnostic.Line == Array.FindIndex(consumer.Split('\n'),
                line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1)).IsTrue();
        await Assert.That(diagnostics.Any(diagnostic => diagnostic.Message.Contains("draftId"))).IsTrue();
    }

    [Test]
    public async Task Compile_CompanionPropertyTypeMismatch_IsDmcon027() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              draftId: Number default(0)
              revision: Number default(0)
              Mark: action (request: ProposalAcceptedPayload) {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError
            && candidate.Message.Contains("draftId"))).IsTrue();
    }

    [Test]
    public async Task Compile_CompanionPropertyNonScalar_IsDmcon027() {
        const string consumer = """
            domain Consumer
            uses authoring

            Bad: value { X: Text }

            Feed: entity {
              Id: Text
              draft: Proposal optional
              draftId: Bad
              revision: Number default(0)
              Mark: action (request: ProposalAcceptedPayload) {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError
            && candidate.Message.Contains("draftId"))).IsTrue();
    }

    [Test]
    public async Task Compile_ProducerKeyWithMultipleFields_IsDmcon027() {
        const string producer = """
            domain Authoring
            public value ProposalAcceptedPayload { documentId: Text }
            public entity Proposal key(Id, Code) {
              Id: Text
              Code: Text
              public action Accept (request: ProposalAcceptedPayload) { }
            }
            ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accept
            """;
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              draftId: Text default("")
              label: Text default("")
              Mark: action (request: ProposalAcceptedPayload) {
                assign label to request.documentId
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request
            """;
        var result = CompileRaw(("authoring.poly", producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError
            && candidate.Message.Contains("exactly one key field"))).IsTrue();
    }

    [Test]
    public async Task Compile_ProducerNumericKey_IsDmcon027() {
        const string producer = """
            domain Authoring
            public value ProposalAcceptedPayload { documentId: Text }
            public entity Proposal key(Code) {
              Code: Number
              public action Accept (request: ProposalAcceptedPayload) { }
            }
            ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accept
            """;
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: Proposal optional
              draftCode: Number default(0)
              label: Text default("")
              Mark: action (request: ProposalAcceptedPayload) {
                assign label to request.documentId
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request
            """;
        var result = CompileRaw(("authoring.poly", producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError
            && candidate.Message.Contains("Text/String"))).IsTrue();
    }

    [Test]
    public async Task Compile_OwnedCrossDomainNavigation_RemainsDmcon020() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              draft: owned Proposal optional
              draftId: Text default("")
              label: Text default("")
              Mark: action (request: ProposalAcceptedPayload) {
                assign label to request.documentId
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ImportedEntityReadOnlyReference
            && candidate.IsError)).IsTrue();
    }

    [Test]
    public async Task Compile_AmbiguousActionOwners_FailsClosedNamingBothEntities() {
        const string consumer = """
            domain Consumer
            uses authoring

            Alpha: entity {
              Id: Text
              OnEvent: action (request: ProposalAcceptedPayload) {
              }
            }

            Zeta: entity {
              Id: Text
              OnEvent: action (request: ProposalAcceptedPayload) {
              }
            }

            Observe: bind Authoring ProposalAccepted to OnEvent request
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractIntegration
            && candidate.IsError);
        var bindLine = Array.FindIndex(consumer.Split('\n'),
            line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1;
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Line).IsEqualTo(bindLine);
        await Assert.That(diagnostic.Column).IsEqualTo(1);
    }

    [Test]
    public async Task Compile_PrimitivePayloadEventBind_StatelessHandler_HasNoErrors() {
        const string consumer = """
            domain Consumer

            C: contract internal src v1 {
              E: outbound event Text
            }

            Feed: entity key(Id) {
              Id: Text
              Handle: action (request: Text) {
              }
            }

            Observe: bind C E to Handle request
            """;
        var result = CompileRaw(("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Diagnostics.Where(candidate => candidate.IsError)).IsEmpty().Because(
            string.Join("; ", document.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        await Assert.That(document.Succeeded).IsTrue();
    }

    [Test]
    public async Task Compile_PrimitivePayloadEventBind_StatefulWithoutRelationship_IsDmcon026NotDmcon001() {
        const string consumer = """
            domain Consumer

            C: contract internal src v1 {
              E: outbound event Text
            }

            Feed: entity key(Id) {
              Id: Text
              label: Text default("")
              Handle: action (request: Text) {
                assign label to "handled"
              }
            }

            Observe: bind C E to Handle request
            """;
        var result = CompileRaw(("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractIntegration)).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverUnidentified
            && candidate.IsError);
        var bindLine = Array.FindIndex(consumer.Split('\n'),
            line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1;
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Line).IsEqualTo(bindLine);
        await Assert.That(diagnostic.Column).IsEqualTo(1);
    }
}
