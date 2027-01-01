using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Lowering;

/// <summary>The shared argument-validation shape for one action: entry checks, leading client-only
/// guards, and how a handler reaches them around entity-reference resolution.</summary>
public sealed record ActionArgumentValidationPlan(
    bool HasEntryGuards,
    bool HasLeadingClientGuards,
    int LeadingClientPolicyCount,
    bool HasEntityReferenceParameters,
    bool SeparateClientGuards,
    bool PrimaryBeforeReferences,
    bool HasStageGate) {
    /// <summary>True when the action needs the shared generated validation method.</summary>
    public bool HasPrimaryMethod => HasEntryGuards || HasLeadingClientGuards;

    internal static ActionArgumentValidationPlan From(ActionEntryValidationShape shape, bool hasStageGate) =>
        new(
            shape.HasEntryGuards,
            shape.HasLeadingClientGuards,
            shape.LeadingClientPolicyCount,
            shape.HasEntityReferenceParameters,
            shape.SeparateClientGuards,
            shape.PrimaryBeforeReferences,
            hasStageGate);
}

/// <summary>The shared generated argument-validation rule: the guard classification the Product
/// host and the lowered entity action both consume, so the two surfaces cannot drift. The plan is
/// published by <see cref="ActionEntryPlanPass"/>; these APIs are fail-closed adapters over it.</summary>
public static class ActionArgumentValidation {
    /// <summary>The generated validation-method name for <paramref name="actionName"/>.</summary>
    public static string MethodName(string actionName) =>
        ActionEntryPlan.ValidationMethodName(actionName);

    /// <summary>The argument-validation plan for one unique action definition.</summary>
    public static ActionArgumentValidationPlan Plan(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, bool hasStageGate) =>
        DomainModuleLowering.ArgumentValidationPlan(entity, action, domain, analysis, hasStageGate);

    /// <summary>The action parameters the shared validation method actually reads, in declaration order.</summary>
    public static IReadOnlyList<string> ParameterNames(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis,
        ActionArgumentValidationPlan plan) =>
        DomainModuleLowering.ArgumentValidationParameterNames(entity, action, plan, domain, analysis);

    /// <summary>True for a guard expression that reads only action arguments, literals, enums and pure builtins.</summary>
    public static bool IsClientOnlyGuard(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, DomainExpression expression) =>
        DomainModuleLowering.IsClientOnlyArgumentGuard(entity, action, domain, analysis, expression);
}

public sealed partial class DomainModuleLowering {
    internal static ActionArgumentValidationPlan ArgumentValidationPlan(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, bool hasStageGate) =>
        ActionArgumentValidationPlan.From(
            analysis.RequireActionEntryPlan(action).Validation(hasStageGate), hasStageGate);

    internal static IReadOnlyList<string> ArgumentValidationParameterNames(
        Entity entity, Action action, ActionArgumentValidationPlan plan,
        Domain domain, INodeMetadataProvider analysis) =>
        analysis.RequireActionEntryPlan(action).Validation(plan.HasStageGate).ParameterNames;

    internal static IReadOnlyList<MethodDefinitionNode> BuildArgumentValidationMethods(
        Entity entity, Action action, ActionArgumentValidationPlan plan, Node actionResultType,
        Domain domain, INodeMetadataProvider analysis) {
        if (!plan.HasPrimaryMethod)
            return [];
        var parameterNames = ArgumentValidationParameterNames(entity, action, plan, domain, analysis)
            .ToHashSet(StringComparer.Ordinal);
        var parameters = new List<Parameter>();
        foreach (var parameter in action.Parameters) {
            if (!parameterNames.Contains(parameter.Name))
                continue;
            Node type = ActionEntryPlanFacts.IsEntityReferenceParameter(parameter, domain, analysis)
                ? new OptionalTypeReference(TypeReference.To(typeof(object)))
                : MapDomainTypeRef(parameter.Type, domain, analysis);
            parameters.Add(new Parameter(parameter.Name, type));
        }
        if (plan.SeparateClientGuards) {
            parameters.Add(new Parameter("__validateEntry", TypeReference.To(typeof(bool))));
            parameters.Add(new Parameter("__validateClient", TypeReference.To(typeof(bool))));
        }
        var returnType = new OptionalTypeReference(new NamedTypeReference("DomainFailure"));
        var nodes = new List<Node>();
        var locals = new List<Node>();
        var entryGuards = plan.HasEntryGuards ? BuildEntryArgumentGuards(entity, action, domain, analysis) : [];
        if (plan.SeparateClientGuards) {
            nodes.Add(new IfStatement(
                new Variable("__validateEntry"),
                new Block(entryGuards)));
            var clientLocals = new List<Node>();
            var clientGuards = BuildLeadingClientArgumentGuards(
                entity, action, plan.LeadingClientPolicyCount, domain, analysis,
                new NamedTypeReference("DomainFailure"), new LocalNames(), clientLocals);
            nodes.Add(new IfStatement(
                new Variable("__validateClient"),
                new Block(clientGuards, clientLocals)));
        }
        else {
            nodes.AddRange(entryGuards);
            if (plan.HasLeadingClientGuards) {
                nodes.AddRange(BuildLeadingClientArgumentGuards(
                    entity, action, plan.LeadingClientPolicyCount, domain, analysis,
                    new NamedTypeReference("DomainFailure"), new LocalNames(), locals));
            }
        }
        nodes.Add(new Return(new Constant(null)));
        return [new MethodDefinitionNode(
            ActionArgumentValidation.MethodName(action.Name),
            returnType,
            parameters,
            new Block(nodes, locals),
            IsStatic: true,
            AccessModifier: Poly.Introspection.AccessModifier.Internal)];
    }

    internal static List<Node> BuildEntryArgumentGuards(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis) {
        var plan = analysis.RequireActionEntryPlan(action);
        var guards = new List<Node>();
        guards.AddRange(ValuePayloadGuardWriter.ValidationGuards(entity, action, domain, analysis));
        var actionPath = $"{entity.Name}.{action.Name}";
        foreach (var parameter in action.Parameters) {
            if (!plan.RequiredReferenceParameterNames.Contains(parameter.Name, StringComparer.Ordinal))
                continue;
            guards.Add(new IfStatement(
                new Equal(new Parameter(parameter.Name), new Constant(null)),
                new Block([new Return(FailureLowering.Call(new FailureLowering.Spec(
                    FailureKind.Required,
                    new Constant($"'{parameter.Name}' is required."),
                    actionPath,
                    Code: FailureCodes.Element(domain.Name, actionPath,
                        $"{parameter.Name}.{FailureKind.Required}"))))])));
        }
        return guards;
    }

    internal static List<Node> BuildLeadingClientArgumentGuards(
        Entity entity, Action action, int policyCount, Domain domain, INodeMetadataProvider analysis,
        Node actionResultType, LocalNames names, List<Node> locals) {
        var guards = new List<Node>();
        var entryPlan = analysis.RequireActionEntryPlan(action);
        var ordered = entryPlan.ActionPolicyGuards.Take(policyCount).ToList();
        foreach (var entryGuard in ordered) {
            var policy = entryGuard.Policy
                ?? throw new InvalidOperationException($"Policy guard '{entryGuard.GuardName}' carries no policy.");
            string message;
            string guard;
            string? guardCodeId;
            if (policy.IsInlineGuard) {
                guard = DomainModuleLowering.InlineGuardLabel(policy, analysis);
                guardCodeId = policy.HasAuthoredName ? policy.Name : null;
                message = $"'{action.Name}' blocked by guard '{guard}'.";
            }
            else {
                guard = PolicyNegation.TryGetNegated(policy.Name, out var realName) ? realName : policy.Name;
                guardCodeId = guard;
                message = $"'{action.Name}' blocked by policy '{guard}'.";
            }
            var lowered = LowerInlineGuard(
                policy.Expression, action, entity, domain, analysis, names, actionResultType, guard,
                guardCodeId: guardCodeId);
            guards.AddRange(lowered.Statements);
            locals.AddRange(lowered.Variables);
            var code = FailureCodes.Element(domain.Name, $"{entity.Name}.{action.Name}",
                guardCodeId ?? FailureCodes.Kind(FailureKind.Policy));
            var definition = policy.IsInlineGuard
                ? null
                : entity.Policies.FirstOrDefault(candidate => string.Equals(candidate.Name, guard, StringComparison.Ordinal));
            var authored = DomainModuleLowering.AuthoredMessageFor(policy, definition, code, domain,
                ActionMessageArgumentLowering(action, entity, domain, analysis, names, actionResultType, guard, new ThisReference()));
            var failure = WithAuthoredStatements(new Return(FailureLowering.Call(new FailureLowering.Spec(
                FailureKind.Policy,
                new Constant(message),
                $"{entity.Name}.{action.Name}",
                guard,
                code,
                authored))), authored);
            if (lowered.Value is Constant { Value: true })
                continue;
            if (lowered.Value is Constant { Value: false }) {
                guards.Add(failure);
                break;
            }
            guards.Add(new IfStatement(
                new Poly.AbstractSyntax.Nodes.Not(lowered.Value),
                new Block([failure])));
        }
        return guards;
    }

    internal static bool IsClientOnlyArgumentGuard(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, DomainExpression expression) {
        var plan = analysis.RequireActionEntryPlan(action);
        if (plan.IsClientOnlyGuard(expression))
            return true;
        return ActionEntryPlanFacts.IsClientOnlyArgumentGuard(entity, action, domain, analysis, expression);
    }
}
