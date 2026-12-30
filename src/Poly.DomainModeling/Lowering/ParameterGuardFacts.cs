using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;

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
    decimal? RangeMax = null,
    IReadOnlyList<string>? Patterns = null,
    IReadOnlyList<object>? EqualValues = null);

internal static class ParameterGuardFactsExtractor {
    public static IReadOnlyDictionary<string, ParameterGuardFacts>? FromAction(Action action, Domain domain) {
        var hasInline = action.Policies.Any(p => p.IsInlineGuard);
        var hasReferenced = action.Parameters.Any(static p => p.Type.NamedType is not null || p.Type.ReferenceOwner is not null);
        if (!hasInline && !hasReferenced)
            return null;
        var parameters = action.Parameters.ToDictionary(p => p.Name, p => IsIntegral(domain, p), StringComparer.Ordinal);
        if (parameters.Count == 0)
            return null;
        var names = parameters.Keys.ToHashSet(StringComparer.Ordinal);
        var facts = new Dictionary<string, ParameterGuardFacts>(StringComparer.Ordinal);
        foreach (var parameter in action.Parameters) {
            if (parameter.Type.NamedType is null && parameter.Type.ReferenceOwner is null)
                continue;
            facts[parameter.Name] = FromDeclaredConstraints(parameter);
        }
        foreach (var policy in action.Policies.Where(p => p.IsInlineGuard))
            CollectConjuncts(policy.Expression, names, parameters, facts);
        return facts.Count == 0 ? null : facts;
    }

    /// <summary>The entry facts a parameter's declared effective constraints prove (named/reference typed parameters).</summary>
    internal static ParameterGuardFacts FromDeclaredConstraints(Property parameter) {
        var facts = new ParameterGuardFacts();
        var patterns = new List<string>();
        var equals = new List<object>();
        var optional = parameter.Constraints.OfType<OptionalConstraint>().Any();
        foreach (var constraint in parameter.Constraints) {
            switch (constraint) {
                case LengthConstraint length:
                    facts = facts with {
                        LengthMin = Max(facts.LengthMin, length.MinLength),
                        LengthMax = Min(facts.LengthMax, length.MaxLength),
                        // A length bound only applies to a present value on an optional slot.
                        NonNull = facts.NonNull || (!optional && length.MinLength >= 1),
                    };
                    break;
                case RangeConstraint range:
                    facts = facts with {
                        RangeMin = Max(facts.RangeMin, ToDecimalNullable(range.Minimum)),
                        RangeMax = Min(facts.RangeMax, ToDecimalNullable(range.Maximum)),
                    };
                    break;
                case PatternConstraint pattern:
                    patterns.Add(pattern.Pattern);
                    break;
                case EqualityConstraint equality when equality.ExpectedValue is not null:
                    equals.Add(equality.ExpectedValue);
                    break;
                case RequiredConstraint when !optional:
                    facts = facts with { NonNull = true };
                    break;
            }
        }
        if (!optional && (parameter.Type.NamedType is not null || parameter.Type.ReferenceOwner is not null))
            facts = facts with { NonNull = true };
        if (patterns.Count > 0)
            facts = facts with { Patterns = patterns };
        if (equals.Count > 0)
            facts = facts with { EqualValues = equals };
        return facts;
    }

    private static decimal? ToDecimalNullable(object? value) => value switch {
        null => null,
        decimal m => m,
        long l => l,
        int i => i,
        double d => (decimal)d,
        float f => (decimal)f,
        short s => s,
        byte b => b,
        _ => null,
    };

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

/// <summary>
/// Decides when an inline action <c>require</c> guard is already implied by the entry-declared
/// effective constraints of named-constrained / property-reference parameters (#1807). Such a guard
/// is satisfied at entry validation: lowering omits the runtime Policy guard and GuardSqlPass
/// records it as satisfied-at-entry rather than translating or refusing it.
/// </summary>
internal static class ParameterConstraintImplication {
    public static bool IsImpliedByParameters(
        Action action, DomainExpression expression, Domain domain,
        Entity? entity = null, INodeMetadataProvider? analysis = null) {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(domain);
        var facts = new Dictionary<string, ParameterGuardFacts>(StringComparer.Ordinal);
        foreach (var parameter in action.Parameters) {
            if (parameter.Type.NamedType is null && parameter.Type.ReferenceOwner is null)
                continue;
            facts[parameter.Name] = ParameterGuardFactsExtractor.FromDeclaredConstraints(parameter);
        }
        if (facts.Count == 0)
            return false;
        // A bare identifier parses as PropertyAccess; in an action policy a name the entity
        // declares stays an entity property, so only non-property identifiers name parameters.
        var entityProperties = entity is null
            ? null
            : DirectRelationshipFacts.GetProperties(domain, entity, analysis)
                .Select(static property => property.Name)
                .ToHashSet(StringComparer.Ordinal);
        return Implies(expression, facts, entityProperties);
    }

    private static bool Implies(
        DomainExpression expression, IReadOnlyDictionary<string, ParameterGuardFacts> facts,
        IReadOnlySet<string>? entityProperties) =>
        expression switch {
            Poly.DomainModeling.Ontology.And and =>
                Implies(and.Left, facts, entityProperties) && Implies(and.Right, facts, entityProperties),
            Poly.DomainModeling.Ontology.Or or =>
                Implies(or.Left, facts, entityProperties) && Implies(or.Right, facts, entityProperties),
            Comparison comparison => ComparisonImplied(comparison, facts, entityProperties),
            _ => false,
        };

    private static bool ComparisonImplied(
        Comparison comparison, IReadOnlyDictionary<string, ParameterGuardFacts> facts,
        IReadOnlySet<string>? entityProperties) {
        var left = comparison.Left;
        var right = comparison.Right;
        if (right is Literal { Value: null })
            return comparison.Kind == ComparisonKind.NotEqual
                && TryParameter(left, facts, entityProperties, out var nonNullName)
                && facts[nonNullName].NonNull;
        if (left is Literal { Value: null })
            return comparison.Kind == ComparisonKind.NotEqual
                && TryParameter(right, facts, entityProperties, out var nonNullRight)
                && facts[nonNullRight].NonNull;

        if (TryLength(left, facts, entityProperties, out var lengthName) && TryNumeric(right, out var lengthBound))
            return LengthImplied(facts[lengthName], comparison.Kind, lengthBound);
        if (TryLength(right, facts, entityProperties, out var lengthLeft) && TryNumeric(left, out var lengthValue))
            return LengthImplied(facts[lengthLeft], Invert(comparison.Kind), lengthValue);

        if (TryParameter(left, facts, entityProperties, out var name) && TryLiteral(right, out var rightValue))
            return ValueImplied(facts[name], comparison.Kind, rightValue);
        if (TryParameter(right, facts, entityProperties, out var rightName) && TryLiteral(left, out var leftValue))
            return ValueImplied(facts[rightName], Invert(comparison.Kind), leftValue);

        return false;
    }

    private static bool LengthImplied(ParameterGuardFacts facts, ComparisonKind kind, decimal bound) {
        if (bound != decimal.Truncate(bound))
            return false;
        var min = (decimal)(facts.LengthMin ?? 0);
        var max = (decimal)(facts.LengthMax ?? int.MaxValue);
        return kind switch {
            ComparisonKind.Equal => min == bound && max == bound,
            ComparisonKind.LessThan => max < bound,
            ComparisonKind.LessThanOrEqual => max <= bound,
            ComparisonKind.GreaterThan => min > bound,
            ComparisonKind.GreaterThanOrEqual => min >= bound,
            ComparisonKind.NotEqual => bound < min || bound > max,
            _ => false,
        };
    }

    private static bool ValueImplied(ParameterGuardFacts facts, ComparisonKind kind, object? value) {
        if (value is null)
            return kind == ComparisonKind.NotEqual && facts.NonNull;
        if (kind == ComparisonKind.Equal
            && facts.EqualValues?.Any(candidate => candidate.GetType() == value.GetType() && Equals(candidate, value)) == true)
            return true;
        if (kind == ComparisonKind.NotEqual && facts.EqualValues is { Count: > 0 } equals
            && equals.All(candidate => !(candidate.GetType() == value.GetType() && Equals(candidate, value))))
            return true;
        if (!TryDecimal(value, out var bound))
            return false;
        var min = facts.RangeMin ?? decimal.MinValue;
        var max = facts.RangeMax ?? decimal.MaxValue;
        return kind switch {
            ComparisonKind.Equal => min == bound && max == bound,
            ComparisonKind.LessThan => max < bound,
            ComparisonKind.LessThanOrEqual => max <= bound,
            ComparisonKind.GreaterThan => min > bound,
            ComparisonKind.GreaterThanOrEqual => min >= bound,
            ComparisonKind.NotEqual => bound < min || bound > max,
            _ => false,
        };
    }

    private static bool TryParameter(
        DomainExpression expression, IReadOnlyDictionary<string, ParameterGuardFacts> facts,
        IReadOnlySet<string>? entityProperties, out string name) {
        // An explicit ParameterAccess always names the parameter. A bare identifier parses as
        // PropertyAccess: it names the parameter only when the entity does not declare a property
        // of that name (a property wins and must not read the parameter's entry contract).
        switch (expression) {
            case ParameterAccess parameter when facts.ContainsKey(parameter.Name):
                name = parameter.Name;
                return true;
            case PropertyAccess property when facts.ContainsKey(property.Name)
                && entityProperties?.Contains(property.Name) != true:
                name = property.Name;
                return true;
            default:
                name = "";
                return false;
        }
    }

    private static bool TryLength(
        DomainExpression expression, IReadOnlyDictionary<string, ParameterGuardFacts> facts,
        IReadOnlySet<string>? entityProperties, out string name) {
        if (expression is FunctionCall { Name: "Length", Arguments: [var argument] }
            && TryParameter(argument, facts, entityProperties, out name))
            return true;
        name = "";
        return false;
    }

    private static bool TryNumeric(DomainExpression expression, out decimal value) {
        if (TryLiteral(expression, out var literal) && TryDecimal(literal, out value))
            return true;
        value = 0m;
        return false;
    }

    private static bool TryLiteral(DomainExpression expression, out object? value) {
        if (expression is Literal { Value: var literal }) {
            value = literal;
            return true;
        }
        value = null;
        return false;
    }

    private static bool TryDecimal(object? value, out decimal result) {
        switch (value) {
            case long l: result = l; return true;
            case int i: result = i; return true;
            case decimal m: result = m; return true;
            case double d: result = (decimal)d; return true;
            case float f: result = (decimal)f; return true;
            case short s: result = s; return true;
            case byte b: result = b; return true;
            default: result = 0m; return false;
        }
    }

    private static ComparisonKind Invert(ComparisonKind kind) => kind switch {
        ComparisonKind.LessThan => ComparisonKind.GreaterThan,
        ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThanOrEqual,
        ComparisonKind.GreaterThan => ComparisonKind.LessThan,
        ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThanOrEqual,
        _ => kind,
    };
}
