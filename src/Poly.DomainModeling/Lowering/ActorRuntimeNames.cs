namespace Poly.DomainModeling.Lowering;

/// <summary>The contributed parameter names the actor expression lowering refers to (#1504).</summary>
internal static class ActorRuntimeNames {
    /// <summary>The contributed host principal parameter: a reserved generated name, so no authored parameter can shadow it.</summary>
    public const string PrincipalParameter = "__principal";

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
