namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// A <c>with</c> expression: <c>target with { Name = value, ... }</c>. It clones a record value
/// and assigns its initializable members; analysis types it as the target's type and checks each
/// member is a writable record member.
/// </summary>
/// <param name="Target">The record expression to copy.</param>
/// <param name="Assignments">The member assignments applied to the copy, in source order.</param>
public sealed record WithExpression(Node Target, IReadOnlyList<WithMemberAssignment> Assignments) : Expression {
    public override IEnumerable<Node> Children {
        get {
            yield return Target;
            foreach (var assignment in Assignments)
                yield return assignment.Value;
        }
    }

    public override string ToString() =>
        $"{Target} with {{ {string.Join(", ", Assignments.Select(a => $"{a.Name} = {a.Value}"))} }}";
}

/// <summary>One member initializer of a <see cref="WithExpression"/>.</summary>
/// <param name="Name">The member name.</param>
/// <param name="Value">The value assigned to the cloned record's member.</param>
public sealed record WithMemberAssignment(string Name, Node Value);
