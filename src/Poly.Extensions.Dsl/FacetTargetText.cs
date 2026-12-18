using Poly.DomainModeling.Meaning;

namespace Poly.Extensions.Dsl;

/// <summary>Neutral wording for the single facet target a resolver call site parses.</summary>
internal static class FacetTargetText {
    public static string Describe(FacetTargets target) => target switch {
        FacetTargets.DomainType => "a type",
        FacetTargets.Property => "a property",
        FacetTargets.EnumMember => "an enum member",
        _ => throw new UnreachableException($"Facet target '{target}' is not a single facet target."),
    };
}
