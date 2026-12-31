namespace Poly.DomainModeling.Ontology;

/// <summary>
/// Export visibility of a domain member. One enum for every member kind.
/// Higher values are more visible: unmarked is private to the declaring domain,
/// <see cref="Internal"/> is visible to every domain compiled in the same family
/// (one <c>WorkspaceCompiler</c> workspace), and <see cref="Public"/> is externally
/// visible over libraries, contracts and transport.
/// </summary>
public enum Visibility {
    /// <summary>
    /// Visible inside the declaring domain only. Absent from every exported contract.
    /// The default for an unmarked declaration.
    /// </summary>
    Private = 0,

    /// <summary>
    /// Marked <c>internal</c>. Visible to sibling domains in the same family; absent from
    /// external contracts, libraries and transport.
    /// </summary>
    Internal = 50,

    /// <summary>
    /// Marked <c>public</c>. Belongs on the external contract and eligible for transport.
    /// </summary>
    Public = 100,
}
