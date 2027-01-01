using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Publishes <see cref="ActionEntryPlanMetadata"/> for every action: the single static entry plan
/// (ordered guards, validation shape, combined invariants, hoisted post-conditions, aggregate-fact
/// candidates and vacuous guard operands) that lowering and hosts read instead of re-walking policies.
/// </summary>
internal sealed class ActionEntryPlanPass : INodeAnalyzer {
    public const string Id = "ActionEntryPlanPass";
    public string PassName => Id;

    public IReadOnlyList<Type> Requires => [
        typeof(DomainCatalogMetadata),
        typeof(DirectRelationshipMetadata),
        typeof(ResolvedTypeReferenceMetadata),
        typeof(PolicyReferenceMetadata),
        typeof(EntityStructureMetadata),
        typeof(GuardComparisonMetadata),
        typeof(ActionInvariantMetadata),
        typeof(ActionPostconditionMetadata),
        typeof(ActionCapabilityMetadata),
        typeof(OwnershipAggregateMetadata),
    ];

    public IReadOnlyList<Type> Produces => [typeof(ActionEntryPlanMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is not Domain domain) {
            this.AnalyzeChildren(context, node);
            return;
        }

        var enums = DomainEnums.ByName(domain);
        var valueTypes = ValueTypeLookup(domain);
        DomainAnalysis.ForEachEntity(domain, entity => {
            foreach (var action in entity.Actions)
                Publish(context, domain, entity, action, enums, valueTypes);
            foreach (var stage in entity.Stages)
                foreach (var action in stage.Actions)
                    Publish(context, domain, entity, action, enums, valueTypes);
        });
    }

    private static void Publish(
        AnalysisContext context, Domain domain, Entity entity, Action action,
        IReadOnlyDictionary<string, EnumType> enums,
        IReadOnlyDictionary<string, Poly.DomainModeling.Ontology.ValueType> valueTypes) {
        var invariants = context.RequireMetadata<ActionInvariantMetadata>(action);
        var capability = context.RequireMetadata<ActionCapabilityMetadata>(action).View;
        var structure = context.RequireMetadata<EntityStructureMetadata>(entity);
        var ownership = context.RequireMetadata<OwnershipAggregateMetadata>(domain);
        var stageName = DomainAnalysis.StageNameOf(entity, action);
        var stageEnumTypeName = structure.HasStages ? structure.StageEnumTypeName : null;
        var outcome = new PlanBuilder(
            context, domain, entity, action, invariants, capability, ownership,
            stageName, stageEnumTypeName, enums, valueTypes).Build();
        context.SetMetadata(action, new ActionEntryPlanMetadata(outcome));
    }

    private static Dictionary<string, Poly.DomainModeling.Ontology.ValueType> ValueTypeLookup(Domain domain) =>
        domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>()
            .Concat(domain.ImportedContracts.SelectMany(contract => contract.Types)
                .OfType<Poly.DomainModeling.Ontology.ValueType>())
            .GroupBy(type => type.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

    private sealed class PlanBuilder(
        INodeMetadataProvider analysis,
        Domain domain,
        Entity entity,
        Action action,
        ActionInvariantMetadata invariants,
        ActionCapabilityView capability,
        OwnershipAggregateMetadata ownership,
        string? stageName,
        string? stageEnumTypeName,
        IReadOnlyDictionary<string, EnumType> enums,
        IReadOnlyDictionary<string, Poly.DomainModeling.Ontology.ValueType> valueTypes) {
        public ActionEntryPlan Build() {
            var requiredReferences = action.Parameters
                .Where(parameter => ActionEntryPlanFacts.NeedsRequiredReferenceEntryGuard(parameter, domain, analysis))
                .ToList();
            var requiredGuards = requiredReferences
                .Select(parameter => ActionEntryPlanFacts.RequiredReferenceGuard(entity, action, parameter))
                .ToList();
            var valuePayloadNodes = HasCyclicValuePayload(valueTypes, action)
                ? []
                : ValuePayloadGuardWriter.ValidationGuards(entity, action, domain, analysis);
            var hasValuePayload = valuePayloadNodes.Count > 0;
            var entryGuards = new List<ActionEntryGuard>();
            if (hasValuePayload)
                entryGuards.Add(ActionEntryPlanFacts.ValuePayloadGuard(entity, action));
            entryGuards.AddRange(requiredGuards);

            var actionParameters = action.Parameters.Select(static parameter => parameter.Name)
                .ToHashSet(StringComparer.Ordinal);
            var actionPolicyGuards = new List<ActionEntryGuard>();
            var satisfiedEntryGuards = new List<ActionEntryGuard>();
            var actionPolicyClientOnly = new List<bool>();
            foreach (var policy in action.Policies) {
                var isClientOnly = ActionEntryPlanFacts.IsClientOnlyArgumentGuard(
                    entity, action, domain, analysis, policy.Expression, actionParameters, enums)
                    && ActionEntryPlanFacts.IsClientOnlyMessage(entity, action, domain, analysis, policy, actionParameters, enums);
                if (policy.IsInlineGuard
                    && ParameterConstraintImplication.IsImpliedByParameters(action, policy.Expression, domain, entity, analysis)) {
                    satisfiedEntryGuards.Add(ActionEntryPlanFacts.PolicyGuard(
                        entity, action, policy, ActionEntryGuardKind.Policy, isClientOnly, analysis));
                    continue;
                }
                actionPolicyClientOnly.Add(isClientOnly);
                actionPolicyGuards.Add(ActionEntryPlanFacts.PolicyGuard(
                    entity, action, policy, ActionEntryGuardKind.Policy, isClientOnly, analysis));
            }
            var leadingClientCount = 0;
            while (leadingClientCount < actionPolicyClientOnly.Count && actionPolicyClientOnly[leadingClientCount])
                leadingClientCount++;
            var hasEntityReferenceParameter = action.Parameters.Any(parameter =>
                ActionEntryPlanFacts.IsEntityReferenceParameter(parameter, domain, analysis));

            var validationWithoutGate = BuildValidation(
                hasStageGate: false, actionPolicyGuards, requiredReferences, valuePayloadNodes,
                leadingClientCount, actionParameters, hasEntityReferenceParameter);
            var validationWithGate = BuildValidation(
                hasStageGate: true, actionPolicyGuards, requiredReferences, valuePayloadNodes,
                leadingClientCount, actionParameters, hasEntityReferenceParameter);

            var postconditions = analysis.GetMetadata<ActionPostconditionMetadata>(action)?.Postconditions ?? [];
            var hoists = postconditions
                .Where(postcondition => postcondition.Hoisted is not null)
                .Select(postcondition => new ActionEntryHoist(postcondition.Require, postcondition.Hoisted!))
                .ToList();

            var stageContexts = new List<ActionEntryStagePlan>();
            foreach (var invariant in invariants.StageContexts) {
                var contextStageName = invariant.StageName;
                var stage = contextStageName is null
                    ? null
                    : entity.Stages.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, contextStageName, StringComparison.Ordinal));
                var hasStageGate = stageName is not null && stageEnumTypeName is not null;
                var stagePolicyGuards = new List<ActionEntryGuard>();
                if (stage is not null) {
                    foreach (var policy in stage.Policies) {
                        if (ActionEntryPlanFacts.IsStagePolicySuppressed(action, policy, entry: true))
                            continue;
                        stagePolicyGuards.Add(ActionEntryPlanFacts.PolicyGuard(
                            entity, action, policy, ActionEntryGuardKind.StagePolicy,
                            ActionEntryPlanFacts.IsClientOnlyArgumentGuard(
                                entity, action, domain, analysis, policy.Expression, actionParameters, enums)
                            && ActionEntryPlanFacts.IsClientOnlyMessage(entity, action, domain, analysis, policy, actionParameters, enums),
                            analysis, stage.Name));
                    }
                }
                var validation = hasStageGate ? validationWithGate : validationWithoutGate;
                var guards = new List<ActionEntryGuard>();
                guards.AddRange(entryGuards);
                guards.AddRange(actionPolicyGuards.Take(validation.LeadingClientPolicyCount)
                    .Select(static guard => guard with { Kind = ActionEntryGuardKind.LeadingClientPolicy }));
                var gateGuard = hasStageGate
                    ? ActionEntryPlanFacts.StageGateGuard(entity, action, stageName!)
                    : null;
                if (gateGuard is not null)
                    guards.Add(gateGuard);
                guards.AddRange(actionPolicyGuards.Skip(validation.LeadingClientPolicyCount));
                guards.AddRange(stagePolicyGuards);
                stageContexts.Add(new ActionEntryStagePlan(
                    contextStageName,
                    hasStageGate,
                    guards,
                    actionPolicyGuards,
                    stagePolicyGuards,
                    invariant.Preconditions,
                    invariant.NarrowedRanges,
                    invariant.MergedConstraints,
                    hoists,
                    validation));
            }
            if (stageContexts.Count == 0) {
                var validation = validationWithoutGate;
                var guards = new List<ActionEntryGuard>();
                guards.AddRange(entryGuards);
                guards.AddRange(actionPolicyGuards.Take(validation.LeadingClientPolicyCount)
                    .Select(static guard => guard with { Kind = ActionEntryGuardKind.LeadingClientPolicy }));
                guards.AddRange(actionPolicyGuards.Skip(validation.LeadingClientPolicyCount));
                stageContexts.Add(new ActionEntryStagePlan(
                    null, false, guards, actionPolicyGuards, [], [], new Dictionary<string, ValueRange?>(),
                    new Dictionary<string, IReadOnlyList<Constraint>>(), hoists, validation));
            }
            var stageGateGuard = stageName is not null && stageEnumTypeName is not null
                ? ActionEntryPlanFacts.StageGateGuard(entity, action, stageName)
                : null;

            var combinedConstraints = new Dictionary<string, IReadOnlyList<Constraint>>(StringComparer.Ordinal);
            foreach (var name in invariants.StageContexts
                         .SelectMany(context => context.MergedConstraints.Keys)
                         .Distinct(StringComparer.Ordinal))
                combinedConstraints[name] = invariants.CombinedConstraints(entity, name);

            var (candidates, vacuous) = ActionAggregateFactPlanner.CandidatesAndVacuous(domain, entity, action, analysis);
            var mutated = ActionAggregateFactPlanner.EffectMutatedRelationships(action.Effects);
            return new ActionEntryPlan(
                entity,
                action,
                stageName,
                IsUniqueDefinition(entity, action),
                AggregateRootName(ownership.Aggregate, entity),
                hasValuePayload,
                entryGuards,
                actionPolicyGuards,
                requiredGuards.Select(guard => guard.ParameterName!).ToList(),
                stageGateGuard,
                stageContexts,
                validationWithoutGate,
                validationWithGate,
                candidates,
                vacuous,
                mutated,
                hoists,
                invariants,
                capability,
                invariants.CombinedRanges(),
                combinedConstraints) {
                SatisfiedEntryGuards = satisfiedEntryGuards,
            };
        }

        private static bool HasCyclicValuePayload(
            IReadOnlyDictionary<string, Poly.DomainModeling.Ontology.ValueType> valueTypes, Action action) {
            var visiting = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);

            bool Walk(string typeName) {
                if (!valueTypes.TryGetValue(typeName, out var valueType))
                    return false;
                if (!visited.Add(typeName))
                    return visiting.Contains(typeName);
                if (!visiting.Add(typeName))
                    return true;
                foreach (var property in valueType.Properties) {
                    if (Walk(property.Type.TypeName))
                        return true;
                }
                visiting.Remove(typeName);
                return false;
            }

            foreach (var parameter in action.Parameters) {
                if (Walk(parameter.Type.TypeName))
                    return true;
            }
            return false;
        }

        private ActionEntryValidationShape BuildValidation(
            bool hasStageGate,
            IReadOnlyList<ActionEntryGuard> actionPolicyGuards,
            IReadOnlyList<Property> requiredReferences,
            IReadOnlyList<Node> valuePayloadNodes,
            int clientOnlyPrefix,
            IReadOnlySet<string> actionParameters,
            bool hasEntityRef) {
            var leadingCount = hasStageGate ? 0 : clientOnlyPrefix;
            var hasEntry = valuePayloadNodes.Count > 0 || requiredReferences.Count > 0;
            var hasClient = leadingCount > 0;
            var separate = hasEntry && hasClient && hasEntityRef;
            var primaryBefore = !(hasEntityRef && hasClient && !hasEntry);
            var parameterNames = new List<string>();
            var hasPrimary = hasEntry || hasClient;
            if (hasPrimary) {
                var referenced = new HashSet<string>(StringComparer.Ordinal);
                foreach (var guard in valuePayloadNodes)
                    CollectNodeParameters(guard, actionParameters, referenced);
                foreach (var parameter in requiredReferences)
                    if (actionParameters.Contains(parameter.Name))
                        referenced.Add(parameter.Name);
                for (var index = 0; index < leadingCount; index++)
                    CollectExpressionParameters(action.Policies[index].Expression, actionParameters, referenced);
                parameterNames.AddRange(action.Parameters
                    .Select(static parameter => parameter.Name)
                    .Where(referenced.Contains));
            }
            return new ActionEntryValidationShape(
                hasEntry, hasClient, leadingCount, hasEntityRef, separate, primaryBefore, parameterNames);
        }

        private static void CollectNodeParameters(
            Node? node, IReadOnlySet<string> actionParameters, HashSet<string> referenced) {
            if (node is null)
                return;
            if (node is Parameter parameter && actionParameters.Contains(parameter.Name))
                referenced.Add(parameter.Name);
            foreach (var child in node.Children) {
                if (child is Node nested)
                    CollectNodeParameters(nested, actionParameters, referenced);
            }
        }

        private static void CollectExpressionParameters(
            DomainExpression expression, IReadOnlySet<string> actionParameters, HashSet<string> referenced) {
            switch (expression) {
                case ParameterAccess { Name: var name } when actionParameters.Contains(name):
                    referenced.Add(name);
                    break;
                case PropertyAccess { Name: var name } when actionParameters.Contains(name):
                    referenced.Add(name);
                    break;
                case MemberAccess access:
                    CollectExpressionParameters(access.Target, actionParameters, referenced);
                    break;
                case FunctionCall call:
                    foreach (var argument in call.Arguments)
                        CollectExpressionParameters(argument, actionParameters, referenced);
                    break;
                case Poly.DomainModeling.Ontology.And and:
                    CollectExpressionParameters(and.Left, actionParameters, referenced);
                    CollectExpressionParameters(and.Right, actionParameters, referenced);
                    break;
                case Poly.DomainModeling.Ontology.Or or:
                    CollectExpressionParameters(or.Left, actionParameters, referenced);
                    CollectExpressionParameters(or.Right, actionParameters, referenced);
                    break;
                case Poly.DomainModeling.Ontology.Not not:
                    CollectExpressionParameters(not.Operand, actionParameters, referenced);
                    break;
                case Comparison comparison:
                    CollectExpressionParameters(comparison.Left, actionParameters, referenced);
                    CollectExpressionParameters(comparison.Right, actionParameters, referenced);
                    break;
            }
        }

        private static bool IsUniqueDefinition(Entity entity, Action action) {
            var count = 0;
            foreach (var candidate in entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))) {
                if (string.Equals(candidate.Name, action.Name, StringComparison.Ordinal))
                    count++;
            }
            return count == 1;
        }

        private static string AggregateRootName(AggregateModel aggregate, Entity entity) {
            var current = aggregate.Entities.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, entity.Name, StringComparison.Ordinal));
            while (current?.AggregateParent is { } parent)
                current = parent;
            return current?.Name ?? entity.Name;
        }
    }
}
