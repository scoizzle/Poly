namespace Poly.AbstractSyntax;

/// <summary>
/// The one open extension point under the closed <see cref="Node"/> hierarchy: a module above
/// AbstractSyntax may derive its own node family from this record. Domain modeling's
/// <c>DomainObject</c> is such a family.
/// </summary>
public abstract record ExtensionNode : Node;
