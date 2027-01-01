using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>Syntactic checks for the reserved actor expression root (#1504).</summary>
internal static class ActorExpressionFacts {
    /// <summary>
    /// True when <paramref name="expression"/> reads <c>actor</c> directly or through a named policy
    /// reference, so the enclosing guard uses the D7 actor failure kind and threading.
    /// </summary>
    public static bool UsesActor(
        DomainExpression expression, INodeMetadataProvider analysis, HashSet<Policy>? visiting = null) {
        if (ContainsActorNode(expression)
            || analysis.GetMetadata<ActorSelfPropertyMetadata>(expression) is not null)
            return true;
        if (expression is PropertyAccess property
            && analysis.GetMetadata<PolicyReferenceMetadata>(property) is { } reference) {
            visiting ??= new HashSet<Policy>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
            if (!visiting.Add(reference.Policy))
                return false;
            try {
                return UsesActor(reference.Policy.Expression, analysis, visiting);
            }
            finally {
                visiting.Remove(reference.Policy);
            }
        }
        foreach (var child in expression.Children.OfType<DomainExpression>()) {
            if (UsesActor(child, analysis, visiting))
                return true;
        }
        return false;
    }

    /// <summary>True when the expression contains an actor reference anywhere in its tree (no policy-following).</summary>
    public static bool ContainsActorNode(DomainExpression expression) {
        if (expression is ActorReference or ActorHasRole)
            return true;
        if (expression is MemberAccess member) {
            DomainExpression cursor = member.Target;
            while (cursor is MemberAccess nested)
                cursor = nested.Target;
            if (cursor is ActorReference)
                return true;
        }
        foreach (var child in expression.Children.OfType<DomainExpression>()) {
            if (ContainsActorNode(child))
                return true;
        }
        return false;
    }
}
