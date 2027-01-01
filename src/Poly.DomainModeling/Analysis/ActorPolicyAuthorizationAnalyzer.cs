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
    public IReadOnlyList<Type> Produces => [typeof(ActorAuthorizationMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is not Domain domain)
            return;
        var policies = new List<ActorPolicyAuthorization>();
        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var policy in entity.Policies) {
                if (policy.IsInlineGuard)
                    continue;
                // A policy on an actor entity that never reads `actor` is an ordinary
                // entity policy for the acted-on record, exactly like a non-actor entity.
                if (!ActorExpressionFacts.UsesActor(policy.Expression, context))
                    continue;
                var principalOnly = IsPrincipalOnly(
                    context, entity, policy.Expression,
                    new HashSet<Policy>(Poly.Interpretation.ReferenceEqualityComparer.Instance));
                var readsThis = ReadsThis(
                    context, entity, policy.Expression,
                    new HashSet<Policy>(Poly.Interpretation.ReferenceEqualityComparer.Instance));
                var kind = principalOnly ? ActorPolicyKind.PrincipalOnly : ActorPolicyKind.ResourceBased;
                policies.Add(new ActorPolicyAuthorization(
                    entity.Name,
                    policy.Name,
                    kind,
                    principalOnly ? null : entity.Name,
                    $"{domain.Name}.{entity.Name}.{policy.Name}",
                    principalOnly ? ActorAuthorizationMetadata.PrincipalEvaluatorPrefix + policy.Name : null,
                    readsThis));
            }
        }
        context.SetMetadata(domain, new ActorAuthorizationMetadata(policies));
        ReportQualifiedReferencesToThisReadingPolicies(context, domain, policies);
    }

    /// <summary>
    /// A qualified <c>require Actor.Policy</c> call site has only the caller actor, never a target
    /// record, so it may target only policies that read no <c>this</c> state. A qualified reference
    /// to a policy that reads the acted-on record (or an actor-entity policy that never reads
    /// <c>actor</c>) is refused with a positioned analysis error.
    /// </summary>
    private static void ReportQualifiedReferencesToThisReadingPolicies(
        AnalysisContext context, Domain domain, IReadOnlyList<ActorPolicyAuthorization> policies) {
        var entities = domain.Types.OfType<Entity>()
            .GroupBy(entity => entity.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var visited = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        foreach (var entity in entities.Values) {
            foreach (var policy in entity.Policies
                .Concat(entity.Stages.SelectMany(stage => stage.Policies))
                .Concat(entity.Actions.SelectMany(action => action.Policies))
                .Concat(entity.Stages.SelectMany(stage => stage.Actions).SelectMany(action => action.Policies))) {
                foreach (var reference in QualifiedReferences(policy.Expression)) {
                    if (!visited.Add(reference))
                        continue;
                    if (!entities.TryGetValue(reference.EntityName, out var target)
                        || target.Actor is null
                        || !target.Policies.Any(candidate => !candidate.IsInlineGuard
                            && string.Equals(candidate.Name, reference.PolicyName, StringComparison.Ordinal)))
                        continue; // StructuralDomainAnalyzer already reports the target error.
                    if (context.Diagnostics.Any(diagnostic =>
                            diagnostic.Severity == DiagnosticSeverity.Error && ReferenceEquals(diagnostic.Node, reference)))
                        continue;
                    var classification = policies.FirstOrDefault(candidate =>
                        string.Equals(candidate.EntityName, reference.EntityName, StringComparison.Ordinal)
                        && string.Equals(candidate.PolicyName, reference.PolicyName, StringComparison.Ordinal));
                    if (classification is null) {
                        context.ReportError(reference,
                            $"Qualified policy '{reference.EntityName}.{reference.PolicyName}' is not an actor policy: it never reads 'actor'. Qualified requires may target only policies that read 'actor'.",
                            DomainModelDiagnosticCodes.SemanticReferenceResolution);
                    }
                    else if (classification.ReadsThis) {
                        context.ReportError(reference,
                            $"Qualified policy '{reference.EntityName}.{reference.PolicyName}' reads 'this' (the acted-on record), which a qualified require has no target record for; use it as a local require on '{target.Name}' or read only 'actor'.",
                            DomainModelDiagnosticCodes.SemanticReferenceResolution);
                    }
                }
            }
        }
    }

    private static IEnumerable<QualifiedPolicyReference> QualifiedReferences(DomainExpression expression) {
        if (expression is QualifiedPolicyReference reference) {
            yield return reference;
            yield break;
        }
        foreach (var child in expression.Children.OfType<DomainExpression>())
            foreach (var nested in QualifiedReferences(child))
                yield return nested;
    }

    private static bool ReadsThis(
        AnalysisContext context, Entity owner, DomainExpression expression, HashSet<Policy> visiting) {
        switch (expression) {
            case Literal:
            case ActorReference:
            case ActorHasRole:
            case ParameterAccess:
            case QualifiedPolicyReference:
                return false;
            case PropertyAccess property: {
                if (context.GetMetadata<PolicyReferenceMetadata>(property) is { } reference) {
                    if (!visiting.Add(reference.Policy))
                        return false;
                    try {
                        return ReadsThis(context, reference.Owner, reference.Policy.Expression, visiting);
                    }
                    finally {
                        visiting.Remove(reference.Policy);
                    }
                }
                return true;
            }
            case MemberAccess member:
                return !ActorExpressionFacts.ContainsActorNode(member)
                    && ReadsThis(context, owner, member.Target, visiting);
            case RelationshipNavigation:
                return true;
            case OwnedAccess:
            case Exists:
            case NotExists:
            case AnyExpr:
            case AllExpr:
            case NoneExpr:
            case CountExpr:
            case SumExpr:
                return true;
            default:
                foreach (var child in expression.Children.OfType<DomainExpression>())
                    if (ReadsThis(context, owner, child, visiting))
                        return true;
                return false;
        }
    }

    private static bool IsPrincipalOnly(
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
                            context, reference.Owner,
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
                    ActorMemberKind.Claim => ActorIsPrincipalOnly(owner, context, metadata.ActorEntityName),
                    _ => false,
                };
            }
            case Comparison comparison:
                return IsPrincipalOnly(context, owner, comparison.Left, visiting)
                    && IsPrincipalOnly(context, owner, comparison.Right, visiting);
            case And and:
                return IsPrincipalOnly(context, owner, and.Left, visiting)
                    && IsPrincipalOnly(context, owner, and.Right, visiting);
            case Or or:
                return IsPrincipalOnly(context, owner, or.Left, visiting)
                    && IsPrincipalOnly(context, owner, or.Right, visiting);
            case Not not:
                return IsPrincipalOnly(context, owner, not.Operand, visiting);
            case Add add:
                return IsPrincipalOnly(context, owner, add.Left, visiting)
                    && IsPrincipalOnly(context, owner, add.Right, visiting);
            case Subtract subtract:
                return IsPrincipalOnly(context, owner, subtract.Left, visiting)
                    && IsPrincipalOnly(context, owner, subtract.Right, visiting);
            case Multiply multiply:
                return IsPrincipalOnly(context, owner, multiply.Left, visiting)
                    && IsPrincipalOnly(context, owner, multiply.Right, visiting);
            case Divide divide:
                return IsPrincipalOnly(context, owner, divide.Left, visiting)
                    && IsPrincipalOnly(context, owner, divide.Right, visiting);
            case Negate negate:
                return IsPrincipalOnly(context, owner, negate.Operand, visiting);
            default:
                return false;
        }
    }

    private static bool ActorIsPrincipalOnly(Entity owner, AnalysisContext context, string? actorEntityName) {
        if (actorEntityName is null || context.GetTypeLookup()?.Domain is not { } domain)
            return false;
        var actorEntity = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
            string.Equals(entity.Name, actorEntityName, StringComparison.Ordinal));
        if (actorEntity?.Actor is not { } actor)
            return false;
        return actor.ClassifyStorage(actorEntity, ActorMetadata.IsReferencedAsEntity(actorEntity, domain))
            == ActorStorageMode.PrincipalOnly;
    }
}
