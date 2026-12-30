using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Extensions.Storage;

/// <summary>The SQL value category a translated guard operand carries.</summary>
public enum SqlGuardValueKind {
    Boolean,
    Integer,
    Decimal,
    Float,
    String,
    Enum,
    DateTime,
    Entity,
    Null,
    Other,
}

/// <summary>The typed reason a guard or aggregate fact could not be translated to SQL.</summary>
public enum SqlGuardRefusalKind {
    UnknownParameter,
    UnsupportedMemberAccess,
    OwnedCollectionPath,
    UnsupportedExpression,
    UnknownEntity,
    CollectionNavigationValue,
    UnknownPropertyOrPolicy,
    RecursivePolicy,
    ExpectedBoolean,
    UnknownNavigation,
    MissingPathParameter,
    CollectionPathPrefix,
    UnknownPathProperty,
    UnsupportedComparison,
    CompositeEquality,
    OrderedComparison,
    DateTimeParameterComparison,
    StringCollation,
    NonUnicodeStringLength,
    QuantifierNotCollection,
    UnsupportedQuantifier,
    CountNotCollection,
    SumNotCollection,
    UnknownSumTarget,
    SumPropertyNotFound,
    SumNotNumeric,
    ExistsTargetNotTranslatable,
    ArithmeticMutationChecked,
    ArithmeticNonIntegral,
    ArithmeticOverflow,
    LengthExpectsString,
    StringLength,
    AggregateFactNotPromised,
}

/// <summary>A typed refusal with its human-readable explanation. Never a swallowed exception.</summary>
public sealed record SqlGuardRefusal(SqlGuardRefusalKind Kind, string Message);

/// <summary>One translated SQL value: its predicate AST node plus parity facts the renderer needs.</summary>
public sealed record SqlGuardValue(
    Node Node,
    SqlGuardValueKind Kind,
    bool Nullable,
    string? EntityName = null,
    string? EnumName = null,
    string? ClrType = null) {
    public long Min { get; init; } = long.MinValue;
    public long Max { get; init; } = long.MaxValue;
    public bool Utf16StringLengthSql { get; init; } = true;
}

/// <summary>One action parameter bound into the SQL guard plan.</summary>
public sealed record SqlGuardParameter(
    string Name,
    SqlGuardValueKind Kind,
    bool Nullable,
    string? EntityName,
    string? EnumName,
    string? ClrType,
    bool IsNormalizedDateTime,
    string? NormalizedLocalName);

/// <summary>Whether a cached translation is a boolean predicate or an expression value.</summary>
public enum SqlGuardTranslationKind {
    Predicate,
    Value,
}

/// <summary>One translation result: either the SQL predicate/value or the typed refusal reason.</summary>
public sealed record SqlGuardTranslation(
    string RootEntityName,
    string? TargetEntityName,
    SqlGuardTranslationKind Kind,
    DomainExpression Expression,
    Node? Predicate,
    SqlGuardValue? Value,
    SqlGuardRefusal? Refusal);

/// <summary>The kind of guard/fact site a published SQL decision describes.</summary>
public enum SqlGuardSiteKind {
    EntityPolicyQuery,
    StagePolicyQuery,
    ActionPolicy,
    StagePolicy,
    AggregateFact,
}

/// <summary>One action/stage guard or policy-query translation decision.</summary>
public sealed record SqlGuardGuardPlan(
    Entity Entity,
    string? ActionName,
    string? StageName,
    SqlGuardSiteKind SiteKind,
    string? PolicyName,
    string GuardName,
    string ElementPath,
    DomainExpression Expression,
    Node? Predicate = null,
    SqlGuardRefusal? Refusal = null,
    IReadOnlyList<string>? HydrationNavigationPaths = null) {
    /// <summary>True when entry validation already enforces this guard, so no SQL predicate or fallback is needed.</summary>
    public bool SatisfiedAtEntry { get; init; }
    public bool IsLowerable => Refusal is null && Predicate is not null;
}

/// <summary>One aggregate-fact translation decision: lowerable scalar value or typed refusal.</summary>
public sealed record SqlGuardFactPlan(
    Entity Entity,
    Action Action,
    string? StageName,
    ActionAggregateFact Fact,
    string ElementPath,
    SqlGuardValue? Value = null,
    SqlGuardRefusal? Refusal = null,
    IReadOnlyList<string>? HydrationNavigationPaths = null) {
    public bool IsLowerable => Refusal is null && Value is not null;
}

/// <summary>The SQL guard decisions and expression binding cache for one action definition.</summary>
public sealed record SqlGuardActionPlan {
    private readonly Dictionary<TranslationKey, SqlGuardTranslation> _translations;
    private readonly Dictionary<ActionAggregateFact, SqlGuardFactPlan> _facts;

    public SqlGuardActionPlan(
        Entity entity,
        Action action,
        string? stageName,
        IReadOnlyList<SqlGuardParameter> parameters,
        IReadOnlyList<SqlGuardTranslation> translations,
        IReadOnlyList<SqlGuardGuardPlan> guards,
        IReadOnlyList<SqlGuardFactPlan> facts) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(translations);
        ArgumentNullException.ThrowIfNull(guards);
        ArgumentNullException.ThrowIfNull(facts);
        Entity = entity;
        Action = action;
        StageName = stageName;
        Parameters = parameters;
        Translations = translations;
        Guards = guards;
        Facts = facts;
        _translations = new Dictionary<TranslationKey, SqlGuardTranslation>();
        foreach (var translation in translations)
            _translations.TryAdd(new TranslationKey(translation.TargetEntityName, translation.Kind, translation.Expression), translation);
        _facts = new Dictionary<ActionAggregateFact, SqlGuardFactPlan>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        foreach (var fact in facts)
            _facts.TryAdd(fact.Fact, fact);
    }

    public Entity Entity { get; init; }
    public Action Action { get; init; }
    public string? StageName { get; init; }
    public IReadOnlyList<SqlGuardParameter> Parameters { get; init; }
    public IReadOnlyList<SqlGuardTranslation> Translations { get; init; }
    public IReadOnlyList<SqlGuardGuardPlan> Guards { get; init; }
    public IReadOnlyList<SqlGuardFactPlan> Facts { get; init; }
    /// <summary>Row-level hydration obligations for refused guards/facts (slice 5 QueryLoadPlan consumes these).</summary>
    public IReadOnlyList<SqlGuardHydrationRequirement> HydrationRequirements { get; init; } = [];

    /// <summary>The precomputed translation for one expression occurrence, or null when not needed by that scope.</summary>
    public SqlGuardTranslation? FindTranslation(
        string? targetEntityName, SqlGuardTranslationKind kind, DomainExpression expression) {
        ArgumentNullException.ThrowIfNull(expression);
        return _translations.TryGetValue(new TranslationKey(targetEntityName, kind, expression), out var translation)
            ? translation
            : null;
    }

    /// <summary>The guard decisions for this action definition.</summary>
    public SqlGuardGuardPlan? FindGuard(DomainExpression expression, string? stageName = null, SqlGuardSiteKind? siteKind = null) {
        ArgumentNullException.ThrowIfNull(expression);
        foreach (var guard in Guards) {
            if (!ReferenceEquals(guard.Expression, expression))
                continue;
            if (stageName is not null && !string.Equals(guard.StageName, stageName, StringComparison.Ordinal))
                continue;
            if (siteKind is { } kind && guard.SiteKind != kind)
                continue;
            return guard;
        }
        return null;
    }

    /// <summary>The precomputed value/refusal for one aggregate-fact candidate.</summary>
    public SqlGuardFactPlan? FindFact(ActionAggregateFact fact) {
        ArgumentNullException.ThrowIfNull(fact);
        if (_facts.TryGetValue(fact, out var exact))
            return exact;
        foreach (var candidate in Facts) {
            if (candidate.Fact.Kind == fact.Kind
                && string.Equals(candidate.Fact.RelationshipName, fact.RelationshipName, StringComparison.Ordinal)
                && string.Equals(candidate.Fact.ParameterName, fact.ParameterName, StringComparison.Ordinal))
                return candidate;
        }
        return null;
    }

    private sealed record TranslationKey(string? TargetEntityName, SqlGuardTranslationKind Kind, DomainExpression Expression) {
        public bool Equals(TranslationKey? other) =>
            other is not null
            && string.Equals(TargetEntityName, other.TargetEntityName, StringComparison.Ordinal)
            && Kind == other.Kind
            && ReferenceEquals(Expression, other.Expression);

        public override int GetHashCode() =>
            HashCode.Combine(TargetEntityName, Kind, System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Expression));
    }
}

/// <summary>The SQL decision for one entity or stage policy query (no action parameters).</summary>
public sealed record SqlGuardPolicyPlan(
    Entity Entity,
    Policy Policy,
    string? StageName,
    SqlGuardTranslation Translation) {
    public string PolicyName => Policy.Name;
    public bool IsLowerable => Translation.Refusal is null && Translation.Predicate is not null;
}

/// <summary>
/// A refused guard/fact and the navigations whose rows must stay fully hydrated for the in-memory
/// fallback. Slice 5's QueryLoadPlan consumes this so projection pruning never drops columns needed
/// by a guard that cannot run in SQL.
/// </summary>
public sealed record SqlGuardHydrationRequirement(
    string EntityName,
    string? ActionName,
    string? StageName,
    SqlGuardSiteKind SiteKind,
    string? GuardName,
    string? FactName,
    string ElementPath,
    IReadOnlyList<string> NavigationPaths,
    SqlGuardRefusal Refusal
);

/// <summary>The complete domain SQL guard plan published by <see cref="GuardSqlPass"/>.</summary>
public sealed record SqlGuardPlan {
    /// <summary>The root row subject name all root predicates are written over.</summary>
    public const string RootSubjectName = "x";
    /// <summary>The placeholder collection-item parameter name the desktop renderer substitutes.</summary>
    public const string CanonicalItemParameterName = "__guardItem";

    public SqlGuardPlan(
        IReadOnlyList<SqlGuardActionPlan> actions,
        IReadOnlyList<SqlGuardPolicyPlan> policies,
        IReadOnlyList<SqlGuardGuardPlan> guards,
        IReadOnlyList<SqlGuardFactPlan> facts) {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(policies);
        ArgumentNullException.ThrowIfNull(guards);
        ArgumentNullException.ThrowIfNull(facts);
        Actions = actions;
        Policies = policies;
        Guards = guards;
        Facts = facts;
    }

    public IReadOnlyList<SqlGuardActionPlan> Actions { get; init; }
    public IReadOnlyList<SqlGuardPolicyPlan> Policies { get; init; }
    public IReadOnlyList<SqlGuardGuardPlan> Guards { get; init; }
    public IReadOnlyList<SqlGuardFactPlan> Facts { get; init; }
    /// <summary>Row-level hydration obligations for refused guards/facts (slice 5 QueryLoadPlan consumes these).</summary>
    public IReadOnlyList<SqlGuardHydrationRequirement> HydrationRequirements { get; init; } = [];

    public SqlGuardActionPlan? FindActionPlan(Entity entity, Action action) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        foreach (var plan in Actions) {
            if (ReferenceEquals(plan.Action, action) || ReferenceEquals(plan.Entity, entity) && ReferenceEquals(plan.Action, action))
                return plan;
        }
        foreach (var plan in Actions) {
            if (string.Equals(plan.Entity.Name, entity.Name, StringComparison.Ordinal)
                && string.Equals(plan.Action.Name, action.Name, StringComparison.Ordinal))
                return plan;
        }
        return null;
    }

    public SqlGuardActionPlan? FindActionPlan(string entityName, string actionName, string? stageName = null) {
        foreach (var plan in Actions) {
            if (string.Equals(plan.Entity.Name, entityName, StringComparison.Ordinal)
                && string.Equals(plan.Action.Name, actionName, StringComparison.Ordinal)
                && (stageName is null || string.Equals(plan.StageName, stageName, StringComparison.Ordinal)))
                return plan;
        }
        return null;
    }

    public SqlGuardPolicyPlan? FindPolicyPlan(Entity entity, Policy policy) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(policy);
        foreach (var plan in Policies) {
            if (ReferenceEquals(plan.Policy, policy))
                return plan;
        }
        foreach (var plan in Policies) {
            if (string.Equals(plan.Entity.Name, entity.Name, StringComparison.Ordinal)
                && string.Equals(plan.PolicyName, policy.Name, StringComparison.Ordinal))
                return plan;
        }
        return null;
    }

    public SqlGuardPolicyPlan? FindPolicyPlan(string entityName, string policyName, string? stageName = null) {
        foreach (var plan in Policies) {
            if (string.Equals(plan.Entity.Name, entityName, StringComparison.Ordinal)
                && string.Equals(plan.PolicyName, policyName, StringComparison.Ordinal)
                && (stageName is null || string.Equals(plan.StageName, stageName, StringComparison.Ordinal)))
                return plan;
        }
        return null;
    }
}

/// <summary>Per-domain published SQL guard plan (<see cref="GuardSqlPass"/>).</summary>
public sealed record SqlGuardPlanMetadata(SqlGuardPlan Plan) : IAnalysisMetadata;

/// <summary>Shared accessors for <see cref="SqlGuardPlanMetadata"/>.</summary>
public static class SqlGuardPlanExtensions {
    public static SqlGuardPlan? GetSqlGuardPlan(this INodeMetadataProvider provider, Domain domain) {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(domain);
        return provider.GetMetadata<SqlGuardPlanMetadata>(domain)?.Plan;
    }

    public static SqlGuardPlan RequireSqlGuardPlan(this INodeMetadataProvider provider, Domain domain) {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(domain);
        return provider.RequireMetadata<SqlGuardPlanMetadata>(domain).Plan;
    }
}
