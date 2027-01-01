using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

namespace Poly.Extensions.Product;

/// <summary>
/// Model-derived authorization facts for generated realtime hubs (#1504 slice 6b): whether a hub
/// uses actor policies, the stable authorization policy names and the D7 model failure codes for
/// hub-level, subscribe/unsubscribe and presence requirements.
/// </summary>
public static class HubAuthorizationFacts {
    /// <summary>True when the hub declares any principal-only actor policy requirement.</summary>
    public static bool UsesActor(DomainHub hub) =>
        hub.Requires.Count > 0
        || hub.Subscriptions.Any(subscription => subscription.Requires.Count > 0)
        || hub.Presence is { Requires.Count: > 0 };

    /// <summary>The generated ASP.NET Core authorization policy name for a qualified actor policy.</summary>
    public static string PolicyName(Domain domain, QualifiedPolicyReference reference) =>
        $"{domain.Name}.{reference.EntityName}.{reference.PolicyName}";

    /// <summary>The model-derived D7 failure code for a qualified actor policy requirement at a hub element.</summary>
    public static string FailureCode(Domain domain, string elementPath, QualifiedPolicyReference reference) =>
        FailureCodes.Element(domain.Name, elementPath, $"{reference.EntityName}.{reference.PolicyName}");

    /// <summary>Auth policy names for a hub statement's requirements.</summary>
    public static IReadOnlyList<string> PolicyNames(Domain domain, IReadOnlyList<QualifiedPolicyReference> requires) =>
        [.. requires.Select(reference => PolicyName(domain, reference))];

    /// <summary>D7 model failure codes for a hub statement's requirements.</summary>
    public static IReadOnlyList<string> RequirementCodes(Domain domain, string elementPath, IReadOnlyList<QualifiedPolicyReference> requires) =>
        [.. requires.Select(reference => FailureCode(domain, elementPath, reference))];

    /// <summary>
    /// The connect/negotiate endpoint's 401 code: the first hub-level requirement's model code, or
    /// the hub's <c>Unauthenticated</c> code when authentication is required only by method policies.
    /// </summary>
    public static string ConnectUnauthenticatedCode(Domain domain, DomainHub hub) =>
        hub.Requires.Count > 0
            ? FailureCode(domain, hub.Name, hub.Requires[0])
            : FailureCodes.At(domain.Name, hub.Name, FailureKind.Unauthenticated);

    /// <summary>The connect/negotiate endpoint's 403 code, when a hub-level policy gates the connection.</summary>
    public static string? ConnectForbiddenCode(Domain domain, DomainHub hub) =>
        hub.Requires.Count > 0 ? FailureCode(domain, hub.Name, hub.Requires[0]) : null;
}
