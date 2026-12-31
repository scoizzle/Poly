using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>What a lowered value's nullability is known to be in the analyzed source.</summary>
public enum ValueNullability {
    Unknown,
    Nullable,
    NotNull,
}

/// <summary>Where a nullability fact comes from, so language-neutral rules can distinguish columns and column-anchored variables from ordinary expressions.</summary>
public enum ValueNullabilityOrigin {
    Value,
    Column,
    ColumnVariable,
    NullHandled,
}

/// <summary>A front end's nullability fact for one lowered node. A missing fact means unknown.</summary>
public sealed record ValueNullabilityMetadata(ValueNullability Nullability, ValueNullabilityOrigin Origin) : IAnalysisMetadata {
    public ValueNullability Nullability { get; } = Nullability;
    public ValueNullabilityOrigin Origin { get; } = Origin;
}

/// <summary>The neutral context of a lowered condition: a data-shaping SQL filter (WHERE/JOIN ON), or a PL/SQL conditional branch.</summary>
public enum PredicateContextKind {
    Branch,
    SqlFilter,
}

/// <summary>Marks the root of a lowered condition with the predicate context its subexpressions inherit.</summary>
public sealed record PredicateContextMetadata(PredicateContextKind Kind) : IAnalysisMetadata {
    public PredicateContextKind Kind { get; } = Kind;
}

/// <summary>
/// A neutral analysis primitive for a membership test (<c>IN</c> / <c>NOT IN</c>): the operand(s), the list or
/// subquery items, the lowered comparison body that carries conversion sites, and an optional subquery filter.
/// Negation stays outside as the shared <see cref="Not"/> node, so the pattern sees membership plus negation.
/// </summary>
public sealed record MembershipTestNode : ExtensionNode {
    public MembershipTestNode(
        IReadOnlyList<Node> operands, IReadOnlyList<Node> items, Node body, bool isSubquery, Node? filter = null) {
        ArgumentNullException.ThrowIfNull(operands);
        ArgumentNullException.ThrowIfNull(items);
        Body = body ?? throw new ArgumentNullException(nameof(body));
        if (operands.Count == 0)
            throw new ArgumentException("A membership test has at least one operand.", nameof(operands));
        if (items.Count == 0)
            throw new ArgumentException("A membership test has at least one item.", nameof(items));
        Operands = Copy(operands);
        Items = Copy(items);
        IsSubquery = isSubquery;
        Filter = filter;
    }

    public IReadOnlyList<Node> Operands { get; }
    public IReadOnlyList<Node> Items { get; }
    /// <summary>The lowered comparison tree (OR of equalities, or the ANY marker) that carries conversion sites.</summary>
    public Node Body { get; }
    public bool IsSubquery { get; }
    /// <summary>For a subquery membership test, the lowered WHERE condition (when the subquery has one).</summary>
    public Node? Filter { get; }

    // Operands and items are reachable through Body; keep traversal single-entry so no node is visited twice.
    public override IEnumerable<Node> Children => [Body];

    public override string ToString() => $"{(IsSubquery ? "IN" : "IN-LIST")}({string.Join(", ", Items)})";

    private static IReadOnlyList<Node> Copy(IReadOnlyList<Node> nodes) {
        var copy = new Node[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
            copy[i] = nodes[i] ?? throw new ArgumentException("A membership node cannot contain null.", nameof(nodes));
        return copy;
    }
}

/// <summary>One site where null-trap analysis could not decide nullability and therefore failed closed.</summary>
public sealed record NullabilityCoverageSite(Node Node, string Construct, string Code);

/// <summary>The nullability sites a shared analysis could not decide, for the package ledger.</summary>
public sealed record NullabilityCoverageMetadata(IReadOnlyList<NullabilityCoverageSite> Sites) : IAnalysisMetadata {
    public IReadOnlyList<NullabilityCoverageSite> Sites { get; } = Sites ?? throw new ArgumentNullException(nameof(Sites));
}
