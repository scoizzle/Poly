using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Ontology;

/// <summary>
/// Policies are used for validation, access control, and business rules. They can be attached at the
/// entity, stage, action, or property level. The rule logic is expressed using the unified
/// <see cref="DomainExpression"/> system.
/// </summary>
public sealed record Policy(
    string Name,
    DomainExpression Expression
) : DomainMember(Name) {
    /// <summary>
    /// True for an action-local <c>require</c> guard written inline (<c>require expectedRevision == revision</c>).
    /// Its expression is evaluated in the enclosing action's parameter scope and lowered inline into the action
    /// body; it is not a named policy method and is not addressable by name. <see cref="Name"/> is a unique
    /// internal placeholder for identity and never printed.
    /// </summary>
    public bool IsInlineGuard { get; init; }

    public sealed override IEnumerable<Node> Children => [Expression];
}