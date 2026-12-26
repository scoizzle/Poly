using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Constraints an action's inline <c>require</c> guards already prove about one action parameter before
/// any effect runs (#1591). An <c>assign Target to parameter</c> whose target checks these constraints
/// does not re-check them after the guard, so it emits no dead branch and no failure after a mutation.
/// </summary>
internal sealed record ParameterGuardFacts(
    bool NonNull = false,
    int? LengthMin = null,
    int? LengthMax = null,
    decimal? RangeMin = null,
    decimal? RangeMax = null);

internal static class ParameterGuardFactsExtractor {
    public static IReadOnlyDictionary<string, ParameterGuardFacts>? FromAction(Action action, Domain domain) {
        if (!action.Policies.Any(p => p.IsInlineGuard))
            return null;
        var parameters = action.Parameters.ToDictionary(p => p.Name, p => IsIntegral(domain, p), StringComparer.Ordinal);
        if (parameters.Count == 0)
            return null;
        var names = parameters.Keys.ToHashSet(StringComparer.Ordinal);
        var facts = new Dictionary<string, ParameterGuardFacts>(StringComparer.Ordinal);
        foreach (var policy in action.Policies.Where(p => p.IsInlineGuard))
            CollectConjuncts(policy.Expression, names, parameters, facts);
        return facts.Count == 0 ? null : facts;
    }

    private static bool IsIntegral(Domain domain, Property parameter) =>
        RuntimeAnalysisCache.ResolveClrType(domain, parameter.Type.TypeName) is { } clr
        && clr != typeof(bool)
        && clr != typeof(char)
        && clr.IsPrimitive
        && clr != typeof(float)
        && clr != typeof(double);

    private static void CollectConjuncts(
        DomainExpression expression, IReadOnlySet<string> parameters,
        IReadOnlyDictionary<string, bool> integral, Dictionary<string, ParameterGuardFacts> facts) {
        switch (expression) {
            case And and:
                CollectConjuncts(and.Left, parameters, integral, facts);
                CollectConjuncts(and.Right, parameters, integral, facts);
                return;
            case Comparison comparison:
                CollectComparison(comparison, parameters, integral, facts);
                return;
        }
    }

    private static void CollectComparison(
        Comparison comparison, IReadOnlySet<string> parameters,
        IReadOnlyDictionary<string, bool> integral, Dictionary<string, ParameterGuardFacts> facts) {
        var kind = comparison.Kind;
        var left = comparison.Left;
        var right = comparison.Right;
        if (TryNumeric(right, out var rightValue) && TryParameterOperand(left, parameters, out var directName)) {
            AddRange(directName, kind, rightValue, integral[directName], facts);
            return;
        }
        if (TryNumeric(left, out var leftValue) && TryParameterOperand(right, parameters, out var directRight)) {
            AddRange(directRight, Invert(kind), leftValue, integral[directRight], facts);
            return;
        }
        if (TryLength(left, parameters, out var lengthName) && TryNumeric(right, out var lengthRight)) {
            AddLength(lengthName, kind, lengthRight, facts);
            return;
        }
        if (TryLength(right, parameters, out var lengthLeft) && TryNumeric(left, out var lengthValue)) {
            AddLength(lengthLeft, Invert(kind), lengthValue, facts);
            return;
        }
        // A null comparison on a parameter proves presence when it must be non-null.
        if (right is Literal { Value: null }) {
            if (kind == ComparisonKind.NotEqual && TryParameterAccess(left, parameters, out var nonNull))
                MarkNonNull(nonNull, facts);
            return;
        }
        if (left is Literal { Value: null } && kind == ComparisonKind.NotEqual
            && TryParameterAccess(right, parameters, out var nonNullRight))
            MarkNonNull(nonNullRight, facts);
    }

    private static void AddLength(
        string name, ComparisonKind kind, decimal bound, Dictionary<string, ParameterGuardFacts> facts) {
        if (bound != decimal.Truncate(bound) || bound < 0 || bound > int.MaxValue)
            return;
        var value = (int)bound;
        (int? min, int? max) = kind switch {
            ComparisonKind.Equal => (value, value),
            ComparisonKind.LessThan => value == 0 ? ((int?)null, (int?)null) : (null, value - 1),
            ComparisonKind.LessThanOrEqual => (null, value),
            ComparisonKind.GreaterThan => value == int.MaxValue ? ((int?)null, (int?)null) : (value + 1, null),
            ComparisonKind.GreaterThanOrEqual => (value, null),
            _ => ((int?)null, (int?)null),
        };
        if (min is null && max is null)
            return;
        var current = facts.GetValueOrDefault(name) ?? new ParameterGuardFacts();
        var lengthMin = Max(current.LengthMin, min);
        var lengthMax = Min(current.LengthMax, max);
        facts[name] = current with {
            // Length(p) > 0 / >= 1 proves presence; a bound that admits zero does not.
            NonNull = current.NonNull || lengthMin is >= 1,
            LengthMin = lengthMin,
            LengthMax = lengthMax,
        };
    }

    private static void AddRange(
        string name, ComparisonKind kind, decimal bound, bool integral, Dictionary<string, ParameterGuardFacts> facts) {
        if (kind == ComparisonKind.NotEqual)
            return;
        decimal? min;
        decimal? max;
        if (integral) {
            if (bound != decimal.Truncate(bound))
                return;
            (min, max) = kind switch {
                ComparisonKind.Equal => (bound, bound),
                ComparisonKind.LessThan => ((decimal?)null, bound - 1),
                ComparisonKind.LessThanOrEqual => (null, bound),
                ComparisonKind.GreaterThan => (bound + 1, null),
                ComparisonKind.GreaterThanOrEqual => (bound, null),
                _ => ((decimal?)null, (decimal?)null),
            };
        }
        else {
            // A strict bound is exclusive; rounding it to an inclusive step would prove a value
            // the guard never proved (for example Decimal `amount > 0` does not imply `>= 0.01`).
            (min, max) = kind switch {
                ComparisonKind.Equal => (bound, bound),
                ComparisonKind.LessThanOrEqual => ((decimal?)null, bound),
                ComparisonKind.GreaterThanOrEqual => (bound, null),
                _ => ((decimal?)null, (decimal?)null),
            };
        }
        if (min is null && max is null)
            return;
        var current = facts.GetValueOrDefault(name) ?? new ParameterGuardFacts();
        facts[name] = current with {
            RangeMin = Max(current.RangeMin, min),
            RangeMax = Min(current.RangeMax, max),
        };
    }

    private static void MarkNonNull(string name, Dictionary<string, ParameterGuardFacts> facts) {
        var current = facts.GetValueOrDefault(name) ?? new ParameterGuardFacts();
        facts[name] = current with { NonNull = true };
    }

    private static bool TryLength(DomainExpression expr, IReadOnlySet<string> parameters, out string name) {
        if (expr is FunctionCall { Name: "Length", Arguments: [var argument] }
            && TryParameterAccess(argument, parameters, out name))
            return true;
        name = "";
        return false;
    }

    private static bool TryParameterOperand(DomainExpression expr, IReadOnlySet<string> parameters, out string name) =>
        TryParameterAccess(expr, parameters, out name);

    private static bool TryParameterAccess(DomainExpression expr, IReadOnlySet<string> parameters, out string name) {
        switch (expr) {
            case PropertyAccess property when parameters.Contains(property.Name):
                name = property.Name;
                return true;
            case ParameterAccess parameter when parameters.Contains(parameter.Name):
                name = parameter.Name;
                return true;
            default:
                name = "";
                return false;
        }
    }

    private static bool TryNumeric(DomainExpression expr, out decimal value) {
        switch (expr) {
            case Literal { Value: long l }: value = l; return true;
            case Literal { Value: int i }: value = i; return true;
            case Literal { Value: double d } when d == Math.Floor(d): value = (decimal)d; return true;
            case Literal { Value: decimal m }: value = m; return true;
            default: value = 0m; return false;
        }
    }

    private static ComparisonKind Invert(ComparisonKind kind) => kind switch {
        ComparisonKind.LessThan => ComparisonKind.GreaterThan,
        ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThanOrEqual,
        ComparisonKind.GreaterThan => ComparisonKind.LessThan,
        ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThanOrEqual,
        _ => kind,
    };

    private static int? Max(int? left, int? right) =>
        left is null ? right : right is null ? left : Math.Max(left.Value, right.Value);

    private static int? Min(int? left, int? right) =>
        left is null ? right : right is null ? left : Math.Min(left.Value, right.Value);

    private static decimal? Max(decimal? left, decimal? right) =>
        left is null ? right : right is null ? left : Math.Max(left.Value, right.Value);

    private static decimal? Min(decimal? left, decimal? right) =>
        left is null ? right : right is null ? left : Math.Min(left.Value, right.Value);
}
