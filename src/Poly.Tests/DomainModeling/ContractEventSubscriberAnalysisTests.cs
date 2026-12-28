using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Tests.DomainModeling;

/// <summary>
/// Shared contract-event subscriber analysis: used payload fields, declared equality receiver
/// filters, receiver scope, enum/type shapes, field maps, and fail-closed contract resolution.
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
              label: Text default("")
              revision: Number default(0)
              priority: Priority
              note: Text default("")
              Handle: action (request: ProposalAcceptedPayload) require request.revision > 0 {
                assign label to request.documentId
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request broadcast
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.ContractName).IsEqualTo("Authoring");
        await Assert.That(plan.ProducerDomainName).IsEqualTo("Authoring");
        await Assert.That(plan.EventName).IsEqualTo("ProposalAccepted");
        await Assert.That(plan.PayloadTypeName).IsEqualTo("ProposalAcceptedPayload");
        await Assert.That(plan.PayloadParameterName).IsEqualTo("request");
        await Assert.That(plan.IsStateless).IsFalse();
        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Broadcast);
        await Assert.That(binding.Broadcast).IsTrue();
        await Assert.That(plan.ReceiverFilters).IsEmpty();
        await Assert.That(plan.UsedFields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId", "revision"]);
        await Assert.That(plan.Fields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId", "revision"]);
        // Declaration order (documentId before revision), never discovery or alphabetical order.
        await Assert.That(plan.UsedFields[0].DomainName).IsEqualTo("documentId");
        await Assert.That(plan.UsedFields[1].DomainName).IsEqualTo("revision");
    }

    [Test]
    public async Task Analyze_SimpleDeclaredEquality_IsReceiverFilter() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              revision: Number default(0)
              Handle: action (request: ProposalAcceptedPayload) require request.documentId == slot {
                assign revision to 7
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.IsStateless).IsFalse();
        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Filtered);
        await Assert.That(plan.ReceiverFilters.Count).IsEqualTo(1);
        await Assert.That(plan.ReceiverFilters[0].EntityPropertyName).IsEqualTo("slot");
        await Assert.That(plan.ReceiverFilters[0].PayloadMemberName).IsEqualTo("documentId");
        await Assert.That(plan.Fields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId"]);
        await Assert.That(plan.UsedFields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId"]);
    }

    [Test]
    public async Task Analyze_NoExplicitComparison_IsUnidentifiedInsteadOfInferringAReceiver() {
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

            Observe: bind Authoring ProposalAccepted to Mark request broadcast
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Mark");
        var undeclared = binding with { Broadcast = false };
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, undeclared, entity, action);

        await Assert.That(plan.IsStateless).IsFalse();
        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Unidentified);
        await Assert.That(plan.ReceiverFilters).IsEmpty();
        await Assert.That(plan.UsedFields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["revision"]);
    }

    [Test]
    public async Task Analyze_ExplicitWhereBinding_AddsFilterAndCarriesFilterFieldInDto() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              revision: Number default(0)
              Handle: action (request: ProposalAcceptedPayload) {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request where slot == request.documentId
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(binding.ReceiverProperty).IsEqualTo("slot");
        await Assert.That(binding.ReceiverPayloadField).IsEqualTo("documentId");
        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Filtered);
        await Assert.That(plan.ReceiverFilters.Count).IsEqualTo(1);
        await Assert.That(plan.ReceiverFilters[0].EntityPropertyName).IsEqualTo("slot");
        await Assert.That(plan.ReceiverFilters[0].PayloadMemberName).IsEqualTo("documentId");
        // The action never reads documentId, but the explicit receiver filter still carries it in the DTO.
        await Assert.That(plan.UsedFields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["revision"]);
        await Assert.That(plan.Fields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId", "revision"]);
    }

    [Test]
    public async Task Analyze_ExplicitWhereBinding_CombinesWithInlineRequireFilters() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              revision: Number default(0)
              priority: Priority
              Handle: action (request: ProposalAcceptedPayload)
                require request.priority == priority
              {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request where slot == request.documentId
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Filtered);
        await Assert.That(plan.ReceiverFilters.Count).IsEqualTo(2);
        await Assert.That(plan.ReceiverFilters[0].EntityPropertyName).IsEqualTo("slot");
        await Assert.That(plan.ReceiverFilters[0].PayloadMemberName).IsEqualTo("documentId");
        await Assert.That(plan.ReceiverFilters[1].EntityPropertyName).IsEqualTo("priority");
        await Assert.That(plan.ReceiverFilters[1].PayloadMemberName).IsEqualTo("priority");
        await Assert.That(plan.Fields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId", "revision", "priority"]);
    }

    [Test]
    public async Task Analyze_EmptyStatelessHandler_HasStatelessScopeAndNoFields() {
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
        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Stateless);
        await Assert.That(plan.UsedFields).IsEmpty();
        await Assert.That(plan.Fields).IsEmpty();
        await Assert.That(plan.ReceiverFilters).IsEmpty();
    }

    [Test]
    public async Task Analyze_EnumAndPrimitiveFieldShapes_UseContractValueShapeNames() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              label: Text default("")
              Handle: action (request: ProposalAcceptedPayload) {
                assign label to request.documentId
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request broadcast
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);
        // Used fields only: documentId. Read the full declaration through a handler that reads all.
        await Assert.That(plan.Fields.Count).IsEqualTo(1);
        var field = plan.Fields[0];
        await Assert.That(field.MemberName).IsEqualTo("DocumentId");
        await Assert.That(field.DomainName).IsEqualTo("documentId");
        await Assert.That(field.TypeName).IsEqualTo("Text");
        await Assert.That(field.IsEnum).IsFalse();
        await Assert.That(field.SourceMemberName).IsEqualTo("documentId");

        const string allFields = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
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

            Observe: bind Authoring ProposalAccepted to Handle request broadcast
            """;
        var (allDomain, allBinding, allEntity, allAction) = Subscriber(allFields, "Handle");
        var allPlan = ContractEventSubscriberAnalysis.Analyze(allDomain, allBinding, allEntity, allAction);
        await Assert.That(allPlan.Fields.Count).IsEqualTo(4);
        var enumField = allPlan.Fields.Single(candidate => candidate.SourceMemberName == "priority");
        await Assert.That(enumField.MemberName).IsEqualTo("Priority");
        await Assert.That(enumField.DomainName).IsEqualTo("priority");
        await Assert.That(enumField.TypeName).IsEqualTo("Priority");
        await Assert.That(enumField.IsEnum).IsTrue();
        var numberField = allPlan.Fields.Single(candidate => candidate.SourceMemberName == "revision");
        await Assert.That(numberField.MemberName).IsEqualTo("Revision");
        await Assert.That(numberField.TypeName).IsEqualTo("Number");
        await Assert.That(numberField.IsEnum).IsFalse();
        await Assert.That(allPlan.Fields.Select(candidate => candidate.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId", "revision", "priority", "note"]);
    }

    [Test]
    public async Task Analyze_FieldMaps_MapProducerSourceMemberToLocalConsumerMember() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              label: Text default("")
              Handle: action (request: ProposalAcceptedPayload) require request.documentId == Id {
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
        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Filtered);
        await Assert.That(plan.ReceiverFilters.Single().EntityPropertyName).IsEqualTo("Id");
        await Assert.That(plan.ReceiverFilters.Single().PayloadMemberName).IsEqualTo("localDocumentId");
    }

    [Test]
    public async Task Analyze_TopLevelRequireConjunction_EqualityIsReceiverFilter() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              revision: Number default(0)
              Handle: action (request: ProposalAcceptedPayload)
                require (request.documentId == slot and request.revision > 0)
              {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Filtered);
        await Assert.That(plan.ReceiverFilters.Count).IsEqualTo(1);
        await Assert.That(plan.ReceiverFilters[0].EntityPropertyName).IsEqualTo("slot");
        await Assert.That(plan.ReceiverFilters[0].PayloadMemberName).IsEqualTo("documentId");
    }

    [Test]
    public async Task Analyze_IfEffectEquality_DoesNotFilterReceivers() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              revision: Number default(0)
              Handle: action (request: ProposalAcceptedPayload) {
                if (request.documentId == slot) {
                  assign revision to request.revision
                }
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request broadcast
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Broadcast);
        await Assert.That(plan.ReceiverFilters).IsEmpty();
        await Assert.That(plan.UsedFields.Select(field => field.SourceMemberName).ToList())
            .IsEquivalentTo(["documentId", "revision"]);
    }

    [Test]
    public async Task Analyze_OrGuardEquality_DoesNotFilterReceivers() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              revision: Number default(0)
              Handle: action (request: ProposalAcceptedPayload)
                require request.documentId == slot or request.revision > 0
              {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request broadcast
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Broadcast);
        await Assert.That(plan.ReceiverFilters).IsEmpty();
    }

    [Test]
    public async Task Analyze_NotGuardEquality_DoesNotFilterReceivers() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              revision: Number default(0)
              Handle: action (request: ProposalAcceptedPayload)
                require not (request.documentId == slot)
              {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request broadcast
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Broadcast);
        await Assert.That(plan.ReceiverFilters).IsEmpty();
    }

    [Test]
    public async Task Analyze_QuantifierBodyEquality_DoesNotFilterReceivers() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity key(Id) {
              Id: Text
              slot: Text
              items: many Item
              Handle: action (request: ProposalAcceptedPayload)
                require any items where slot == request.documentId
              {
                assign slot to request.documentId
              }
            }

            Item: entity key(Id) {
              Id: Text
              slot: Text
            }

            Observe: bind Authoring ProposalAccepted to Handle request broadcast
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Broadcast);
        await Assert.That(plan.ReceiverFilters).IsEmpty();
    }

    [Test]
    public async Task Analyze_MatchArmEqualityInAssignment_DoesNotFilterReceivers() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              revision: Number default(0)
              Handle: action (request: ProposalAcceptedPayload) {
                assign revision to match { request.documentId == slot -> request.revision, else -> 0 }
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request broadcast
            """;
        var (domain, binding, entity, action) = Subscriber(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, action);

        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Broadcast);
        await Assert.That(plan.ReceiverFilters).IsEmpty();
    }

    [Test]
    public async Task Analyze_StageVariants_KeepOnlyFiltersPresentInEveryVariant() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity key(Id) {
              Id: Text
              slot: Text
              revision: Number default(0)
              priority: Priority
              Open: stage {
                Handle: action (request: ProposalAcceptedPayload)
                  require request.documentId == slot
                {
                  assign revision to request.revision
                }
              }
              Closed: stage {
                Handle: action (request: ProposalAcceptedPayload)
                  require request.documentId == slot
                  require request.priority == priority
                {
                  assign revision to request.revision
                }
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request
            """;
        var (domain, binding, entity, actions) = SubscriberVariants(consumer, "Handle");
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, binding, entity, actions);

        await Assert.That(actions.Count).IsEqualTo(2);
        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Filtered);
        await Assert.That(plan.ReceiverFilters.Count).IsEqualTo(1);
        await Assert.That(plan.ReceiverFilters[0].EntityPropertyName).IsEqualTo("slot");
        await Assert.That(plan.ReceiverFilters[0].PayloadMemberName).IsEqualTo("documentId");
    }

    [Test]
    public async Task Analyze_StageVariants_WithNoSharedFilter_IsUnidentified() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity key(Id) {
              Id: Text
              slot: Text
              revision: Number default(0)
              priority: Priority
              Open: stage {
                Handle: action (request: ProposalAcceptedPayload)
                  require request.documentId == slot
                {
                  assign revision to request.revision
                }
              }
              Closed: stage {
                Handle: action (request: ProposalAcceptedPayload)
                  require request.priority == priority
                {
                  assign revision to request.revision
                }
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request broadcast
            """;
        var (domain, binding, entity, actions) = SubscriberVariants(consumer, "Handle");
        var undeclared = binding with { Broadcast = false };
        var plan = ContractEventSubscriberAnalysis.Analyze(domain, undeclared, entity, actions);

        await Assert.That(actions.Count).IsEqualTo(2);
        await Assert.That(plan.ReceiverScope).IsEqualTo(ContractEventReceiverScope.Unidentified);
        await Assert.That(plan.ReceiverFilters).IsEmpty();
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
    public async Task Compile_UnidentifiedStatefulHandler_FailsWithDmcon026AtBind() {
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
    public async Task Compile_ExplicitWhereInvalidReceiverProperty_FailsWithDmcon027AtBind() {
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

            Observe: bind Authoring ProposalAccepted to Mark request where missingSlot == request.documentId
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError);
        var bindLine = Array.FindIndex(consumer.Split('\n'),
            line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1;
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Line).IsEqualTo(bindLine);
        await Assert.That(diagnostic.Column).IsEqualTo(1);
    }

    [Test]
    public async Task Compile_ExplicitWhereNonScalarReceiverProperty_FailsWithDmcon027() {
        const string consumer = """
            domain Consumer
            uses authoring

            Other: entity {
              Id: Text
            }

            Feed: entity {
              Id: Text
              slot: Other
              revision: Number default(0)
              Mark: action (request: ProposalAcceptedPayload) {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request where slot == request.documentId
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError);
        var bindLine = Array.FindIndex(consumer.Split('\n'),
            line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1;
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Line).IsEqualTo(bindLine);
        await Assert.That(diagnostic.Column).IsEqualTo(1);
    }

    [Test]
    public async Task Compile_ExplicitWhereMissingPayloadField_FailsWithDmcon027() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              revision: Number default(0)
              Mark: action (request: ProposalAcceptedPayload) {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request where slot == request.missingField
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError);
        var bindLine = Array.FindIndex(consumer.Split('\n'),
            line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1;
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Line).IsEqualTo(bindLine);
        await Assert.That(diagnostic.Column).IsEqualTo(1);
    }

    [Test]
    public async Task Compile_ExplicitWhereTypeMismatch_FailsWithDmcon027() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Number
              revision: Number default(0)
              Mark: action (request: ProposalAcceptedPayload) {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request where slot == request.documentId
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError);
        var bindLine = Array.FindIndex(consumer.Split('\n'),
            line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1;
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Line).IsEqualTo(bindLine);
        await Assert.That(diagnostic.Column).IsEqualTo(1);
    }

    [Test]
    public async Task Analyze_ExplicitWhereAndBroadcast_IsDmcon027() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              revision: Number default(0)
              Mark: action (request: ProposalAcceptedPayload) {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Mark request where slot == request.documentId
            """;
        var compiled = Compile(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(compiled, "consumer.poly");
        var domain = document.Domain!;
        var both = domain with {
            ContractBindings = [domain.ContractBindings.Single() with { Broadcast = true }],
        };
        var analysis = document.Session!.Analyze(both);
        var error = analysis.Diagnostics.Single(candidate =>
            candidate.Severity == DiagnosticSeverity.Error
            && candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding);
        await Assert.That(ReferenceEquals(error.Node, both.ContractBindings.Single())).IsTrue();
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

            Observe: bind Authoring ProposalAccepted to OnEvent request broadcast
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
    public async Task Compile_PrimitivePayloadEventBind_ExplicitBroadcast_HasNoErrors() {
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

            Observe: bind C E to Handle request broadcast
            """;
        var result = CompileRaw(("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Diagnostics.Where(candidate => candidate.IsError)).IsEmpty().Because(
            string.Join("; ", document.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        await Assert.That(document.Succeeded).IsTrue();
    }

    [Test]
    public async Task Compile_PrimitivePayloadEventBind_StatefulWithoutReceiver_IsDmcon026NotDmcon001() {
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

    [Test]
    public async Task Compile_PrimitivePayloadEventBind_ExplicitWhere_IsDmcon027NotDmcon001() {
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

            Observe: bind C E to Handle request where label == request.missingField
            """;
        var result = CompileRaw(("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Diagnostics.Any(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractIntegration)).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError);
        var bindLine = Array.FindIndex(consumer.Split('\n'),
            line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1;
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Line).IsEqualTo(bindLine);
        await Assert.That(diagnostic.Column).IsEqualTo(1);
    }

    [Test]
    [Arguments("where slot == request.documentId")]
    [Arguments("broadcast")]
    public async Task Compile_ReceiverClauseOnOperationBind_IsDmcon027AtBind(string clause) {
        var consumer = $$"""
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              Handle: action (request: ProposalAcceptedPayload) {
              }
            }

            Observe: bind Authoring Accept to Handle request {{clause}}
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError);
        var bindLine = Array.FindIndex(consumer.Split('\n'),
            line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1;
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Line).IsEqualTo(bindLine);
        await Assert.That(diagnostic.Column).IsEqualTo(1);
    }

    [Test]
    public async Task Compile_StatelessHandlerWithExplicitWhere_IsDmcon027AtBind() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              Handle: action (request: ProposalAcceptedPayload) {
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request where slot == request.documentId
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError);
        var bindLine = Array.FindIndex(consumer.Split('\n'),
            line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1;
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Line).IsEqualTo(bindLine);
        await Assert.That(diagnostic.Column).IsEqualTo(1);
    }

    [Test]
    public async Task Compile_BroadcastWithInlineReceiverFilter_IsDmcon027AtBind() {
        const string consumer = """
            domain Consumer
            uses authoring

            Feed: entity {
              Id: Text
              slot: Text
              revision: Number default(0)
              Handle: action (request: ProposalAcceptedPayload)
                require request.documentId == slot
              {
                assign revision to request.revision
              }
            }

            Observe: bind Authoring ProposalAccepted to Handle request broadcast
            """;
        var result = CompileRaw(("authoring.poly", Producer), ("consumer.poly", consumer));
        var document = Document(result, "consumer.poly");
        await Assert.That(document.Succeeded).IsFalse();
        var diagnostic = document.Diagnostics.Single(candidate =>
            candidate.Code == DomainModelDiagnosticCodes.ContractEventReceiverBinding
            && candidate.IsError);
        var bindLine = Array.FindIndex(consumer.Split('\n'),
            line => line.StartsWith("Observe: bind", StringComparison.Ordinal)) + 1;
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Line).IsEqualTo(bindLine);
        await Assert.That(diagnostic.Column).IsEqualTo(1);
    }
}