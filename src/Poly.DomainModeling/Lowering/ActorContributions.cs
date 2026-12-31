using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Runtime.Support;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Emits the contributed <c>principal</c> and resolved-actor parameters referenced by the lowered
/// actor expressions (#1504 slice 3). Threading through callers is ContributedMethods' one rule.
/// </summary>
internal static class ActorContributions {
    public static IReadOnlyList<MethodContribution> For(
        IReadOnlyList<TypeDefinitionNode> module, Poly.DomainModeling.Ontology.Domain domain) {
        var contributions = new List<MethodContribution>();
        foreach (var type in module) {
            foreach (var method in type.Methods ?? []) {
                if (method.Body is null)
                    continue;
                var authoredPrincipal = (method.Parameters ?? []).Any(static parameter =>
                    string.Equals(parameter.Name, ActorRuntimeNames.PrincipalParameter, StringComparison.Ordinal)
                    && !RuntimeSupport.IsPrincipal(parameter.TypeReference));
                var principal = false;
                var actors = new HashSet<string>(StringComparer.Ordinal);
                Collect(method.Body, ref principal, actors, authoredPrincipal);
                if (!principal && actors.Count == 0)
                    continue;
                var parameters = new List<ContributedParameter>();
                if (principal)
                    parameters.Add(new ContributedParameter(
                        ActorRuntimeNames.PrincipalParameter,
                        new OptionalTypeReference(new NamedTypeReference("Principal", "Poly.Runtime")),
                        ThreadToCallers: true));
                foreach (var actor in actors.OrderBy(static name => name, StringComparer.Ordinal))
                    parameters.Add(new ContributedParameter(
                        ActorRuntimeNames.ActorParameter(actor),
                        new OptionalTypeReference(new NamedTypeReference(actor)),
                        ThreadToCallers: true));
                contributions.Add(new MethodContribution(
                    "core.actor",
                    type.Name,
                    method.Name,
                    ContributionPlacement.Start,
                    parameters,
                    Provenance: $"{type.Name}.{method.Name} actor expression"));
            }
        }
        return contributions;
    }

    private static void Collect(Node node, ref bool principal, HashSet<string> actors, bool authoredPrincipal) {
        if (node is Parameter parameter) {
            if (string.Equals(parameter.Name, ActorRuntimeNames.PrincipalParameter, StringComparison.Ordinal)) {
                if (!authoredPrincipal)
                    principal = true;
            }
            else if (ActorRuntimeNames.TryActorEntity(parameter.Name, out var actor))
                actors.Add(actor);
        }
        foreach (var child in node.Children)
            Collect(child, ref principal, actors, authoredPrincipal);
    }
}
