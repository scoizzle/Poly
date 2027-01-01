using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Ontology;

public abstract record DomainExpression : DomainObject {
    // Factory helpers for ergonomic construction (builders and tests)
    public static DomainExpression Property(string name) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return new PropertyAccess(name);
    }

    public static DomainExpression Parameter(string name) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return new ParameterAccess(name);
    }

    public static DomainExpression Literal(object? value, DomainTypeReference? typeHint = null) =>
        new Literal(value, typeHint);

    public static DomainExpression Owned(string ownedName, DomainExpression inner) {
        ArgumentException.ThrowIfNullOrEmpty(ownedName);
        return new OwnedAccess(ownedName, inner);
    }

    public static DomainExpression Exists(DomainExpression target) =>
        new Exists(target);

    public static DomainExpression NotExists(DomainExpression target) =>
        new NotExists(target);

    public static DomainExpression Subtract(DomainExpression left, DomainExpression right) =>
        new Subtract(left, right);

    public static DomainExpression Add(DomainExpression left, DomainExpression right) =>
        new Add(left, right);

    public static DomainExpression Multiply(DomainExpression left, DomainExpression right) =>
        new Multiply(left, right);

    public static DomainExpression Divide(DomainExpression left, DomainExpression right) =>
        new Divide(left, right);

    public static DomainExpression Negate(DomainExpression operand) =>
        new Negate(operand);

    /// <summary>The remainder of <paramref name="left"/> divided by <paramref name="right"/>, with C#'s sign rule: the result takes the dividend's sign.</summary>
    public static DomainExpression Modulo(DomainExpression left, DomainExpression right) =>
        new Modulo(left, right);

    public static DomainExpression Match(
        IReadOnlyList<MatchArm> arms, DomainExpression @else) =>
        new MatchExpr(arms, @else);
    public static DomainExpression Call(
        string functionName, IReadOnlyList<DomainExpression> arguments) {
        ArgumentException.ThrowIfNullOrEmpty(functionName);
        return new FunctionCall(functionName, arguments);
    }

    public static DomainExpression RelationshipNav(string relationshipName, DomainExpression targetProperty) {
        ArgumentException.ThrowIfNullOrEmpty(relationshipName);
        return new RelationshipNavigation(relationshipName, targetProperty);
    }

    // --- Collection quantifiers ---

    /// <summary>
    /// ∃ related matching body (Any).
    /// </summary>
    public static DomainExpression Any(string relationshipName, DomainExpression body) {
        ArgumentException.ThrowIfNullOrEmpty(relationshipName);
        return new AnyExpr(relationshipName, body);
    }

    /// <summary>
    /// ∀ related matching body (All).
    /// </summary>
    public static DomainExpression All(string relationshipName, DomainExpression body) {
        ArgumentException.ThrowIfNullOrEmpty(relationshipName);
        return new AllExpr(relationshipName, body);
    }

    /// <summary>
    /// ¬any — no related entity matches body.
    /// </summary>
    public static DomainExpression None(string relationshipName, DomainExpression body) {
        ArgumentException.ThrowIfNullOrEmpty(relationshipName);
        return new NoneExpr(relationshipName, body);
    }

    /// <summary>
    /// Count of related entities, optionally filtered by body.
    /// Produces a numeric value usable in comparisons.
    /// </summary>
    public static DomainExpression Count(string relationshipName, DomainExpression? body) {
        ArgumentException.ThrowIfNullOrEmpty(relationshipName);
        return new CountExpr(relationshipName, body);
    }

    /// <summary>
    /// Sum of a related property across the relationship.
    /// Produces a numeric value usable in comparisons.
    /// </summary>
    public static DomainExpression Sum(string relationshipName, string propertyName) {
        ArgumentException.ThrowIfNullOrEmpty(relationshipName);
        ArgumentException.ThrowIfNullOrEmpty(propertyName);
        return new SumExpr(relationshipName, propertyName);
    }

    public static DomainExpression And(DomainExpression left, DomainExpression right) =>
        new And(left, right);

    public static DomainExpression Or(DomainExpression left, DomainExpression right) =>
        new Or(left, right);

    public static DomainExpression Not(DomainExpression operand) =>
        new Not(operand);

    // --- Comparison operators ---

    public static DomainExpression Equal(DomainExpression left, DomainExpression right) =>
        new Comparison(left, right, ComparisonKind.Equal);

    public static DomainExpression NotEqual(DomainExpression left, DomainExpression right) =>
        new Comparison(left, right, ComparisonKind.NotEqual);

    public static DomainExpression LessThan(DomainExpression left, DomainExpression right) =>
        new Comparison(left, right, ComparisonKind.LessThan);

    public static DomainExpression LessThanOrEqual(DomainExpression left, DomainExpression right) =>
        new Comparison(left, right, ComparisonKind.LessThanOrEqual);

    public static DomainExpression GreaterThan(DomainExpression left, DomainExpression right) =>
        new Comparison(left, right, ComparisonKind.GreaterThan);

    public static DomainExpression GreaterThanOrEqual(DomainExpression left, DomainExpression right) =>
        new Comparison(left, right, ComparisonKind.GreaterThanOrEqual);

    /// <summary>
    /// Rebuilds this node with rewritten children. Leaves return <c>this</c>.
    /// Library composites override so core rewrite does not name pack types.
    /// </summary>
    public virtual DomainExpression MapChildren(Func<DomainExpression, DomainExpression> map) => this;
}

// === Concrete nodes (deliberately small set) ===

/// <summary>
/// References a property on the current subject entity.
/// </summary>
public sealed record PropertyAccess(string Name) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [];
}

/// <summary>
/// References a parameter passed to the current action.
/// </summary>
public sealed record ParameterAccess(string Name) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [];
}

/// <summary>
/// The reserved <c>actor</c> expression root (#1504 D4): the resolved actor entity reference.
/// It is host context, never an entity property; analysis infers its actor entity type from
/// context and lowering compares it by actor key.
/// </summary>
public sealed record ActorReference() : DomainExpression {
    public sealed override IEnumerable<Node> Children => [];
    public override DomainExpression MapChildren(Func<DomainExpression, DomainExpression> map) => this;
}

/// <summary>
/// <c>actor has role "X"</c> (#1504 D4): reads the host principal's roles, never a stored row.
/// </summary>
public sealed record ActorHasRole(string Role) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [];
    public override DomainExpression MapChildren(Func<DomainExpression, DomainExpression> map) => this;
}

/// <summary>
/// A qualified reference to an entity-level actor policy, <c>Employee.Warehouse</c>
/// (#1504 D5/slice 5). It appears only as a <c>require</c> guard; analysis resolves the
/// target actor entity and policy, and lowering evaluates that policy against the resolved
/// actor or the principal for a principal-only policy.
/// </summary>
public sealed record QualifiedPolicyReference(string EntityName, string PolicyName) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [];
    public override DomainExpression MapChildren(Func<DomainExpression, DomainExpression> map) => this;
    public override string ToString() => $"{EntityName}.{PolicyName}";
}

/// <summary>
/// Reads a member of a value (for example a bound event payload parameter:
/// <c>request.completed</c>). The target lowers in the enclosing scope; the member is
/// a declared property of the target value type.
/// </summary>
public sealed record MemberAccess(DomainExpression Target, string MemberName) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Target];
    public sealed override DomainExpression MapChildren(Func<DomainExpression, DomainExpression> map) =>
        this with { Target = map(Target) };
    public override string ToString() => $"{Target}.{MemberName}";
}

/// <summary>
/// A literal constant value. An optional <see cref="TypeHint"/> can be provided to guide analyzers.
/// </summary>
public sealed record Literal(
    object? Value,
    DomainTypeReference? TypeHint = null
) : DomainExpression {
    /// <summary>The source line a front end supplied, or 0 when none.</summary>
    public int Line => Location?.Line ?? 0;

    /// <summary>The source column a front end supplied, or 0 when none.</summary>
    public int Col => Location?.Column ?? 0;

    public sealed override IEnumerable<Node> Children => TypeHint is not null ? [TypeHint] : [];
}

/// <summary>
/// A duration amount and unit spelling with no library meaning. Resolve claims it.
/// </summary>
public sealed record UnresolvedDuration(long Amount, string Unit) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [];
}

/// <summary>
/// Navigates into an owned structure (document / composite value) on the current entity.
/// </summary>
public sealed record OwnedAccess(
    string OwnedName,
    DomainExpression Inner
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Inner];
}

/// <summary>
/// Checks whether the target expression resolves to an existing value (commonly used for owned documents).
/// </summary>
public sealed record Exists(DomainExpression Target) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Target];
}

/// <summary>
/// Checks whether the target expression does not resolve to an existing value.
/// </summary>
public sealed record NotExists(DomainExpression Target) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Target];
}

public sealed record Subtract(
    DomainExpression Left,
    DomainExpression Right
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Left, Right];
}

public sealed record Add(
    DomainExpression Left,
    DomainExpression Right
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Left, Right];
}

public sealed record Multiply(
    DomainExpression Left,
    DomainExpression Right
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Left, Right];
}

public sealed record Divide(
    DomainExpression Left,
    DomainExpression Right
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Left, Right];
}

/// <summary>
/// Unary minus: the arithmetic negation of one operand (<c>-3</c>, <c>-Balance</c>). The operand is a
/// Number, a Decimal or a Duration; analysis refuses any other operand. Binding is C#'s: tighter than
/// <c>*</c> and <c>/</c>, looser than a primary, so <c>-2 * 3</c> is <c>(-2) * 3</c>.
/// </summary>
public sealed record Negate(DomainExpression Operand) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Operand];
}

/// <summary>
/// The remainder of <see cref="Left"/> divided by <see cref="Right"/>: C#'s <c>%</c>. It takes the
/// dividend's sign (<c>-10 % 7</c> is <c>-3</c>), and a zero divisor is not diagnosed yet (#502).
/// </summary>
public sealed record Modulo(
    DomainExpression Left,
    DomainExpression Right
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Left, Right];
}

/// <summary>One <c>condition -&gt; value</c> arm of a <see cref="MatchExpr"/>.</summary>
public sealed record MatchArm(DomainExpression Condition, DomainExpression Value);

/// <summary>
/// Expression-level branching (#409): <c>match { cond -&gt; value, ..., else -&gt; value }</c>. A guard
/// chain with no scrutinee: the first arm whose condition holds supplies the value, otherwise
/// <see cref="Else"/> does. <c>else</c> is required, so a match is always total. Arms are
/// expressions, never effects. <see cref="Node.Location"/> places diagnostics at the <c>match</c> keyword
/// when a front end supplied one.
/// </summary>
public sealed record MatchExpr(
    IReadOnlyList<MatchArm> Arms,
    DomainExpression Else
) : DomainExpression {
    /// <summary>The source line a front end supplied, or 0 when none.</summary>
    public int Line => Location?.Line ?? 0;

    /// <summary>The source column a front end supplied, or 0 when none.</summary>
    public int Col => Location?.Column ?? 0;

    public sealed override IEnumerable<Node> Children =>
        [.. Arms.SelectMany(a => new Node[] { a.Condition, a.Value }), Else];

    public override DomainExpression MapChildren(Func<DomainExpression, DomainExpression> map) =>
        this with {
            Id = Id,
            Arms = Arms.Select(a => new MatchArm(map(a.Condition), map(a.Value))).ToList(),
            Else = map(Else),
        };
}

/// <summary>
/// A call to a declared <see cref="DomainFunction"/>: <c>Name(arg, …)</c>. The name resolves against
/// <c>Domain.Functions</c> in analysis (unknown name, arity, argument types, recursion), and lowering
/// binds each argument to the function's parameter and lowers the body there. <see cref="Node.Location"/>
/// places diagnostics at the call when a front end supplied one.
/// </summary>
public sealed record FunctionCall(
    string Name,
    IReadOnlyList<DomainExpression> Arguments
) : DomainExpression {
    /// <summary>The source line a front end supplied, or 0 when none.</summary>
    public int Line => Location?.Line ?? 0;

    /// <summary>The source column a front end supplied, or 0 when none.</summary>
    public int Col => Location?.Column ?? 0;

    public sealed override IEnumerable<Node> Children => Arguments;

    public override DomainExpression MapChildren(Func<DomainExpression, DomainExpression> map) =>
        this with { Id = Id, Arguments = Arguments.Select(map).ToList() };
}

public sealed record RelationshipNavigation(
    string RelationshipName,
    DomainExpression TargetProperty
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [TargetProperty];
}

// ── Collection quantifiers ─────────────────────────────

/// <summary>
/// Collection quantifier: true if <b>any</b> related entity matches <see cref="Body"/>.
/// </summary>
public sealed record AnyExpr(
    string RelationshipName,
    DomainExpression Body
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Body];
}

/// <summary>
/// Collection quantifier: true if <b>all</b> related entities match <see cref="Body"/>.
/// </summary>
public sealed record AllExpr(
    string RelationshipName,
    DomainExpression Body
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Body];
}

/// <summary>
/// Collection quantifier: true if <b>no</b> related entity matches <see cref="Body"/>.
/// </summary>
public sealed record NoneExpr(
    string RelationshipName,
    DomainExpression Body
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Body];
}

/// <summary>
/// Collection quantifier: count of related entities, optionally filtered by <see cref="Body"/>.
/// Produces a numeric value usable in comparisons.
/// </summary>
public sealed record CountExpr(
    string RelationshipName,
    DomainExpression? Body
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => Body is not null ? [Body] : [];
}

/// <summary>
/// Collection aggregate: sum of <see cref="PropertyName"/> across related entities.
/// Produces a numeric value usable in comparisons.
/// </summary>
public sealed record SumExpr(
    string RelationshipName,
    string PropertyName
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [];
}

public enum ComparisonKind { Equal, NotEqual, LessThan, LessThanOrEqual, GreaterThan, GreaterThanOrEqual }

public sealed record Comparison(
    DomainExpression Left,
    DomainExpression Right,
    ComparisonKind Kind
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Left, Right];
}

// Logical composition nodes

/// <summary>
/// Logical conjunction (AND) of two expressions.
/// </summary>
public sealed record And(
    DomainExpression Left,
    DomainExpression Right
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Left, Right];
}

/// <summary>
/// Logical disjunction (OR) of two expressions.
/// </summary>
public sealed record Or(
    DomainExpression Left,
    DomainExpression Right
) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Left, Right];
}

/// <summary>
/// Logical negation (NOT) of an expression.
/// </summary>
public sealed record Not(DomainExpression Operand) : DomainExpression {
    public sealed override IEnumerable<Node> Children => [Operand];
}