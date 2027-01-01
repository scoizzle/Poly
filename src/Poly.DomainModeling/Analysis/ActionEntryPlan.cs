using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>The kind of entry guard one <see cref="ActionEntryGuard"/> describes.</summary>
public enum ActionEntryGuardKind {
    /// <summary>Value-type payload checks at action entry.</summary>
    ValuePayload,
    /// <summary>A required reference parameter null check at action entry.</summary>
    RequiredReference,
    /// <summary>The stage gate that precedes a stage-scoped action's policies.</summary>
    StageGate,
    /// <summary>An action policy guard emitted after the stage gate.</summary>
    Policy,
    /// <summary>A stage policy guard emitted after the action's own policies.</summary>
    StagePolicy,
    /// <summary>An action policy guard evaluated before the stage gate because it reads only action arguments.</summary>
    LeadingClientPolicy,
}

/// <summary>One ordered entry guard of an action: its exact failure semantics and source policy/parameter.</summary>
public sealed record ActionEntryGuard(
    ActionEntryGuardKind Kind,
    DomainExpression? Expression,
    Policy? Policy,
    bool Negated,
    bool IsInline,
    bool IsClientOnly,
    string? ParameterName,
    string? StageName,
    string? GuardName,
    string FailureKind,
    string Message,
    string ElementPath,
    string? Guard);

/// <summary>The shared argument-validation shape for one action and stage-gate variant.</summary>
public sealed record ActionEntryValidationShape(
    bool HasEntryGuards,
    bool HasLeadingClientGuards,
    int LeadingClientPolicyCount,
    bool HasEntityReferenceParameters,
    bool SeparateClientGuards,
    bool PrimaryBeforeReferences,
    IReadOnlyList<string> ParameterNames) {
    /// <summary>True when the action needs the shared generated validation method.</summary>
    public bool HasPrimaryMethod => HasEntryGuards || HasLeadingClientGuards;
}

/// <summary>An implicit post-condition an action checks at entry, in pre-state form.</summary>
public sealed record ActionEntryHoist(Policy Require, DomainExpression Condition);

/// <summary>The action-entry plan for one stage context of an action.</summary>
public sealed record ActionEntryStagePlan(
    string? StageName,
    bool HasStageGate,
    IReadOnlyList<ActionEntryGuard> Guards,
    IReadOnlyList<ActionEntryGuard> ActionPolicyGuards,
    IReadOnlyList<ActionEntryGuard> StagePolicyGuards,
    IReadOnlyList<Policy> Preconditions,
    IReadOnlyDictionary<string, ValueRange?> NarrowedRanges,
    IReadOnlyDictionary<string, IReadOnlyList<Constraint>> MergedConstraints,
    IReadOnlyList<ActionEntryHoist> HoistedPostconditions,
    ActionEntryValidationShape Validation) {
    /// <summary>The combined numeric range of <paramref name="propertyName"/> in this context, when narrowed.</summary>
    public ValueRange? RangeOf(string propertyName) =>
        NarrowedRanges.TryGetValue(propertyName, out var range) ? range : null;
}

/// <summary>
/// One canonical, storage- and protocol-neutral entry plan for an action: ordered entry guards,
/// validation shape, combined invariants, hoisted post-conditions, aggregate-fact candidates and
/// vacuous guard operands. Lowering and hosts read this plan instead of re-walking policies.
/// </summary>
public sealed record ActionEntryPlan(
    Entity Entity,
    Action Action,
    string? StageName,
    bool IsUniqueDefinition,
    string? AggregateRootName,
    bool HasValuePayloadGuards,
    IReadOnlyList<ActionEntryGuard> EntryGuards,
    IReadOnlyList<ActionEntryGuard> ActionPolicyGuards,
    IReadOnlyList<string> RequiredReferenceParameterNames,
    ActionEntryGuard? StageGateGuard,
    IReadOnlyList<ActionEntryStagePlan> StageContexts,
    ActionEntryValidationShape ValidationWithoutStageGate,
    ActionEntryValidationShape ValidationWithStageGate,
    IReadOnlyList<ActionAggregateFact> AggregateCandidates,
    IReadOnlySet<DomainExpression> VacuousGuardOperands,
    IReadOnlySet<string>? EffectMutatedRelationships,
    IReadOnlyList<ActionEntryHoist> HoistedPostconditions,
    ActionInvariantMetadata Invariants,
    ActionCapabilityView Capability,
    IReadOnlyDictionary<string, ValueRange> CombinedRanges,
    IReadOnlyDictionary<string, IReadOnlyList<Constraint>> CombinedConstraints) {
    /// <summary>The generated validation-method name for <paramref name="actionName"/>.</summary>
    public static string ValidationMethodName(string actionName) {
        ArgumentException.ThrowIfNullOrEmpty(actionName);
        return "__Validate" + actionName;
    }

    /// <summary>The validation shape for the given stage-gate variant.</summary>
    public ActionEntryValidationShape Validation(bool hasStageGate) =>
        hasStageGate ? ValidationWithStageGate : ValidationWithoutStageGate;

    /// <summary>The stage context for <paramref name="stageName"/>, falling back to the first context.</summary>
    public ActionEntryStagePlan StageContext(string? stageName) =>
        StageContexts.FirstOrDefault(context =>
            string.Equals(context.StageName, stageName, StringComparison.Ordinal))
        ?? StageContexts[0];

    /// <summary>Inline action guards already implied by named/reference parameter entry constraints (#1807).</summary>
    public IReadOnlyList<ActionEntryGuard> SatisfiedEntryGuards { get; init; } = [];

    /// <summary>True when <paramref name="policy"/> is an inline guard satisfied at entry validation.</summary>
    public bool IsSatisfiedEntryGuard(Policy policy) {
        ArgumentNullException.ThrowIfNull(policy);
        foreach (var guard in SatisfiedEntryGuards)
            if (ReferenceEquals(guard.Policy, policy))
                return true;
        return false;
    }

    /// <summary>True when <paramref name="expression"/> is one of this action's client-only policy guards.</summary>
    public bool IsClientOnlyGuard(DomainExpression expression) {
        ArgumentNullException.ThrowIfNull(expression);
        foreach (var guard in ActionPolicyGuards)
            if (ReferenceEquals(guard.Expression, expression))
                return guard.IsClientOnly;
        foreach (var context in StageContexts)
            foreach (var guard in context.StagePolicyGuards)
                if (ReferenceEquals(guard.Expression, expression))
                    return guard.IsClientOnly;
        return false;
    }

    /// <summary>The ordered entry guard list for one stage context and stage-gate variant.</summary>
    public IReadOnlyList<ActionEntryGuard> OrderedGuards(string? stageName, bool hasStageGate) {
        var context = StageContext(stageName);
        var validation = Validation(hasStageGate);
        var leading = validation.LeadingClientPolicyCount;
        var result = new List<ActionEntryGuard>();
        result.AddRange(EntryGuards);
        result.AddRange(ActionPolicyGuards.Take(leading).Select(static guard =>
            guard with { Kind = ActionEntryGuardKind.LeadingClientPolicy }));
        if (hasStageGate && StageGateGuard is { } gate)
            result.Add(gate);
        result.AddRange(ActionPolicyGuards.Skip(leading));
        result.AddRange(context.StagePolicyGuards);
        return result;
    }
}

/// <summary>Per-action published entry plan (<see cref="ActionEntryPlanPass"/>).</summary>
public sealed record ActionEntryPlanMetadata(ActionEntryPlan Plan) : IAnalysisMetadata;

/// <summary>Shared fail-closed accessors for <see cref="ActionEntryPlanMetadata"/>.</summary>
public static class ActionEntryPlanExtensions {
    /// <summary>The published plan for <paramref name="action"/>, or null when the pass did not run.</summary>
    public static ActionEntryPlan? GetActionEntryPlan(this INodeMetadataProvider provider, Action action) {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(action);
        return provider.GetMetadata<ActionEntryPlanMetadata>(action)?.Plan;
    }

    /// <summary>The published plan for <paramref name="action"/>, failing closed when absent.</summary>
    public static ActionEntryPlan RequireActionEntryPlan(this INodeMetadataProvider provider, Action action) {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(action);
        return provider.RequireMetadata<ActionEntryPlanMetadata>(action).Plan;
    }
}

/// <summary>The entry-plan rules shared by the pass and the lowering adapters.</summary>
internal static class ActionEntryPlanFacts {
    public static bool IsStagePolicySuppressed(Action action, Policy stagePolicy, bool entry = true) {
        if (PolicyGuardFacts.SuppressesStageGate(action, stagePolicy))
            return true;
        return entry && action.Policies.Any(policy =>
            string.Equals(policy.Name, stagePolicy.Name, StringComparison.Ordinal));
    }

    public static bool NeedsRequiredReferenceEntryGuard(
        Property parameter, Domain domain, INodeMetadataProvider analysis) =>
        parameter.Type.NamedType is null
        && parameter.Type.ReferenceOwner is null
        && EntityStructureAnalyzer.IsRequired(parameter)
        && !IsValuePayloadType(domain, parameter.Type.TypeName)
        && !TryResolveEnumType(domain, analysis, parameter.Type.TypeName, out _)
        && !RuntimeAnalysisCache.IsNonNullableValueType(domain, parameter.Type.TypeName);

    public static bool IsEntityReferenceParameter(
        Property parameter, Domain domain, INodeMetadataProvider analysis) {
        if (analysis.GetMetadata<ResolvedTypeReferenceMetadata>(parameter.Type) is { Type: Entity })
            return true;
        return domain.Types.OfType<Entity>().Any(entity =>
            string.Equals(entity.Name, parameter.Type.TypeName, StringComparison.Ordinal));
    }

    public static bool IsClientOnlyArgumentGuard(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, DomainExpression expression) {
        var parameters = action.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
        return IsClientOnlyArgumentExpression(
            entity, action, domain, analysis, expression, parameters, DomainEnums.ByName(domain));
    }

    internal static bool IsClientOnlyArgumentGuard(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, DomainExpression expression,
        IReadOnlySet<string> parameters, IReadOnlyDictionary<string, EnumType> enums) =>
        IsClientOnlyArgumentExpression(entity, action, domain, analysis, expression, parameters, enums);

    /// <summary>
    /// True when the message a failing <paramref name="policy"/> renders (its own <c>or</c> tail, else its
    /// definition's, #1982) captures only arguments too, so the guard can still run before any entity is loaded.
    /// </summary>
    internal static bool IsClientOnlyMessage(
        Entity entity, Action action, Domain domain, INodeMetadataProvider analysis, Policy policy,
        IReadOnlySet<string> parameters, IReadOnlyDictionary<string, EnumType> enums) {
        var message = policy.Message;
        if (message is null && !policy.IsInlineGuard) {
            var name = PolicyNegation.TryGetNegated(policy.Name, out var realName) ? realName : policy.Name;
            message = entity.Policies.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.Ordinal))?.Message;
        }
        return message is null || message.Arguments.All(argument =>
            IsClientOnlyArgumentExpression(entity, action, domain, analysis, argument.Value, parameters, enums));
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

    private static bool IsValuePayloadType(Domain domain, string typeName) =>
        domain.Types.OfType<Poly.DomainModeling.Ontology.ValueType>().Any(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || domain.ImportedContracts.SelectMany(contract => contract.Types).Any(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || domain.ImportedContracts.SelectMany(contract => contract.EntityKeys).Any(key =>
            string.Equals(key.ReferenceTypeName, typeName, StringComparison.Ordinal));

    private static bool TryResolveEnumType(
        Domain domain, INodeMetadataProvider analysis, string typeName, out EnumType? enumType) {
        enumType = null;
        var lookup = analysis.GetTypeLookup(domain);
        if (lookup is not null
            && lookup.Types.TryGetValue(typeName, out var resolvedType)
            && resolvedType is EnumType resolvedEnum) {
            enumType = resolvedEnum;
            return true;
        }
        return false;
    }

    public static ActionEntryGuard PolicyGuard(
        Entity entity, Action action, Policy policy, ActionEntryGuardKind kind, bool isClientOnly,
        INodeMetadataProvider analysis, string? stageName = null) {
        var guardName = policy.IsInlineGuard
            ? (policy.HasAuthoredName
                ? policy.Name
                : StructuralExpressionPrinter.PrintGuardExpression(policy.Expression, analysis))
            : PolicyNegation.TryGetNegated(policy.Name, out var realName) ? realName : policy.Name;
        var message = policy.IsInlineGuard
            ? $"'{action.Name}' blocked by guard '{guardName}'."
            : $"'{action.Name}' blocked by policy '{guardName}'.";
        return new ActionEntryGuard(
            kind,
            policy.Expression,
            policy,
            PolicyNegation.IsMarker(policy),
            policy.IsInlineGuard,
            isClientOnly,
            null,
            stageName,
            guardName,
            "Policy",
            message,
            $"{entity.Name}.{action.Name}",
            guardName);
    }

    public static ActionEntryGuard RequiredReferenceGuard(Entity entity, Action action, Property parameter) =>
        new(
            ActionEntryGuardKind.RequiredReference,
            null,
            null,
            false,
            false,
            false,
            parameter.Name,
            null,
            null,
            "Required",
            $"'{parameter.Name}' is required.",
            $"{entity.Name}.{action.Name}",
            null);

    public static ActionEntryGuard StageGateGuard(Entity entity, Action action, string stageName) =>
        new(
            ActionEntryGuardKind.StageGate,
            null,
            null,
            false,
            false,
            false,
            null,
            stageName,
            stageName,
            nameof(FailureKind.Stage),
            $"'{action.Name}' requires stage '{stageName}' on entity '{entity.Name}'.",
            $"{entity.Name}.{action.Name}",
            stageName);

    public static ActionEntryGuard ValuePayloadGuard(Entity entity, Action action) =>
        new(
            ActionEntryGuardKind.ValuePayload,
            null,
            null,
            false,
            false,
            false,
            null,
            null,
            null,
            "ValuePayload",
            "",
            $"{entity.Name}.{action.Name}",
            null);
}
