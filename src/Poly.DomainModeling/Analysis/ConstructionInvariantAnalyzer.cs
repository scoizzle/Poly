using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// #1649: a workspace entity policy in a construction-invariant shape that the <c>Create</c>
/// factory cannot soundly evaluate is refused at analysis instead of being silently skipped.
/// The diagnostic is positioned on the policy and names the unsupported read.
/// </summary>
internal sealed class ConstructionInvariantAnalyzer : INodeAnalyzer {
    public const string Id = "DomainConstructionInvariant";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(DomainCatalogMetadata), typeof(EntityStructureMetadata), typeof(CrossDomainMemberReadMetadata), typeof(PolicyReferenceMetadata), typeof(DirectRelationshipMetadata)];
    public IReadOnlyList<Type> Produces => [];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is not Domain domain)
            return;
        if (!DomainAccess.WorkspaceDomainApi(domain))
            return;
        var lookup = context.GetTypeLookup(domain);
        if (lookup is null)
            return;
        foreach (var entity in lookup.Entities) {
            var structure = context.GetStructure(entity);
            if (structure is null)
                continue;
            foreach (var policy in entity.Policies) {
                var classification = ConstructionInvariantFacts.Classify(
                    entity, structure, policy, DirectRelationshipFacts.GetProperties(lookup.Domain, entity, context));
                if (classification.UnsupportedReason is not { } reason)
                    continue;
                context.ReportError(
                    policy,
                    $"Policy '{policy.Name}' on entity '{entity.Name}' has a construction-invariant shape "
                    + $"but {reason}, so Create cannot enforce it soundly. Keep it as an action predicate "
                    + "or express the construction invariant over the entity's own scalar inputs and "
                    + "constructor-supplied to-one references.",
                    DomainModelDiagnosticCodes.UnsupportedConstructionInvariant);
            }
            var reported = new HashSet<Node>(ReferenceEqualityComparer.Instance);
            foreach (var stage in entity.Stages) {
                foreach (var policy in stage.Policies) {
                    if (FindCrossDomainRead(context, policy.Expression, new HashSet<Policy>()) is { } read)
                        ReportInvariantCrossDomainRead(context, read, reported,
                            $"Stage policy '{policy.Name}' on entity '{entity.Name}' is checked by Create and reads a cross-domain member");
                }
            }
            foreach (var policy in entity.Policies) {
                var classification = ConstructionInvariantFacts.Classify(
                    entity, structure, policy, DirectRelationshipFacts.GetProperties(lookup.Domain, entity, context));
                if (!classification.IsInvariant)
                    continue;
                if (FindCrossDomainRead(context, policy.Expression, new HashSet<Policy>()) is { } read)
                    ReportInvariantCrossDomainRead(context, read, reported,
                        $"Construction-invariant policy '{policy.Name}' on entity '{entity.Name}' is enforced by Create and reads a cross-domain member");
            }
        }
    }

    private static void ReportInvariantCrossDomainRead(
        AnalysisContext context, Node node, HashSet<Node> reported, string prefix) {
        if (!reported.Add(node))
            return;
        context.ReportError(
            node,
            $"{prefix}. Cross-domain access needs a threaded access port and async host call, which Create does not carry; keep cross-domain reads in an action body or action-level guard instead.",
            DomainModelDiagnosticCodes.CrossDomainAccess);
    }

    private static Node? FindCrossDomainRead(
        AnalysisContext context, DomainExpression expression, HashSet<Policy> visited) {
        foreach (var node in Walk(expression)) {
            if (node is DomainExpression candidate
                && context.GetMetadata<CrossDomainMemberReadMetadata>(candidate) is not null)
                return candidate;
        }
        foreach (var node in Walk(expression)) {
            if (node is PropertyAccess property
                && context.GetMetadata<PolicyReferenceMetadata>(property) is { } reference
                && visited.Add(reference.Policy)
                && FindCrossDomainRead(context, reference.Policy.Expression, visited) is { } nested)
                return nested;
        }
        return null;
    }

    private static IEnumerable<Node> Walk(Node node) {
        yield return node;
        foreach (var child in node.Children) {
            if (child is null)
                continue;
            foreach (var descendant in Walk(child))
                yield return descendant;
        }
    }
}
