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
        }
    }
}
