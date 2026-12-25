namespace Poly.AbstractSyntax.Nodes;

/// <summary>Represents a C# switch expression: <c>subject switch { pattern [when guard] => value, ... }</c>.</summary>
public sealed record SwitchExpression : Expression {
    public SwitchExpression(Node subject, IReadOnlyList<SwitchExpressionArm> arms) {
        Subject = subject ?? throw new ArgumentNullException(nameof(subject));
        Arms = arms ?? throw new ArgumentNullException(nameof(arms));
    }

    public Node Subject { get; }
    public IReadOnlyList<SwitchExpressionArm> Arms { get; }
    public override IEnumerable<Node> Children {
        get {
            yield return Subject;
            foreach (var arm in Arms) {
                yield return arm.Pattern;
                if (arm.Guard is not null)
                    yield return arm.Guard;
                yield return arm.Value;
            }
        }
    }
    public override string ToString() =>
        $"{Subject} switch {{ {string.Join(", ", Arms.Select(static arm => arm.ToString()))} }}";
}

/// <summary>One arm of a <see cref="SwitchExpression"/>.</summary>
public sealed record SwitchExpressionArm {
    public SwitchExpressionArm(Pattern pattern, Node? guard, Node value) {
        Pattern = pattern ?? throw new ArgumentNullException(nameof(pattern));
        Guard = guard;
        Value = value ?? throw new ArgumentNullException(nameof(value));
    }

    public Pattern Pattern { get; }
    public Node? Guard { get; }
    public Node Value { get; }
    public override string ToString() =>
        $"{Pattern}{(Guard is null ? "" : $" when {Guard}")} => {Value}";
}
