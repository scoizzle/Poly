using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Classifies each entity-level named actor policy as principal-only or resource-based and
/// publishes <see cref="ActorAuthorizationMetadata"/> on the domain (#1504 D6/slice 5). The
/// classification is platform-neutral: no target names enter the model.
/// </summary>
internal sealed class ActorPolicyAuthorizationAnalyzer : INodeAnalyzer {
    public const string Id = "DomainActorPolicyAuthorization";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(DomainTypeLookupMetadata), typeof(PolicyReferenceMetadata)];
    public IReadOnlyList<Type> Produces => [];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is not Domain domain)
            return;
        var policies = new List<ActorPolicyAuthorization>();
        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var policy in entity.Policies) {
                if (policy.IsInlineGuard)
                    continue;
                var isActorPolicy = entity.Actor is not null
                    || ActorExpressionFacts.UsesActor(policy.Expression, context);
                if (!isActorPolicy)
                    continue;
                var principalOnly = IsPrincipalOnly(
                    domain, context, entity, policy.Expression,
                    new HashSet<Policy>(Poly.Interpretation.ReferenceEqualityComparer.Instance));
                var kind = principalOnly ? ActorPolicyKind.PrincipalOnly : ActorPolicyKind.ResourceBased;
                policies.Add(new ActorPolicyAuthorization(
                    entity.Name,
                    policy.Name,
                    kind,
                    principalOnly ? null : entity.Name,
                    $"{domain.Name}.{entity.Name}.{policy.Name}",
                    principalOnly ? ActorAuthorizationMetadata.PrincipalEvaluatorPrefix + policy.Name : null));
            }
        }
        context.SetMetadata(domain, new ActorAuthorizationMetadata(policies));
    }

    private static bool IsPrincipalOnly(
        Domain domain,
        AnalysisContext context,
        Entity owner,
        DomainExpression expression,
        HashSet<Policy> visiting) {
        switch (expression) {
            case Literal:
                return true;
            case ActorHasRole:
                return true;
            case ActorReference:
                // A bare actor reference requires a resolved actor row (D4).
                return false;
            case QualifiedPolicyReference:
                return false;
            case PropertyAccess property: {
                if (context.GetMetadata<PolicyReferenceMetadata>(property) is { } reference) {
                    if (!visiting.Add(reference.Policy))
                        return false;
                    try {
                        return IsPrincipalOnly(
                            domain, context, reference.Owner,
                            reference.Policy.Expression, visiting);
                    }
                    finally {
                        visiting.Remove(reference.Policy);
                    }
                }
                // Unqualified property reads in a policy declared on an actor entity are `this`:
                // the record being acted on (the resource), never aliases of the caller `actor`.
                return false;
            }
            case MemberAccess member: {
                if (!ActorExpressionFacts.ContainsActorNode(member))
                    return false;
                if (context.GetMetadata<ActorMemberMetadata>(member) is not { } metadata)
                    return false;
                return metadata.Kind switch {
                    ActorMemberKind.PrincipalId => true,
                    ActorMemberKind.Claim => ActorIsPrincipalOnly(domain, metadata.ActorEntityName),
                    _ => false,
                };
            }
            case Comparison comparison:
                return IsPrincipalOnly(domain, context, owner, comparison.Left, visiting)
                    && IsPrincipalOnly(domain, context, owner, comparison.Right, visiting);
            case And and:
                return IsPrincipalOnly(domain, context, owner, and.Left, visiting)
                    && IsPrincipalOnly(domain, context, owner, and.Right, visiting);
            case Or or:
                return IsPrincipalOnly(domain, context, owner, or.Left, visiting)
                    && IsPrincipalOnly(domain, context, owner, or.Right, visiting);
            case Not not:
                return IsPrincipalOnly(domain, context, owner, not.Operand, visiting);
            case Add add:
                return IsPrincipalOnly(domain, context, owner, add.Left, visiting)
                    && IsPrincipalOnly(domain, context, owner, add.Right, visiting);
            case Subtract subtract:
                return IsPrincipalOnly(domain, context, owner, subtract.Left, visiting)
                    && IsPrincipalOnly(domain, context, owner, subtract.Right, visiting);
            case Multiply multiply:
                return IsPrincipalOnly(domain, context, owner, multiply.Left, visiting)
                    && IsPrincipalOnly(domain, context, owner, multiply.Right, visiting);
            case Divide divide:
                return IsPrincipalOnly(domain, context, owner, divide.Left, visiting)
                    && IsPrincipalOnly(domain, context, owner, divide.Right, visiting);
            case Negate negate:
                return IsPrincipalOnly(domain, context, owner, negate.Operand, visiting);
            default:
                return false;
        }
    }

    private static bool ActorIsPrincipalOnly(Domain domain, string? actorEntityName) {
        if (actorEntityName is null)
            return false;
        var actorEntity = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
            string.Equals(entity.Name, actorEntityName, StringComparison.Ordinal));
        if (actorEntity?.Actor is not { } actor)
            return false;
        return actor.ClassifyStorage(actorEntity, ActorMetadata.IsReferencedAsEntity(actorEntity, domain))
            == ActorStorageMode.PrincipalOnly;
    }
}
