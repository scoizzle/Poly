using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation.Analysis.Semantics;

internal sealed record NullTrapVerdict(FailurePathSeverity Severity, string Message);

internal sealed record NullTrapRule(
    FailurePathKind Kind, string Site, string Category, string Code,
    AstPattern Pattern,
    Func<PatternMatchContext, Node, PatternBindings, NullTrapVerdict?> Evaluate);

/// <summary>
/// The shared NULL-trap rules: declarative patterns over the lowered shared primitive AST plus fact
/// constraints (resolved nullability metadata, predicate context, null handling). No language-private walk.
/// </summary>
internal static class NullTrapRules {
    public const string UnknownNullabilityCode = "nullability-unknown";
    public const string NullabilityConstruct = "sql-nullability";

    private const string SubquerySite = "plsql.sql.not-in-subquery";
    private const string ListSite = "plsql.sql.not-in-list";
    private const string ColumnComparisonSite = "plsql.sql.nullable-column-comparison";
    private const string NullLiteralComparisonSite = "plsql.sql.null-literal-comparison";
    private const string VariableComparisonSite = "plsql.if.nullable-variable-comparison";
    private const string Category = "plsql.null-trap";

    private static readonly AstPattern MembershipSubquery = AstPatterns.Bind("membership").Where(
        static (_, bindings) => bindings.Get("membership") is MembershipTestNode { IsSubquery: true });
    private static readonly AstPattern MembershipList = AstPatterns.Bind("membership").Where(
        static (_, bindings) => bindings.Get("membership") is MembershipTestNode { IsSubquery: false });

    private static readonly AstPattern ComparisonOperands =
        AstPatterns.OneOf(
            AstPatterns.Equal(AstPatterns.Bind("left"), AstPatterns.Bind("right")),
            AstPatterns.NotEqual(AstPatterns.Bind("left"), AstPatterns.Bind("right")));

    private static readonly AstPattern NegatedComparison =
        AstPatterns.Not(AstPatterns.Equal(AstPatterns.Bind("left"), AstPatterns.Bind("right")));

    private static readonly AstPattern CandidateComparison =
        AstPatterns.OneOf(ComparisonOperands, NegatedComparison);

    private static readonly AstPattern CandidateVariableComparison =
        AstPatterns.OneOf(
            AstPatterns.NotEqual(AstPatterns.Bind("left"), AstPatterns.Bind("right")),
            NegatedComparison);

    public static IReadOnlyList<NullTrapRule> All { get; } = [
        new(FailurePathKind.NullNotInSubquery, SubquerySite, Category, "FLP0006",
            AstPatterns.Not(MembershipSubquery), EvaluateNotInSubquery),
        new(FailurePathKind.NullNotInList, ListSite, Category, "FLP0007",
            AstPatterns.Not(MembershipList), EvaluateNotInList),
        new(FailurePathKind.NullableColumnComparison, ColumnComparisonSite, Category, "FLP0008",
            CandidateComparison, EvaluateNullableColumnComparison),
        new(FailurePathKind.NullLiteralComparison, NullLiteralComparisonSite, Category, "FLP0009",
            ComparisonOperands, EvaluateNullLiteralComparison),
        new(FailurePathKind.NullableVariableComparison, VariableComparisonSite, Category, "FLP0010",
            CandidateVariableComparison, EvaluateNullableVariableComparison),
    ];

    private static NullTrapVerdict? EvaluateNotInSubquery(
        PatternMatchContext context, Node site, PatternBindings bindings) {
        if (context.PredicateKind is not (PredicateContextKind.SqlFilter or PredicateContextKind.SqlExistence)
            || context.InsideMembership)
            return null;
        if (bindings.Get("membership") is not MembershipTestNode membership || !membership.IsSubquery)
            return null;
        if (membership.Items.Count == 0) {
            context.AddUnknown(site, NullabilityConstruct);
            return null;
        }
        if (membership.Operands.Count != 1 || membership.Items.Count != 1)
            return null;
        var selected = membership.Items[0];
        if (membership.Filter is not null && FilterExcludesNull(membership.Filter, selected, context))
            return null;
        var nullability = context.NullabilityOf(selected);
        if (nullability is null or { Origin: ValueNullabilityOrigin.NullHandled }) {
            if (nullability is null)
                context.AddUnknown(site, NullabilityConstruct);
            return null;
        }
        if (nullability.Nullability == ValueNullability.NotNull)
            return null;
        if (nullability.Nullability == ValueNullability.Unknown) {
            context.AddUnknown(site, NullabilityConstruct);
            return null;
        }
        if (nullability.Nullability != ValueNullability.Nullable)
            return null;
        return new(FailurePathSeverity.Information,
            $"NOT IN over a subquery that selects nullable '{Describe(selected)}' without filtering it with IS NOT NULL can return no rows when the subquery yields NULL; filter the column with IS NOT NULL or use NOT EXISTS.");
    }

    private static NullTrapVerdict? EvaluateNotInList(
        PatternMatchContext context, Node site, PatternBindings bindings) {
        if (context.PredicateKind is not (PredicateContextKind.SqlFilter or PredicateContextKind.SqlExistence))
            return null;
        if (bindings.Get("membership") is not MembershipTestNode membership || membership.IsSubquery)
            return null;
        var root = context.PredicateRoot;
        var hasNullable = false;
        var hasNullLiteral = false;
        foreach (var item in membership.Items) {
            if (PatternMatchContext.IsNullLiteral(item)) {
                hasNullLiteral = true;
                continue;
            }
            if (root is not null && HandlesNull(root, item, context))
                continue;
            var nullability = context.NullabilityOf(item);
            if (nullability is null or { Origin: ValueNullabilityOrigin.NullHandled }) {
                if (nullability is null)
                    context.AddUnknown(site, NullabilityConstruct);
                continue;
            }
            switch (nullability.Nullability) {
                case ValueNullability.Nullable:
                    hasNullable = true;
                    break;
                case ValueNullability.Unknown:
                    context.AddUnknown(site, NullabilityConstruct);
                    break;
                case ValueNullability.NotNull:
                    break;
                default:
                    throw new System.Diagnostics.UnreachableException();
            }
        }
        if (!hasNullable && !hasNullLiteral)
            return null;
        var detail = hasNullLiteral ? "a NULL literal" : "a nullable expression";
        return new(FailurePathSeverity.Information,
            $"NOT IN list contains {detail}, so three-valued logic makes the predicate unknown for rows that do not match; remove the nullable item or handle NULL explicitly.");
    }

    private static NullTrapVerdict? EvaluateNullableColumnComparison(
        PatternMatchContext context, Node site, PatternBindings bindings) {
        if (context.PredicateKind != PredicateContextKind.SqlFilter || context.InsideMembership)
            return null;
        if (context.Parent is Not && site is Equal)
            return null;
        var left = bindings.Require("left");
        var right = bindings.Require("right");
        if (PatternMatchContext.IsNullLiteral(left) || PatternMatchContext.IsNullLiteral(right))
            return null;
        var root = context.PredicateRoot;
        var found = false;
        foreach (var operand in new[] { left, right }) {
            var nullability = context.NullabilityOf(operand);
            if (nullability is not { Origin: ValueNullabilityOrigin.Column })
                continue;
            if (root is not null && HandlesNull(root, operand, context))
                continue;
            switch (nullability.Nullability) {
                case ValueNullability.Nullable:
                    found = true;
                    break;
                case ValueNullability.Unknown:
                    context.AddUnknown(site, NullabilityConstruct);
                    break;
                case ValueNullability.NotNull:
                    break;
                default:
                    throw new System.Diagnostics.UnreachableException();
            }
        }
        if (!found)
            return null;
        return new(FailurePathSeverity.Information,
            $"Comparison on nullable column '{Describe(NullableOperand(left, right, context))}' does not match NULL rows; add IS NULL handling or compare a NULL-handled expression.");
    }

    private static NullTrapVerdict? EvaluateNullLiteralComparison(
        PatternMatchContext context, Node site, PatternBindings bindings) {
        if (context.PredicateKind is not (PredicateContextKind.SqlFilter or PredicateContextKind.SqlExistence)
            || context.InsideMembership)
            return null;
        var left = bindings.Require("left");
        var right = bindings.Require("right");
        if (!PatternMatchContext.IsNullLiteral(left) && !PatternMatchContext.IsNullLiteral(right))
            return null;
        return new(FailurePathSeverity.Information,
            "Comparison with NULL is always unknown; use IS NULL or IS NOT NULL instead.");
    }

    private static NullTrapVerdict? EvaluateNullableVariableComparison(
        PatternMatchContext context, Node site, PatternBindings bindings) {
        if (context.PredicateKind != PredicateContextKind.Branch || context.InsideMembership)
            return null;
        if (context.Parent is Not && site is NotEqual)
            return null;
        var left = bindings.Require("left");
        var right = bindings.Require("right");
        var root = context.PredicateRoot;
        var found = false;
        foreach (var operand in new[] { left, right }) {
            var nullability = context.NullabilityOf(operand);
            if (nullability is not { Origin: ValueNullabilityOrigin.ColumnVariable })
                continue;
            if (root is not null && HandlesNull(root, operand, context))
                continue;
            switch (nullability.Nullability) {
                case ValueNullability.Nullable:
                    found = true;
                    break;
                case ValueNullability.Unknown:
                    context.AddUnknown(site, NullabilityConstruct);
                    break;
                case ValueNullability.NotNull:
                    break;
                default:
                    throw new System.Diagnostics.UnreachableException();
            }
        }
        if (!found)
            return null;
        return new(FailurePathSeverity.Hint,
            $"Comparing variable '{Describe(NullableOperand(left, right, context))}' from a nullable column skips the THEN branch when it is NULL and falls into ELSE; test IS NULL or use NVL/COALESCE explicitly.");
    }

    private static Node NullableOperand(Node left, Node right, PatternMatchContext context) {
        foreach (var operand in new[] { left, right }) {
            if (context.NullabilityOf(operand) is { Nullability: ValueNullability.Nullable } metadata
                && metadata.Origin is ValueNullabilityOrigin.Column or ValueNullabilityOrigin.ColumnVariable)
                return operand;
        }
        return left;
    }

    private static bool FilterExcludesNull(Node filter, Node selected, PatternMatchContext context) =>
        ExcludeConjuncts(filter).Any(node =>
            node is Not { Value: Invoke { Delegate: Member { MemberName: "IS NULL" }, Arguments: [var operand] } }
            && SameExpression(operand, selected, context));

    private static IEnumerable<Node> ExcludeConjuncts(Node node) {
        if (node is And and) {
            foreach (var item in ExcludeConjuncts(and.LeftHandValue))
                yield return item;
            foreach (var item in ExcludeConjuncts(and.RightHandValue))
                yield return item;
            yield break;
        }
        yield return node;
    }

    private static bool HandlesNull(Node root, Node operand, PatternMatchContext context) {
        foreach (var node in AstPatterns.Descendants(root)) {
            if (node is Not { Value: Invoke { Delegate: Member { MemberName: "IS NULL" }, Arguments: [var negatedOperand] } }
                && SameExpression(negatedOperand, operand, context))
                return true;
            if (node is Invoke { Delegate: Member { MemberName: "IS NULL" }, Arguments: [var guardedOperand] }
                && SameExpression(guardedOperand, operand, context))
                return true;
        }
        return false;
    }

    private static bool SameExpression(Node left, Node right, PatternMatchContext context) {
        if (ReferenceEquals(left, right))
            return true;
        return (left, right) switch {
            (Variable a, Variable b) => a.Name == b.Name,
            (Member a, Member b) => a.MemberName == b.MemberName && SameExpression(a.Value, b.Value, context),
            (Constant a, Constant b) => Equals(a.Value, b.Value),
            _ => false,
        };
    }

    private static string Describe(Node node) => node switch {
        Variable variable => variable.Name,
        Member member => $"{Describe(member.Value)}.{member.MemberName}",
        Constant { Value: null } => "NULL",
        Constant constant => constant.Value?.ToString() ?? "NULL",
        _ => node.GetType().Name,
    };
}
