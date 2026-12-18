namespace Poly.DomainModeling.Meaning;

/// <summary>
/// Where a registered facet syntax may appear. Facets are metadata on domain types and their
/// members only: a future front end adds a new target here only with a named consumer, never
/// action, stage or relationship facets up front.
/// </summary>
[Flags]
public enum FacetTargets {
    None = 0,
    DomainType = 1,
    Property = 2,
    EnumMember = 4,
    All = DomainType | Property | EnumMember,
}
