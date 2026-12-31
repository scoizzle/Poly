namespace Poly.DomainModeling.Runtime;

/// <summary>The outcome of resolving a host principal to an actor entity instance (#1504).</summary>
public enum ActorResolutionStatus {
    /// <summary>No principal was supplied; resolution never falls back to a default actor.</summary>
    NoPrincipal,

    /// <summary>Exactly one registered actor matched the principal key.</summary>
    Resolved,

    /// <summary>No registered actor matched the principal key.</summary>
    Missing,

    /// <summary>More than one registered actor matched the principal key; never first-match.</summary>
    Ambiguous,
}

/// <summary>
/// The result of resolving an actor from a principal. Only <see cref="ActorResolutionStatus.Resolved"/>
/// carries an instance; every other status fails closed.
/// </summary>
public sealed record ActorResolution(ActorResolutionStatus Status, ModuleInstance? Instance) {
    /// <summary>No principal was supplied.</summary>
    public static ActorResolution NoPrincipal { get; } = new(ActorResolutionStatus.NoPrincipal, null);

    /// <summary>No actor matched the principal key.</summary>
    public static ActorResolution Missing { get; } = new(ActorResolutionStatus.Missing, null);

    /// <summary>More than one actor matched the principal key.</summary>
    public static ActorResolution Ambiguous { get; } = new(ActorResolutionStatus.Ambiguous, null);

    /// <summary>Exactly one actor matched the principal key.</summary>
    public static ActorResolution Resolved(ModuleInstance instance) =>
        new(ActorResolutionStatus.Resolved, instance ?? throw new ArgumentNullException(nameof(instance)));

    /// <summary>True only when exactly one actor resolved.</summary>
    public bool IsResolved => Status == ActorResolutionStatus.Resolved;
}

/// <summary>
/// Everything a lookup needs to resolve a principal to one actor entity instance: the actor
/// type, its principal key property and the candidate instances registered on the host.
/// </summary>
public sealed record ActorResolutionRequest(
    Principal? Principal,
    string ActorEntityName,
    string PrincipalKeyProperty,
    IReadOnlyList<string> ClaimProperties,
    IReadOnlyList<ModuleInstance> Candidates);

/// <summary>
/// The host-overridable actor resolver seam (#1504 D3). The default compares the actor's
/// <see cref="ActorResolutionRequest.PrincipalKeyProperty"/> against <see cref="Principal.Id"/>
/// ordinally and fails closed on zero or multiple matches; a host may register its own.
/// </summary>
public interface IActorResolver {
    /// <summary>Resolves <paramref name="request"/>, never guessing between multiple matches.</summary>
    ActorResolution Resolve(ActorResolutionRequest request);
}

/// <summary>
/// The default actor resolver: ordinal equality on the actor's principal key property against
/// <see cref="Principal.Id"/>. Zero matches is <see cref="ActorResolutionStatus.Missing"/> and
/// more than one is <see cref="ActorResolutionStatus.Ambiguous"/>; it never returns a first match.
/// </summary>
public sealed class OrdinalKeyActorResolver : IActorResolver {
    /// <summary>The process-wide stateless default resolver.</summary>
    public static OrdinalKeyActorResolver Instance { get; } = new();

    /// <inheritdoc />
    public ActorResolution Resolve(ActorResolutionRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Principal is not { } principal)
            return ActorResolution.NoPrincipal;

        ModuleInstance? match = null;
        foreach (var candidate in request.Candidates) {
            if (!string.Equals(candidate.EntityName, request.ActorEntityName, StringComparison.Ordinal))
                continue;
            if (candidate.Bag.TryGetValue(request.PrincipalKeyProperty, out var raw)
                && raw is string key
                && string.Equals(key, principal.Id, StringComparison.Ordinal)) {
                if (match is not null)
                    return ActorResolution.Ambiguous;
                match = candidate;
            }
        }
        return match is null ? ActorResolution.Missing : ActorResolution.Resolved(match);
    }
}
