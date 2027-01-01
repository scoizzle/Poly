using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>Whether a domain's generated host maps an operation principal (#1504).</summary>
public static class ActorHostFacts {
    /// <summary>
    /// True when the domain declares an actor, or produces an in-process subscription hook whose
    /// consumer handler reads <c>actor</c> (slice 7): its operations then carry the caller's
    /// principal, so its host authenticates and maps it even without an actor of its own.
    /// </summary>
    public static bool NeedsPrincipal(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        return domain.Types.OfType<Entity>().Any(entity => entity.Actor is not null)
            || RuntimeAnalysisCache.Session(domain).Options.SubscriptionHooks.Any(hook =>
                hook.CarriesPrincipal
                && string.Equals(hook.ProducerDomainName, domain.Name, StringComparison.Ordinal));
    }
}
