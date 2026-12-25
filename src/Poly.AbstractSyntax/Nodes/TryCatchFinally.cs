namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// Represents a try-catch-finally statement that handles exceptions.
/// </summary>
/// <remarks>
/// The try block is executed; if an exception occurs, it is matched against catch clauses.
/// The finally block (if present) is guaranteed to execute regardless of normal or exceptional completion.
/// At least one catch or finally clause must be present.
/// </remarks>
public sealed record TryCatchFinally(Node TryBlock, IReadOnlyList<CatchClause>? CatchClauses = null, Node? FinallyBlock = null) : Node {
    public override IEnumerable<Node> Children =>
        [TryBlock, .. (CatchClauses ?? []).SelectMany(c => c.Children), .. Present(FinallyBlock)];

    /// <inheritdoc />
    public override string ToString() {
        var catches = CatchClauses != null ? string.Join(" ", CatchClauses.Select(c => c.ToString())) : "";
        var finallyStr = FinallyBlock is not null ? $" finally {{ {FinallyBlock} }}" : "";
        return $"try {{ {TryBlock} }} {catches}{finallyStr}";
    }

}

/// <summary>
/// Represents a single catch clause in a try-catch-finally statement.
/// </summary>
/// <remarks>
/// A catch clause specifies the exception type to handle and the body to execute when an exception of that type is raised.
/// The optional variable name binds the caught exception for use within the body.
/// </remarks>
public sealed record CatchClause(Node? ExceptionType, string? VariableName, Node Body) {
    /// <summary>The optional <c>when</c> filter of a C# catch clause, or null when it has none.</summary>
    public Node? Filter { get; init; }

    /// <summary>The additional exception types a handler catches; each is caught by the same body after <see cref="ExceptionType"/>.</summary>
    public IReadOnlyList<Node>? AlsoCatches { get; init; }

    public IEnumerable<Node> Children =>
        [.. ExceptionType is null ? [] : new[] { ExceptionType }, .. Filter is null ? [] : new[] { Filter }, .. (AlsoCatches ?? []), Body];

    /// <inheritdoc />
    public override string ToString() {
        var types = new List<string>();
        if (ExceptionType is not null)
            types.Add(ExceptionType.ToString()!);
        if (AlsoCatches is not null)
            types.AddRange(AlsoCatches.Select(static type => type.ToString()!));
        var filterPart = Filter is not null ? $" when ({Filter})" : "";
        if (types.Count == 0 && VariableName is null)
            return $"catch{filterPart} {{ {Body} }}";
        var exceptionPart = types.Count > 0 ? string.Join(" or ", types) : "Exception";
        var varPart = VariableName is not null ? $" {VariableName}" : "";
        return $"catch ({exceptionPart}{varPart}){filterPart} {{ {Body} }}";
    }
}