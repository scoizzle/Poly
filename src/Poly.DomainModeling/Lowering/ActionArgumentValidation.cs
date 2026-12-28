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
    bool PrimaryBeforeReferences) {
    /// <summary>True when the action needs the shared generated validation method.</summary>
    public bool HasPrimaryMethod => HasEntryGuards || HasLeadingClientGuards;
}

/// <summary>The shared generated argument-validation rule: the guard classification the Product
/// host and the lowered entity action both consume, so the two surfaces cannot drift.</summary>
public static class ActionArgumentValidation {
    /// <summary>The generated validation-method name for <paramref name="actionName"/>.</summary>
    public static string MethodName(string actionName) {
        ArgumentException.ThrowIfNullOrEmpty(actionName);
        return "__Validate" + actionName;
    }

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
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, bool hasStageGate) {
        var hasEntry = BuildEntryArgumentGuards(entity, action, domain, analysis).Count > 0;
        var leadingCount = LeadingClientOnlyPolicyCount(entity, action, domain, analysis, hasStageGate);
        var hasClient = leadingCount > 0;
        var hasEntityRef = action.Parameters.Any(parameter =>
            IsEntityReferenceParameter(parameter, domain, analysis));
        var separate = hasEntry && hasClient && hasEntityRef;
        var primaryBefore = !(hasEntityRef && hasClient && !hasEntry);
        return new ActionArgumentValidationPlan(
            hasEntry, hasClient, leadingCount, hasEntityRef, separate, primaryBefore);
    }

    internal static IReadOnlyList<string> ArgumentValidationParameterNames(
        Entity entity, Action action, ActionArgumentValidationPlan plan,
        Domain domain, INodeMetadataProvider analysis) {
        if (!plan.HasPrimaryMethod)
            return [];
        var actionParameters = action.Parameters.Select(static parameter => parameter.Name)
            .ToHashSet(StringComparer.Ordinal);
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        if (plan.HasEntryGuards) {
            foreach (var guard in BuildEntryArgumentGuards(entity, action, domain, analysis))
                CollectNodeParameters(guard, actionParameters, referenced);
        }
        if (plan.HasLeadingClientGuards) {
            foreach (var policy in action.Policies.Take(plan.LeadingClientPolicyCount))
                CollectExpressionParameters(policy.Expression, actionParameters, referenced);
        }
        return [.. action.Parameters.Select(static parameter => parameter.Name).Where(referenced.Contains)];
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
            Node type = IsEntityReferenceParameter(parameter, domain, analysis)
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
                entity, action, plan.LeadingClientPolicyCount, domain, analysis, actionResultType,
                new LocalNames(), clientLocals);
            nodes.Add(new IfStatement(
                new Variable("__validateClient"),
                new Block(clientGuards, clientLocals)));
        }
        else {
            nodes.AddRange(entryGuards);
            if (plan.HasLeadingClientGuards) {
                nodes.AddRange(BuildLeadingClientArgumentGuards(
                    entity, action, plan.LeadingClientPolicyCount, domain, analysis, actionResultType,
                    new LocalNames(), locals));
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
        var guards = new List<Node>();
        guards.AddRange(ValuePayloadGuardWriter.ValidationGuards(entity, action, domain, analysis));
        var actionPath = $"{entity.Name}.{action.Name}";
        foreach (var parameter in action.Parameters) {
            if (!NeedsRequiredReferenceEntryGuard(parameter, domain, analysis))
                continue;
            guards.Add(new IfStatement(
                new Equal(new Parameter(parameter.Name), new Constant(null)),
                new Block([new Return(FailureLowering.Call(new FailureLowering.Spec(
                    FailureKind.Required,
                    new Constant($"'{parameter.Name}' is required."),
                    actionPath)))])));
        }
        return guards;
    }

    internal static List<Node> BuildLeadingClientArgumentGuards(
        Entity entity, Action action, int policyCount, Domain domain, INodeMetadataProvider analysis,
        Node actionResultType, LocalNames names, List<Node> locals) {
        var guards = new List<Node>();
        for (var index = 0; index < policyCount; index++) {
            var policy = action.Policies[index];
            string message;
            string guard;
            if (policy.IsInlineGuard) {
                var guardText = StructuralExpressionPrinter.PrintExpression(policy.Expression);
                guard = guardText;
                message = $"'{action.Name}' blocked by guard '{guardText}'.";
            }
            else {
                guard = PolicyNegation.TryGetNegated(policy.Name, out var realName) ? realName : policy.Name;
                message = $"'{action.Name}' blocked by policy '{guard}'.";
            }
            var lowered = LowerInlineGuard(
                policy.Expression, action, entity, domain, analysis, names, actionResultType, guard);
            guards.AddRange(lowered.Statements);
            locals.AddRange(lowered.Variables);
            var failure = new Return(FailureLowering.Call(new FailureLowering.Spec(
                FailureKind.Policy,
                new Constant(message),
                $"{entity.Name}.{action.Name}",
                guard)));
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

    internal static int LeadingClientOnlyPolicyCount(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, bool hasStageGate) {
        if (hasStageGate)
            return 0;
        var count = 0;
        foreach (var policy in action.Policies) {
            if (!IsClientOnlyArgumentGuard(entity, action, domain, analysis, policy.Expression))
                break;
            count++;
        }
        return count;
    }

    internal static bool IsClientOnlyArgumentGuard(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, DomainExpression expression) {
        var parameters = action.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
        return IsClientOnlyArgumentExpression(
            entity, action, domain, analysis, expression, parameters, DomainEnums.ByName(domain));
    }

    private static bool IsClientOnlyArgumentExpression(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, DomainExpression expression,
        IReadOnlySet<string> parameters, IReadOnlyDictionary<string, EnumType> enums) {
        switch (expression) {
            case Literal:
            case ParameterAccess { Name: var name } when parameters.Contains(name):
                return true;
            case PropertyAccess property: {
                    if (parameters.Contains(property.Name))
                        return true;
                    if (DirectRelationshipFacts.TryGetProperty(domain, entity, property.Name, analysis, out _)
                        || entity.Navigations.Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal))
                        || entity.Policies.Concat(entity.Stages.SelectMany(stage => stage.Policies))
                            .Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal)))
                        return false;
                    return IsEnumMemberLiteral(action, property.Name, enums);
                }
            case MemberAccess access:
                return IsClientOnlyArgumentExpression(
                    entity, action, domain, analysis, access.Target, parameters, enums);
            case FunctionCall call:
                return !domain.Functions.Any(function => string.Equals(function.Name, call.Name, StringComparison.Ordinal))
                    && call.Arguments.All(argument => IsClientOnlyArgumentExpression(
                        entity, action, domain, analysis, argument, parameters, enums));
            case Poly.DomainModeling.Ontology.And and:
                return IsClientOnlyArgumentExpression(entity, action, domain, analysis, and.Left, parameters, enums)
                    && IsClientOnlyArgumentExpression(entity, action, domain, analysis, and.Right, parameters, enums);
            case Poly.DomainModeling.Ontology.Or or:
                return IsClientOnlyArgumentExpression(entity, action, domain, analysis, or.Left, parameters, enums)
                    && IsClientOnlyArgumentExpression(entity, action, domain, analysis, or.Right, parameters, enums);
            case Poly.DomainModeling.Ontology.Not not:
                return IsClientOnlyArgumentExpression(entity, action, domain, analysis, not.Operand, parameters, enums);
            case Comparison comparison:
                return IsClientOnlyArgumentExpression(entity, action, domain, analysis, comparison.Left, parameters, enums)
                    && IsClientOnlyArgumentExpression(entity, action, domain, analysis, comparison.Right, parameters, enums);
            default:
                return false;
        }
    }

    private static bool IsEnumMemberLiteral(
        Action action, string memberName, IReadOnlyDictionary<string, EnumType> enums) {
        foreach (var parameter in action.Parameters) {
            if (!enums.TryGetValue(parameter.Type.TypeName, out var enumType))
                continue;
            if (enumType.MemberNames.Contains(memberName, StringComparer.Ordinal))
                return true;
        }
        return false;
    }

    private static bool IsEntityReferenceParameter(
        Property parameter, Domain domain, INodeMetadataProvider analysis) {
        if (analysis.GetMetadata<ResolvedTypeReferenceMetadata>(parameter.Type) is { Type: Entity })
            return true;
        return domain.Types.OfType<Entity>().Any(entity =>
            string.Equals(entity.Name, parameter.Type.TypeName, StringComparison.Ordinal));
    }
}
