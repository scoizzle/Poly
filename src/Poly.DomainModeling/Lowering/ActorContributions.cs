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
                var principal = false;
                var actors = new HashSet<string>(StringComparer.Ordinal);
                Collect(method.Body, ref principal, actors);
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

    /// <summary>
    /// A public method that threading gave a resolved-actor parameter (it runs a body that reads the
    /// actor, such as a subscriber or an entry effect, #1504 slice 7) exposes the host-internal actor
    /// type, so it is demoted exactly like a method whose own body reads the actor.
    /// </summary>
    public static IReadOnlyList<TypeDefinitionNode> DemoteThreadedActorSeams(
        IReadOnlyList<TypeDefinitionNode> module, Poly.DomainModeling.Ontology.Domain domain) {
        List<TypeDefinitionNode>? result = null;
        for (var typeIndex = 0; typeIndex < module.Count; typeIndex++) {
            var type = module[typeIndex];
            List<MethodDefinitionNode>? methods = null;
            var typeMethods = type.Methods ?? [];
            for (var methodIndex = 0; methodIndex < typeMethods.Count; methodIndex++) {
                var method = typeMethods[methodIndex];
                if (method.AccessModifier != Poly.Introspection.AccessModifier.Public || method.Parameters is not { Count: > 0 } parameters)
                    continue;
                var seamTypes = parameters
                    .Where(parameter => ActorRuntimeNames.TryActorEntity(parameter.Name, out _))
                    .Select(parameter => parameter.TypeReference)
                    .ToArray();
                if (seamTypes.Length == 0)
                    continue;
                var access = DomainAccess.Demote(method.AccessModifier, domain, seamTypes);
                if (access == method.AccessModifier)
                    continue;
                methods ??= [.. typeMethods];
                methods[methodIndex] = method with { AccessModifier = access };
            }
            if (methods is null)
                continue;
            result ??= [.. module];
            result[typeIndex] = type with { Methods = methods };
        }
        return result ?? module;
    }

    private static void Collect(Node node, ref bool principal, HashSet<string> actors) {
        if (node is Parameter parameter) {
            if (string.Equals(parameter.Name, ActorRuntimeNames.PrincipalParameter, StringComparison.Ordinal))
                principal = true;
            else if (ActorRuntimeNames.TryActorEntity(parameter.Name, out var actor))
                actors.Add(actor);
        }
        foreach (var child in node.Children)
            Collect(child, ref principal, actors);
    }
}
