using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation.Contracts;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.Tests.DomainModeling.Evolution;

/// <summary>
/// Every change that targets an existing element fails closed and rolls back when the target
/// is absent. Future change types must either supply a missing-target row or be targetless.
/// </summary>
public class DomainChangeFailClosedTests {
    [Test]
    public async Task EveryChangeType_WithMissingTarget_FailsAndRollsBack() {
        var start = new Domain("Test", []);
        var rows = MissingTargetChanges();

        var covered = rows.Select(row => row.Change.GetType()).ToHashSet();
        var unclassified = typeof(DomainChange).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && typeof(DomainChange).IsAssignableFrom(type))
            .Where(type => !covered.Contains(type) && !Targetless.Contains(type))
            .Select(type => type.Name)
            .ToList();
        await Assert.That(unclassified).IsEmpty()
            .Because("every targeted DomainChange needs a missing-target row: " + string.Join(", ", unclassified));

        await AssertAllRolledBack(start, rows);
    }

    [Test]
    public async Task EveryChildTargetedChange_WithMissingChildOnExistingParent_FailsAndRollsBack() {
        var start = new Domain("Test", [
            new Entity("Order",
                [new Property("Existing", new DomainTypeReference("Text"), [])],
                [new Poly.DomainModeling.Ontology.Action("Submit", InvocationResult.Void, [], [], [])],
                [new Policy("Guard", DomainExpression.Literal(true))],
                [new Stage("Active", [], [], [], [])]),
        ]);

        await AssertAllRolledBack(start, MissingChildTargetChanges());
    }

    private static async Task AssertAllRolledBack(
        Domain start, IReadOnlyList<(string Name, DomainChange Change)> rows) {
        var failures = new List<string>();
        foreach (var (name, change) in rows) {
            var result = new DomainEvolution(TestCatalogs.Core, start).Apply([change]);
            if (result.Succeeded
                || !result.WasRolledBack
                || !ReferenceEquals(result.Root, start)
                || result.MutationErrors.Count == 0)
                failures.Add(name);
        }

        await Assert.That(failures).IsEmpty()
            .Because("succeeded without failing closed: " + string.Join(", ", failures));
    }

    private static readonly HashSet<Type> Targetless = [
        typeof(AddEntityChange),
        typeof(AddViewChange),
        typeof(AddHubChange),
        typeof(AddPortChange),
        typeof(AddSeedChange),
        typeof(AddMessageCatalogChange),
        typeof(AddValueTypeChange),
        typeof(AddPrimitiveTypeChange),
        typeof(SetDomainNameChange),
        typeof(AddDomainLibraryChange),
        typeof(AddEnumTypeChange),
        typeof(AddNamedConstrainedTypeChange),
        typeof(AddFunctionChange),
        typeof(AddImportedContractChange),
    ];

    private static IReadOnlyList<(string Name, DomainChange Change)> MissingChildTargetChanges() {
        const string missing = "Missing";
        var type = new DomainTypeReference("Missing");
        var policy = new Policy("P", DomainExpression.Literal(true));
        var effect = new StageTransitionEffect(new StageReference("Missing"));
        var constraint = new RequiredConstraint();

        return [
            ("RemovePropertyFromEntityChange", new RemovePropertyFromEntityChange("Order", missing)),
            ("RemoveStageChange", new RemoveStageChange("Order", missing)),
            ("RemoveActionChange", new RemoveActionChange("Order", missing)),
            ("RemovePolicyFromEntityChange", new RemovePolicyFromEntityChange("Order", missing)),
            ("AddActionToStageChange", new AddActionToStageChange("Order", "MissingStage", "Submit")),
            ("AddPolicyToStageChange", new AddPolicyToStageChange("Order", "MissingStage", policy)),
            ("RemovePolicyFromStageChange", new RemovePolicyFromStageChange("Order", "MissingStage", "Guard")),
            ("AddOnEntryEffectToStageChange", new AddOnEntryEffectToStageChange("Order", "MissingStage", effect)),
            ("ChangePropertyTypeChange", new ChangePropertyTypeChange("Order", "MissingProperty", type)),
            ("AddConstraintToPropertyChange",
                new AddConstraintToPropertyChange("Order", "MissingProperty", constraint)),
        ];
    }

    private static IReadOnlyList<(string Name, DomainChange Change)> MissingTargetChanges() {
        const string missing = "Missing";
        var type = new DomainTypeReference("Missing");
        var property = new Property("X", type, []);
        var policy = new Policy("P", DomainExpression.Literal(true));
        var effect = new StageTransitionEffect(new StageReference("Missing"));
        var constraint = new RequiredConstraint();
        var facet = new Annotation("column", new Dictionary<string, AnnotationValue> {
            ["0"] = new AnnotationString("x"),
        });
        var subscription = new StageSubscription("Missing", ["Missing"], StageSubscriptionQuantifier.Each, []);
        var endpoint = new ContractEndpoint(
            "Missing", ContractEndpointKind.Operation, ContractEndpointDirection.Inbound, type);
        var valueType = new Poly.DomainModeling.Ontology.ValueType("Missing", [], []);

        return [
            ("RemoveViewChange", new RemoveViewChange(missing)),
            ("RemoveHubChange", new RemoveHubChange(missing)),
            ("RemovePortChange", new RemovePortChange(missing)),
            ("RemoveSeedChange", new RemoveSeedChange(missing)),
            ("SetEntityKeyChange", new SetEntityKeyChange(missing, ["X"])),
            ("SetEntityInitialStageChange", new SetEntityInitialStageChange(missing, "Missing")),
            ("SetEntityActorChange", new SetEntityActorChange(missing, new ActorMetadata("Email", []))),
            ("RemoveEntityChange", new RemoveEntityChange(missing)),
            ("AddPropertyToEntityChange", new AddPropertyToEntityChange(missing, property)),
            ("RemovePropertyFromEntityChange", new RemovePropertyFromEntityChange(missing, "Missing")),
            ("AddStageChange", new AddStageChange(missing, "Missing")),
            ("RemoveStageChange", new RemoveStageChange(missing, "Missing")),
            ("AddActionChange", new AddActionChange(missing, "Missing")),
            ("RemoveActionChange", new RemoveActionChange(missing, "Missing")),
            ("AddEffectToActionChange", new AddEffectToActionChange(missing, "Missing", effect)),
            ("AddPolicyToEntityChange", new AddPolicyToEntityChange(missing, policy)),
            ("AddPolicyToStageChange", new AddPolicyToStageChange(missing, "Missing", policy)),
            ("AddPolicyToActionChange", new AddPolicyToActionChange(missing, "Missing", policy)),
            ("RemovePolicyFromEntityChange", new RemovePolicyFromEntityChange(missing, "Missing")),
            ("RemovePolicyFromStageChange", new RemovePolicyFromStageChange(missing, "Missing", "Missing")),
            ("RemovePolicyFromActionChange", new RemovePolicyFromActionChange(missing, "Missing", "Missing")),
            ("AddParameterToActionChange", new AddParameterToActionChange(missing, "Missing", property)),
            ("AddOnEntryEffectToStageChange", new AddOnEntryEffectToStageChange(missing, "Missing", effect)),
            ("AddOnExitEffectToStageChange", new AddOnExitEffectToStageChange(missing, "Missing", effect)),
            ("AddRelationshipChange", new AddRelationshipChange(
                missing, type, type, RelationshipCardinality.ManyToMany, [])),
            ("RemoveRelationshipChange", new RemoveRelationshipChange(missing, "Missing")),
            ("RemoveParameterFromActionChange", new RemoveParameterFromActionChange(missing, "Missing", "Missing")),
            ("RemoveEffectFromActionChange", new RemoveEffectFromActionChange(missing, "Missing", effect)),
            ("RemoveOnEntryEffectFromStageChange",
                new RemoveOnEntryEffectFromStageChange(missing, "Missing", effect)),
            ("RemoveOnExitEffectFromStageChange",
                new RemoveOnExitEffectFromStageChange(missing, "Missing", effect)),
            ("SetActionResultChange", new SetActionResultChange(missing, "Missing", InvocationResult.Void)),
            ("SetActionRouteChange", new SetActionRouteChange(missing, "Missing", new ActionRoute("PUT", "/x"))),
            ("RemoveValueTypeChange", new RemoveValueTypeChange(missing)),
            ("RemovePrimitiveTypeChange", new RemovePrimitiveTypeChange(missing)),
            ("AddActionToStageChange", new AddActionToStageChange(missing, "Missing", "Missing")),
            ("RemoveActionFromStageChange", new RemoveActionFromStageChange(missing, "Missing", "Missing")),
            ("AddPropertyToRelationshipChange", new AddPropertyToRelationshipChange(missing, "Missing", property)),
            ("RemovePropertyFromRelationshipChange",
                new RemovePropertyFromRelationshipChange(missing, "Missing", "Missing")),
            ("AddConstraintToPropertyChange", new AddConstraintToPropertyChange(missing, "Missing", constraint)),
            ("RemoveConstraintFromPropertyChange",
                new RemoveConstraintFromPropertyChange(missing, "Missing", constraint)),
            ("AddConstraintToDomainTypeChange", new AddConstraintToDomainTypeChange(missing, constraint)),
            ("RemoveConstraintFromDomainTypeChange", new RemoveConstraintFromDomainTypeChange(missing, constraint)),
            ("AddFacetToPropertyChange", new AddFacetToPropertyChange(missing, "Missing", facet)),
            ("AddFacetToDomainTypeChange", new AddFacetToDomainTypeChange(missing, facet)),
            ("ChangePropertyTypeChange", new ChangePropertyTypeChange(missing, "Missing", type)),
            ("SetRelationshipShapeChange", new SetRelationshipShapeChange(missing, "Missing")),
            ("SetPrimitiveSemanticsChange", new SetPrimitiveSemanticsChange(missing, PrimitiveSemantics.Number)),
            ("AddStageToRelationshipChange", new AddStageToRelationshipChange(
                missing, "Missing", new Stage("Missing", [], [], [], []))),
            ("RemoveStageFromRelationshipChange", new RemoveStageFromRelationshipChange(missing, "Missing", "Missing")),
            ("AddPolicyToRelationshipChange", new AddPolicyToRelationshipChange(missing, "Missing", policy)),
            ("RemovePolicyFromRelationshipChange",
                new RemovePolicyFromRelationshipChange(missing, "Missing", "Missing")),
            ("RemoveImportedContractChange", new RemoveImportedContractChange(missing)),
            ("AddContractEndpointChange", new AddContractEndpointChange(missing, endpoint)),
            ("AddContractValueTypeChange", new AddContractValueTypeChange(missing, valueType)),
            ("RemoveContractEndpointChange", new RemoveContractEndpointChange(missing, "Missing")),
            ("AddStageSubscriptionChange", new AddStageSubscriptionChange(missing, "Missing", subscription)),
            ("RemoveStageSubscriptionChange", new RemoveStageSubscriptionChange(missing, "Missing", subscription)),
            ("AddEntitySubscriptionChange", new AddEntitySubscriptionChange(missing, subscription)),
            ("SetEntityMemberOrderChange", new SetEntityMemberOrderChange(missing, [])),
        ];
    }
}
