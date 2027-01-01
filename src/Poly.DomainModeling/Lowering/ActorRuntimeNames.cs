using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

/// <summary>The contributed parameter names the actor expression lowering refers to (#1504).</summary>
internal static class ActorRuntimeNames {
    /// <summary>The contributed host principal parameter: a reserved generated name, so no authored parameter can shadow it.</summary>
    public const string PrincipalParameter = "__principal";

    /// <summary>
    /// A resolved actor handed to an ordinary slot (a create input, an action argument) as a value,
    /// not as the callee's threaded seam. Threading treats a bare seam argument at a contributed
    /// parameter's position as already threaded, so the value is wrapped and stays in its slot.
    /// </summary>
    internal static Node AsSlotValue(Node value) =>
        value is Parameter parameter && TryActorEntity(parameter.Name, out _)
            ? new NullForgiving(value)
            : value;

    /// <summary>The prefix of a contributed resolved-actor parameter, followed by the actor entity name.</summary>
    public const string ActorParameterPrefix = "__actor_";

    /// <summary>The contributed resolved-actor parameter name for <paramref name="actorEntityName"/>.</summary>
    public static string ActorParameter(string actorEntityName) => ActorParameterPrefix + actorEntityName;

    /// <summary>Decodes a contributed resolved-actor parameter name, or false for any other name.</summary>
    public static bool TryActorEntity(string parameterName, out string actorEntityName) {
        if (parameterName.StartsWith(ActorParameterPrefix, StringComparison.Ordinal)) {
            actorEntityName = parameterName[ActorParameterPrefix.Length..];
            return actorEntityName.Length > 0;
        }
        actorEntityName = "";
        return false;
    }
}
