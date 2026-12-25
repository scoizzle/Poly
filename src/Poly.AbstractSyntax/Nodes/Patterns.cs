namespace Poly.AbstractSyntax.Nodes;

/// <summary>The relational operator of a <see cref="RelationalPattern"/>.</summary>
public enum RelationalPatternOperator {
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual,
}

/// <summary>The logical combinator of a <see cref="LogicalPattern"/>.</summary>
public enum LogicalPatternKind {
    And,
    Or,
    Not,
}

/// <summary>
/// Base type for pattern nodes. A pattern tests a subject value supplied by its enclosing
/// <see cref="IsPattern"/>, <see cref="SwitchStatement"/> case, or <see cref="SwitchExpression"/> arm;
/// it is never a value expression on its own.
/// </summary>
public closed record Pattern : Node;

/// <summary>A pattern that matches any value, written <c>_</c>.</summary>
public sealed record DiscardPattern : Pattern {
    public override string ToString() => "_";
}

/// <summary>A constant pattern: matches when the subject equals <see cref="Value"/>.</summary>
public sealed record ConstantPattern : Pattern {
    public ConstantPattern(Node value) {
        Value = value ?? throw new ArgumentNullException(nameof(value));
    }

    public Node Value { get; }
    public override IEnumerable<Node> Children => [Value];
    public override string ToString() => Value.ToString() ?? "null";
}

/// <summary>A relational pattern: tests the subject against a constant with one relational operator.</summary>
public sealed record RelationalPattern : Pattern {
    public RelationalPattern(RelationalPatternOperator @operator, Node value) {
        Operator = @operator;
        Value = value ?? throw new ArgumentNullException(nameof(value));
    }

    public RelationalPatternOperator Operator { get; }
    public Node Value { get; }
    public override IEnumerable<Node> Children => [Value];
    public override string ToString() => $"{OperatorText(Operator)} {Value}";

    private static string OperatorText(RelationalPatternOperator op) => op switch {
        RelationalPatternOperator.LessThan => "<",
        RelationalPatternOperator.LessThanOrEqual => "<=",
        RelationalPatternOperator.GreaterThan => ">",
        RelationalPatternOperator.GreaterThanOrEqual => ">=",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Unknown relational pattern operator."),
    };
}

/// <summary>
/// A type or declaration pattern: matches when the subject is a <see cref="TargetTypeReference"/>
/// value, optionally binding it to <see cref="VariableName"/>.
/// </summary>
public sealed record TypePattern : Pattern {
    public TypePattern(Node targetTypeReference, string? variableName = null) {
        TargetTypeReference = targetTypeReference ?? throw new ArgumentNullException(nameof(targetTypeReference));
        VariableName = variableName;
    }

    public Node TargetTypeReference { get; }
    public string? VariableName { get; }
    public override IEnumerable<Node> Children => [TargetTypeReference];
    public override string ToString() => VariableName is { Length: > 0 } name
        ? $"{TargetTypeReference} {name}"
        : TargetTypeReference.ToString() ?? "type";
}

/// <summary>A declaration pattern written <c>var name</c>: matches any value and binds it.</summary>
public sealed record VarPattern : Pattern {
    public VarPattern(string variableName) {
        if (string.IsNullOrWhiteSpace(variableName))
            throw new ArgumentException("A var pattern requires a variable name.", nameof(variableName));
        VariableName = variableName;
    }

    public string VariableName { get; }
    public override string ToString() => $"var {VariableName}";
}

/// <summary>A logical pattern: <c>and</c> / <c>or</c> combine two patterns, <c>not</c> negates one.</summary>
public sealed record LogicalPattern : Pattern {
    public LogicalPattern(LogicalPatternKind kind, Pattern left, Pattern? right = null) {
        if (kind == LogicalPatternKind.Not && right is not null)
            throw new ArgumentException("A 'not' pattern takes one operand.", nameof(right));
        if (kind != LogicalPatternKind.Not && right is null)
            throw new ArgumentException($"A '{kind}' pattern takes two operands.", nameof(right));
        Kind = kind;
        Left = left ?? throw new ArgumentNullException(nameof(left));
        Right = right;
    }

    public LogicalPatternKind Kind { get; }
    public Pattern Left { get; }
    public Pattern? Right { get; }

    public override IEnumerable<Node> Children => Present(Left, Right);

    public override string ToString() => Kind == LogicalPatternKind.Not
        ? $"not {Left}"
        : $"{Left} {Kind.ToString().ToLowerInvariant()} {Right}";
}

/// <summary>One named member check inside a <see cref="PropertyPattern"/>.</summary>
public sealed record PatternProperty(string Name, Pattern Pattern) {
    public string Name { get; } = string.IsNullOrWhiteSpace(Name)
        ? throw new ArgumentException("A property pattern needs a member name.", nameof(Name))
        : Name;
    public Pattern Pattern { get; } = Pattern ?? throw new ArgumentNullException(nameof(Pattern));
    public override string ToString() => $"{Name}: {Pattern}";
}

/// <summary>
/// A property pattern: optionally tests the subject against <see cref="TargetTypeReference"/>,
/// checks each property against its subpattern, and optionally binds the subject to
/// <see cref="VariableName"/>.
/// </summary>
public sealed record PropertyPattern : Pattern {
    public PropertyPattern(
        Node? targetTypeReference,
        string? variableName,
        IReadOnlyList<PatternProperty> properties) {
        TargetTypeReference = targetTypeReference;
        VariableName = variableName;
        Properties = properties ?? throw new ArgumentNullException(nameof(properties));
    }

    public Node? TargetTypeReference { get; }
    public string? VariableName { get; }
    public IReadOnlyList<PatternProperty> Properties { get; }
    public override IEnumerable<Node> Children =>
        [.. Present(TargetTypeReference), .. Properties.Select(static property => property.Pattern)];
    public override string ToString() {
        var properties = string.Join(", ", Properties);
        var head = TargetTypeReference is not null ? $"{TargetTypeReference} " : "";
        var name = !string.IsNullOrEmpty(VariableName) ? " " + VariableName : "";
        return $"{head}{{ {properties} }}{name}";
    }
}

/// <summary>A slice pattern <c>..</c> inside a <see cref="ListPattern"/>, optionally binding the rest.</summary>
public sealed record SlicePattern : Pattern {
    public SlicePattern(string? variableName = null) => VariableName = variableName;
    public string? VariableName { get; }
    public override string ToString() => VariableName is { Length: > 0 } name ? $".. var {name}" : "..";
}

/// <summary>A list pattern over an array or other indexable sequence.</summary>
public sealed record ListPattern : Pattern {
    public ListPattern(IReadOnlyList<Pattern> elements) {
        Elements = elements ?? throw new ArgumentNullException(nameof(elements));
    }

    public IReadOnlyList<Pattern> Elements { get; }
    public override IEnumerable<Node> Children => Elements;
    public override string ToString() => $"[{string.Join(", ", Elements)}]";
}
