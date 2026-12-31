using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>Bindings collected while a shared lowered-AST pattern matches. A failed branch rewinds them.</summary>
internal sealed class PatternBindings {
    private readonly Dictionary<string, Node> _values = new(StringComparer.Ordinal);
    private readonly List<string> _added = [];

    public int Mark() => _added.Count;

    public void Rewind(int mark) {
        for (var i = _added.Count - 1; i >= mark; i--) {
            _values.Remove(_added[i]);
            _added.RemoveAt(i);
        }
    }

    public bool Bind(string name, Node node) {
        if (_values.TryGetValue(name, out var existing))
            return ReferenceEquals(existing, node);
        _values.Add(name, node);
        _added.Add(name);
        return true;
    }

    public Node? Get(string name) => _values.GetValueOrDefault(name);

    public Node Require(string name) =>
        _values.TryGetValue(name, out var node) ? node : throw new InvalidOperationException($"Pattern binding '{name}' is absent.");
}

/// <summary>The facts a shared pattern sees around one candidate node: analysis facts, ancestors, and the predicate context.</summary>
internal sealed class PatternMatchContext(AnalysisContext analysis, IReadOnlyList<Node> ancestors, Node? parent) {
    public AnalysisContext Analysis { get; } = analysis;
    public IReadOnlyList<Node> Ancestors { get; } = ancestors;
    public Node? Parent { get; } = parent;
    public Action<Node, string>? UnknownNullability { get; init; }

    public ValueNullabilityMetadata? NullabilityOf(Node node) => Analysis.GetMetadata<ValueNullabilityMetadata>(node);

    public static bool IsNullLiteral(Node node) => node is Constant { Value: null };

    public PredicateContextKind? PredicateKind {
        get {
            foreach (var ancestor in Ancestors) {
                if (Analysis.GetMetadata<PredicateContextMetadata>(ancestor) is { } metadata)
                    return metadata.Kind;
            }
            return null;
        }
    }

    public Node? PredicateRoot {
        get {
            foreach (var ancestor in Ancestors) {
                if (Analysis.GetMetadata<PredicateContextMetadata>(ancestor) is not null)
                    return ancestor;
            }
            return null;
        }
    }

    public bool InsideMembership {
        get {
            foreach (var ancestor in Ancestors) {
                if (ancestor is MembershipTestNode)
                    return true;
            }
            return false;
        }
    }

    public void AddUnknown(Node node, string construct) => UnknownNullability?.Invoke(node, construct);
}

/// <summary>A data pattern over the shared lowered AST: node kinds, named child slots, wildcards and binders.</summary>
internal abstract record AstPattern {
    public bool Match(Node node, PatternMatchContext context, PatternBindings bindings) {
        var mark = bindings.Mark();
        if (MatchCore(node, context, bindings))
            return true;
        bindings.Rewind(mark);
        return false;
    }

    protected abstract bool MatchCore(Node node, PatternMatchContext context, PatternBindings bindings);
}

internal sealed record AnyPattern(string? Bind) : AstPattern {
    protected override bool MatchCore(Node node, PatternMatchContext context, PatternBindings bindings) =>
        Bind is null || bindings.Bind(Bind, node);
}

internal sealed record WherePattern(AstPattern Inner, Func<PatternMatchContext, PatternBindings, bool> Predicate) : AstPattern {
    protected override bool MatchCore(Node node, PatternMatchContext context, PatternBindings bindings) =>
        Inner.Match(node, context, bindings) && Predicate(context, bindings);
}

internal sealed record AlternativesPattern(IReadOnlyList<AstPattern> Alternatives) : AstPattern {
    protected override bool MatchCore(Node node, PatternMatchContext context, PatternBindings bindings) {
        foreach (var alternative in Alternatives) {
            var mark = bindings.Mark();
            if (alternative.Match(node, context, bindings))
                return true;
            bindings.Rewind(mark);
        }
        return false;
    }
}

internal sealed record NodeShapePattern<T>(
    string? Bind, Func<T, Node[]> Children, IReadOnlyList<AstPattern> Patterns) : AstPattern where T : Node {
    protected override bool MatchCore(Node node, PatternMatchContext context, PatternBindings bindings) {
        if (node is not T typed)
            return false;
        if (Bind is not null && !bindings.Bind(Bind, node))
            return false;
        var children = Children(typed);
        if (children.Length != Patterns.Count)
            return false;
        for (var i = 0; i < children.Length; i++) {
            if (!Patterns[i].Match(children[i], context, bindings))
                return false;
        }
        return true;
    }
}

internal sealed record PredicatePattern<T>(
    string? Bind, Func<T, bool> Predicate, Func<T, Node[]> Children, IReadOnlyList<AstPattern> Patterns) : AstPattern where T : Node {
    protected override bool MatchCore(Node node, PatternMatchContext context, PatternBindings bindings) {
        if (node is not T typed || !Predicate(typed))
            return false;
        if (Bind is not null && !bindings.Bind(Bind, node))
            return false;
        var children = Children(typed);
        if (children.Length != Patterns.Count)
            return false;
        for (var i = 0; i < children.Length; i++) {
            if (!Patterns[i].Match(children[i], context, bindings))
                return false;
        }
        return true;
    }
}

/// <summary>The declarative pattern constructors shared rules use. Shapes are data; matching is one engine.</summary>
internal static class AstPatterns {
    public static AstPattern Any { get; } = new AnyPattern(null);
    public static AstPattern Bind(string name) => new AnyPattern(name);
    public static AstPattern Where(this AstPattern inner, Func<PatternMatchContext, PatternBindings, bool> predicate) =>
        new WherePattern(inner, predicate);
    public static AstPattern OneOf(params AstPattern[] alternatives) => new AlternativesPattern(alternatives);

    public static AstPattern Not(AstPattern value) =>
        new NodeShapePattern<Not>(null, static node => [node.Value], [value]);

    public static AstPattern Equal(AstPattern left, AstPattern right) =>
        new NodeShapePattern<Equal>(null, static node => [node.LeftHandValue, node.RightHandValue], [left, right]);

    public static AstPattern NotEqual(AstPattern left, AstPattern right) =>
        new NodeShapePattern<NotEqual>(null, static node => [node.LeftHandValue, node.RightHandValue], [left, right]);

    public static AstPattern OrNode(AstPattern left, AstPattern right) =>
        new NodeShapePattern<Or>(null, static node => [node.LeftHandValue, node.RightHandValue], [left, right]);

    public static AstPattern AndNode(AstPattern left, AstPattern right) =>
        new NodeShapePattern<And>(null, static node => [node.LeftHandValue, node.RightHandValue], [left, right]);

    public static AstPattern NullLiteral { get; } = new PredicatePattern<Constant>(
        null, static constant => constant.Value is null, static _ => [], []);

    /// <summary>The lowered <c>IS NULL</c> primitive: the shared built-in call named IS NULL with one operand.</summary>
    public static AstPattern IsNull(AstPattern operand) =>
        new PredicatePattern<Invoke>(
            null,
            static invoke => invoke.Delegate is Member { MemberName: "IS NULL" } && invoke.Arguments.Length == 1,
            static invoke => [invoke.Arguments[0]],
            [operand]);

    public static IEnumerable<Node> Descendants(Node node) {
        var stack = new Stack<Node>();
        stack.Push(node);
        while (stack.TryPop(out var current)) {
            yield return current;
            foreach (var child in current.Children)
                stack.Push(child);
        }
    }

    /// <summary>Finds the first descendant (including <paramref name="root"/>) that matches <paramref name="pattern"/>.</summary>
    public static bool TryFind(Node root, AstPattern pattern, PatternMatchContext context, out PatternBindings bindings) {
        foreach (var node in Descendants(root)) {
            bindings = new PatternBindings();
            if (pattern.Match(node, context, bindings))
                return true;
        }
        bindings = new PatternBindings();
        return false;
    }
}
