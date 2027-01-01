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

    /// <summary>True for a named inline guard (<c>require StaleDraft: expectedRevision == revision</c>):
    /// <see cref="Name"/> is the authored guard name, used for its failure code and stable across edits.</summary>
    public bool HasAuthoredName { get; init; }

    /// <summary>The authored <c>or</c> message tail (#1982), or null for today's generated wording. On a policy
    /// reference (<c>require P or "…"</c>) it overrides the referenced policy's own message.</summary>
    public FailureMessage? Message { get; init; }

    public sealed override IEnumerable<Node> Children =>
        Message is { Arguments.Count: > 0 } message
            ? [Expression, .. message.Arguments.Select(static argument => argument.Value)]
            : [Expression];
}