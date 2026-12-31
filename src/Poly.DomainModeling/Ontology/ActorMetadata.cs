namespace Poly.DomainModeling.Ontology;

/// <summary>
/// How an actor's identity and profile are stored (#1504).
/// </summary>
public enum ActorStorageMode {
    /// <summary>Key and claims only, never referenced as an entity: nothing is stored.</summary>
    PrincipalOnly,

    /// <summary>Declares profile fields: the actor gets a generated stored row.</summary>
    Profile,

    /// <summary>No declared profile fields, but referenced as an entity: a minimal principal-snapshot row is stored.</summary>
    PrincipalSnapshot,
}

/// <summary>
/// Actor metadata over an ordinary <see cref="Entity"/> (#1504): the principal key property and the
/// own properties that mirror host claims. Metadata only — no <c>NodeFacts</c> row and no lowering arm.
/// </summary>
public sealed record ActorMetadata(
    string PrincipalKeyProperty,
    IReadOnlyList<string> ClaimProperties
) : DomainObject {
    /// <summary>True when the actor declares any own property beyond its principal key and claims.</summary>
    public bool DeclaresProfile(Entity entity) {
        ArgumentNullException.ThrowIfNull(entity);
        foreach (var property in entity.Properties) {
            if (string.Equals(property.Name, PrincipalKeyProperty, StringComparison.Ordinal))
                continue;
            if (!ClaimProperties.Contains(property.Name, StringComparer.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Classifies the actor's storage mode: profile fields make it a stored profile actor, a
    /// referenced key-and-claims actor is a principal snapshot, and an unreferenced one is principal-only.
    /// </summary>
    public ActorStorageMode ClassifyStorage(Entity entity, bool referencedAsEntity) {
        ArgumentNullException.ThrowIfNull(entity);
        if (DeclaresProfile(entity))
            return ActorStorageMode.Profile;
        return referencedAsEntity ? ActorStorageMode.PrincipalSnapshot : ActorStorageMode.PrincipalOnly;
    }
}
