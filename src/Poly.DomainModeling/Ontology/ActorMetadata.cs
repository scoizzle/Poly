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
    /// <summary>
    /// True when the actor declares stored state beyond its principal key and claims: another
    /// property, a navigation, a stage, or any effect (an assignment or transition needs a row).
    /// </summary>
    internal bool DeclaresProfile(Entity entity) {
        ArgumentNullException.ThrowIfNull(entity);
        foreach (var property in entity.Properties) {
            if (string.Equals(property.Name, PrincipalKeyProperty, StringComparison.Ordinal))
                continue;
            if (!ClaimProperties.Contains(property.Name, StringComparer.Ordinal))
                return true;
        }
        if (entity.Navigations.Count > 0 || entity.Stages.Count > 0)
            return true;
        if (entity.Actions.Any(static a => a.Effects.Count > 0)
            || entity.Stages.Any(static s => s.Actions.Any(static a => a.Effects.Count > 0)
                || s.OnEntryEffects.Count > 0 || s.OnExitEffects.Count > 0 || s.Subscriptions.Count > 0)
            || entity.Subscriptions.Count > 0)
            return true;
        return false;
    }

    /// <summary>
    /// Classifies the actor's storage mode: stored state makes it a profile actor, a referenced
    /// key-and-claims actor is a principal snapshot, and an unreferenced one is principal-only.
    /// </summary>
    public ActorStorageMode ClassifyStorage(Entity entity, bool referencedAsEntity) {
        ArgumentNullException.ThrowIfNull(entity);
        if (DeclaresProfile(entity))
            return ActorStorageMode.Profile;
        return referencedAsEntity ? ActorStorageMode.PrincipalSnapshot : ActorStorageMode.PrincipalOnly;
    }

    /// <summary>True when another entity references <paramref name="actor"/> as an entity (navigation or property type).</summary>
    public static bool IsReferencedAsEntity(Entity actor, Domain domain) {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(domain);
        foreach (var entity in domain.Types.OfType<Entity>()) {
            if (entity.Navigations.Any(n => string.Equals(n.Target.TypeName, actor.Name, StringComparison.Ordinal)))
                return true;
            if (entity.Properties.Any(p => string.Equals(p.Type.TypeName, actor.Name, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }
}
