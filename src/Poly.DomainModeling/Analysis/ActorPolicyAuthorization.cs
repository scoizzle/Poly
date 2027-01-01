using Poly.AbstractSyntax.Analysis;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// The platform-neutral class of a named actor policy (#1504 D6): principal-only policies read
/// only the host principal (roles, claims, principal subject id) and are evaluable before an
/// entity is loaded; resource-based policies read entity or stored actor-row state and are
/// evaluated against the loaded entity inside the transaction.
/// </summary>
public enum ActorPolicyKind {
    /// <summary>Depends only on the host principal (roles, claims, subject id).</summary>
    PrincipalOnly = 0,

    /// <summary>Depends on entity or stored actor-row state.</summary>
    ResourceBased = 1,
}

/// <summary>
/// One named actor policy classified for authorization lowering (#1504 D6). Target-specific
/// names never enter this record: the .NET lowering derives authorization policy names, requirements
/// and handlers from it; the DSL, IR and contracts carry only the neutral classification.
/// </summary>
/// <param name="EntityName">The entity that declares the policy.</param>
/// <param name="PolicyName">The entity-level policy name.</param>
/// <param name="Kind">Principal-only or resource-based.</param>
/// <param name="ResourceTypeName">The resource entity type of a resource-based policy; null for principal-only.</param>
/// <param name="AuthorizationPolicyName">The stable authorization policy name <c>Domain.Entity.Policy</c>.</param>
/// <param name="PrincipalEvaluatorMethodName">For a principal-only policy, the generated static evaluator method on the owner entity.</param>
/// <param name="ReadsThis">True when the policy reads an unqualified property/member of the acted-on record (<c>this</c>), which a qualified <c>require Actor.Policy</c> call site has no target record for.</param>
public sealed record ActorPolicyAuthorization(
    string EntityName,
    string PolicyName,
    ActorPolicyKind Kind,
    string? ResourceTypeName,
    string AuthorizationPolicyName,
    string? PrincipalEvaluatorMethodName,
    bool ReadsThis);

/// <summary>
/// The named actor policies of a domain, classified by <see cref="ActorPolicyAuthorizationAnalyzer"/>
/// (#1504 slice 5). Published on the <see cref="Ontology.Domain"/> node.
/// </summary>
public sealed record ActorAuthorizationMetadata(IReadOnlyList<ActorPolicyAuthorization> Policies) : IAnalysisMetadata {
    /// <summary>The generated static evaluator method name prefix for a principal-only policy.</summary>
    public const string PrincipalEvaluatorPrefix = "__Authorize";

    /// <summary>Deconstructs for pattern matching and record consumers.</summary>
    public void Deconstruct(out IReadOnlyList<ActorPolicyAuthorization> policies) => policies = Policies;
}
