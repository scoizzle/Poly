using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;

namespace Poly.Tests.TestHelpers;

/// <summary>One create property or action-parameter envelope input a constraint is planned against.</summary>
internal sealed record ConstraintInput(
    string EntityName,
    string Name,
    string TypeName,
    IReadOnlyList<Constraint> Constraints,
    bool IsEnvelope,
    bool IsCreateRequired,
    bool IsEntryAssigned,
    bool IsNonNullableCreateValueType,
    Property? Property);

internal enum ConstraintRowOperation {
    CreateWithValue,
    CreateUniquePair,
    InvokeWithValue,
}

/// <summary>One violating row a constraint plan produces: its key suffix, operation and value synthesis.</summary>
internal sealed record ConstraintRowSpec(
    string KeySuffix,
    ConstraintRowOperation Operation,
    Func<DecisionTableFacts, int, object?> Value);

/// <summary>
/// A constraint plan's answer for one input: either violating rows to generate, or a reasoned
/// exclusion stating why no neutral violating row exists. Exactly one side is populated.
/// </summary>
internal sealed record ConstraintPlanOutcome {
    private ConstraintPlanOutcome(IReadOnlyList<ConstraintRowSpec>? rows, string? exclusionReason) {
        if ((rows is null) == (exclusionReason is null))
            throw new InvalidOperationException("A constraint plan outcome must state either rows or an exclusion reason, not both or neither.");
        if (exclusionReason is not null && string.IsNullOrWhiteSpace(exclusionReason))
            throw new ArgumentException("A constraint exclusion must state why.", nameof(exclusionReason));
        Rows = rows;
        ExclusionReason = exclusionReason;
    }

    public IReadOnlyList<ConstraintRowSpec>? Rows { get; }
    public string? ExclusionReason { get; }

    public static ConstraintPlanOutcome Generate(params ConstraintRowSpec[] rows) =>
        rows.Length == 0
            ? throw new InvalidOperationException("A constraint plan with no rows must state an exclusion reason.")
            : new(rows, null);

    public static ConstraintPlanOutcome Exclude(string reason) => new(null, reason);
}

/// <summary>One constraint kind's plan over the closed <see cref="Constraint"/> hierarchy.</summary>
internal sealed record ConstraintPlan(
    string Kind,
    Type ConstraintType,
    Func<Constraint> Sample,
    Func<Constraint, ConstraintInput, ConstraintPlanOutcome> Plan);

/// <summary>
/// The explicit, exhaustive decision-table plan for every <see cref="Constraint"/> kind. The
/// <see cref="For"/> switch has no discard arm, so a new closed constraint record is a compile
/// error until its plan (violating rows or a reasoned exclusion) is stated here.
/// </summary>
internal static class DecisionTableConstraintPlans {
    // Property constraints and action-parameter envelope constraints share one plan per kind;
    // the input says whether the rows are Create overrides or action Invoke arguments.
    private static readonly ConstraintPlan Range = new(
        "range", typeof(RangeConstraint), static () => new RangeConstraint(0, 10), RangePlan);
    private static readonly ConstraintPlan Length = new(
        "length", typeof(LengthConstraint), static () => new LengthConstraint(1, 10), LengthPlan);
    private static readonly ConstraintPlan Required = new(
        "required", typeof(RequiredConstraint), static () => new RequiredConstraint(), RequiredPlan);
    private static readonly ConstraintPlan Optional = new(
        "optional", typeof(OptionalConstraint), static () => new OptionalConstraint(), OptionalPlan);
    private static readonly ConstraintPlan Equality = new(
        "equality", typeof(EqualityConstraint), static () => new EqualityConstraint("x"), EqualityPlan);
    private static readonly ConstraintPlan Pattern = new(
        "pattern", typeof(PatternConstraint), static () => new PatternConstraint("^[a-z]+$"), PatternPlan);
    private static readonly ConstraintPlan Unique = new(
        "unique", typeof(UniqueConstraint), static () => new UniqueConstraint(), UniquePlan);
    private static readonly ConstraintPlan DefaultValue = new(
        "default", typeof(DefaultValueConstraint),
        static () => new DefaultValueConstraint(DomainExpression.Literal(0)), DefaultValuePlan);
    private static readonly ConstraintPlan Prefixed = new(
        "prefixed", typeof(PrefixedConstraint),
        static () => new PrefixedConstraint("p_"), PrefixedPlan);
    private static readonly ConstraintPlan Relational = new(
        "relational", typeof(RelationalConstraint),
        static () => new RelationalConstraint("Other", RelationalOrdering.Less), RelationalPlan);

    public static IReadOnlyList<ConstraintPlan> All { get; } =
        [Range, Length, Required, Optional, Equality, Pattern, Unique, DefaultValue, Prefixed, Relational];

    public static ConstraintPlan For(Constraint constraint) {
        ArgumentNullException.ThrowIfNull(constraint);
        return constraint switch {
            RangeConstraint => Range,
            LengthConstraint => Length,
            RequiredConstraint => Required,
            OptionalConstraint => Optional,
            EqualityConstraint => Equality,
            PatternConstraint => Pattern,
            UniqueConstraint => Unique,
            DefaultValueConstraint => DefaultValue,
            PrefixedConstraint => Prefixed,
            RelationalConstraint => Relational,
        };
    }

    public static ConstraintInput ForProperty(Entity entity, Property property, DecisionTableFacts facts) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(facts);
        var typeName = property.Type.TypeName;
        var nonNullableValueType = typeName is "Number" or "Int" or "Int64" or "Int32"
            or "Decimal" or "Boolean" or "Bool"
            or "Date" or "DateOnly" or "Time" or "TimeOnly" or "DateTime" or "Timestamp"
            or "Duration" or "TimeSpan" or "Uuid" or "Guid"
            || facts.Enums.ContainsKey(typeName);
        return new(
            entity.Name,
            property.Name,
            typeName,
            property.Constraints,
            IsEnvelope: false,
            IsCreateRequired: DecisionTableFacts.IsCreateRequired(entity, property),
            IsEntryAssigned: DecisionTableFacts.IsEntryAssigned(entity, property),
            IsNonNullableCreateValueType: nonNullableValueType,
            Property: property);
    }

    public static ConstraintInput ForParameter(
        string entityName, string actionName, Property parameter, IReadOnlyList<Constraint> envelope) {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(envelope);
        return new(
            entityName,
            $"{actionName}.{parameter.Name}",
            parameter.Type.TypeName,
            envelope,
            IsEnvelope: true,
            IsCreateRequired: true,
            IsEntryAssigned: false,
            IsNonNullableCreateValueType: false,
            Property: null);
    }

    static ConstraintPlanOutcome RangePlan(Constraint constraint, ConstraintInput input) {
        if (EntryAssigned(input) is { } entry)
            return entry;
        var range = (RangeConstraint)constraint;
        var rows = new List<ConstraintRowSpec>();
        if (range.Minimum is not null)
            rows.Add(new(
                "range-below",
                Operation(input),
                (facts, _) => DecisionTableFacts.Below(input, range)));
        if (range.Maximum is not null)
            rows.Add(new(
                "range-above",
                Operation(input),
                (facts, _) => DecisionTableFacts.Above(input, range)));
        return rows.Count > 0
            ? ConstraintPlanOutcome.Generate([.. rows])
            : ConstraintPlanOutcome.Exclude(
                $"Range constraint on '{input.Name}' has neither a minimum nor a maximum bound, so no input can violate it.");
    }

    static ConstraintPlanOutcome LengthPlan(Constraint constraint, ConstraintInput input) {
        if (EntryAssigned(input) is { } entry)
            return entry;
        var length = (LengthConstraint)constraint;
        if (length.MinLength == 0 && length.MaxLength == int.MaxValue)
            return ConstraintPlanOutcome.Exclude(
                $"Length constraint on '{input.Name}' has neither a minimum nor a maximum bound, so no input can violate it.");
        return ConstraintPlanOutcome.Generate(new ConstraintRowSpec(
            "length",
            Operation(input),
            (_, _) => DecisionTableFacts.ViolateLength(input, length)));
    }

    static ConstraintPlanOutcome RequiredPlan(Constraint constraint, ConstraintInput input) {
        if (EntryAssigned(input) is { } entry)
            return entry;
        if (input.IsEnvelope) {
            if (!DecisionTableFacts.NullIsRepresentable(input.TypeName))
                return ConstraintPlanOutcome.Exclude(
                    $"Action parameter '{input.Name}' has type '{input.TypeName}', a non-nullable host parameter, "
                    + "so a null required-null Invoke input cannot be synthesised for it.");
            return ConstraintPlanOutcome.Generate(new ConstraintRowSpec(
                "required-null",
                ConstraintRowOperation.InvokeWithValue,
                (_, _) => null));
        }
        if (!input.IsCreateRequired)
            return ConstraintPlanOutcome.Exclude(
                $"Property '{input.Name}' on '{input.EntityName}' is optional or defaulted, so null is a legal "
                + "Create input and no required-null row can violate requiredness.");
        if (input.IsNonNullableCreateValueType)
            return ConstraintPlanOutcome.Exclude(
                $"Property '{input.Name}' on '{input.EntityName}' is a required non-nullable value-type Create "
                + "parameter, so null cannot be passed to the generated factory and no required-null row exists.");
        return ConstraintPlanOutcome.Generate(new ConstraintRowSpec(
            "required-null",
            ConstraintRowOperation.CreateWithValue,
            (_, _) => null));
    }

    static ConstraintPlanOutcome OptionalPlan(Constraint constraint, ConstraintInput input) {
        if (EntryAssigned(input) is { } entry)
            return entry;
        return ConstraintPlanOutcome.Exclude(input.IsEnvelope
            ? $"Optional on action parameter '{input.Name}' is the opt-out of requiredness; every value is legal, "
                + "so no single Invoke input can violate it."
            : $"Property '{input.Name}' on '{input.EntityName}' is optional, so any value including null is a legal "
                + "Create input and no Create row can violate optional.");
    }

    static ConstraintPlanOutcome EqualityPlan(Constraint constraint, ConstraintInput input) {
        if (EntryAssigned(input) is { } entry)
            return entry;
        var equality = (EqualityConstraint)constraint;
        return ConstraintPlanOutcome.Generate(new ConstraintRowSpec(
            "equality",
            Operation(input),
            (_, _) => DecisionTableFacts.ViolateEquality(equality)));
    }

    static ConstraintPlanOutcome PatternPlan(Constraint constraint, ConstraintInput input) {
        if (EntryAssigned(input) is { } entry)
            return entry;
        var pattern = (PatternConstraint)constraint;
        return ConstraintPlanOutcome.Generate(new ConstraintRowSpec(
            "pattern",
            Operation(input),
            (_, _) => DecisionTableFacts.ViolatePattern(input, pattern)));
    }

    static ConstraintPlanOutcome UniquePlan(Constraint constraint, ConstraintInput input) {
        if (EntryAssigned(input) is { } entry)
            return entry;
        if (input.IsEnvelope)
            return ConstraintPlanOutcome.Exclude(
                $"Unique on action parameter '{input.Name}' constrains stored state across instances, not a single "
                + "parameter value; the envelope pass does not publish it and one Invoke cannot violate it.");
        var property = input.Property
            ?? throw new InvalidOperationException(
                $"Unique property constraint on '{input.Name}' has no property metadata.");
        return ConstraintPlanOutcome.Generate(new ConstraintRowSpec(
            "unique",
            ConstraintRowOperation.CreateUniquePair,
            (facts, salt) => DecisionTableFacts.Neutral(property, facts, salt)));
    }

    static ConstraintPlanOutcome DefaultValuePlan(Constraint constraint, ConstraintInput input) {
        if (EntryAssigned(input) is { } entry)
            return entry;
        return ConstraintPlanOutcome.Exclude(input.IsEnvelope
            ? $"Default on action parameter '{input.Name}' supplies a value only when an input is omitted and does "
                + "not constrain a supplied value, so no Invoke input can violate it."
            : $"Default on property '{input.Name}' on '{input.EntityName}' supplies a value only when a Create input "
                + "omits the property; it does not constrain a supplied value, so no Create input can violate it.");
    }

    static ConstraintPlanOutcome PrefixedPlan(Constraint constraint, ConstraintInput input) {
        if (EntryAssigned(input) is { } entry)
            return entry;
        return ConstraintPlanOutcome.Exclude(input.IsEnvelope
            ? $"Prefixed on action parameter '{input.Name}' is not a caller constraint."
            : $"Prefixed on property '{input.Name}' is minted at create and is not a caller input, so no Create row can violate it.");
    }

    static ConstraintPlanOutcome RelationalPlan(Constraint constraint, ConstraintInput input) {
        if (EntryAssigned(input) is { } entry)
            return entry;
        return ConstraintPlanOutcome.Exclude(input.IsEnvelope
            ? $"Relational constraint on action parameter '{input.Name}' compares two properties; violating it needs "
                + "a paired value for the other property, which no single-invoke row supplies."
            : $"Relational constraint on property '{input.Name}' compares two properties; violating it needs a paired "
                + "value for the other property, which no neutral single-input Create row supplies.");
    }

    static ConstraintPlanOutcome? EntryAssigned(ConstraintInput input) =>
        !input.IsEnvelope && input.IsEntryAssigned
            ? ConstraintPlanOutcome.Exclude(
                $"Property '{input.Name}' on '{input.EntityName}' is assigned by the initial stage entry effect, so a "
                + "Create input cannot set it or violate its constraints.")
            : null;

    static ConstraintRowOperation Operation(ConstraintInput input) =>
        input.IsEnvelope ? ConstraintRowOperation.InvokeWithValue : ConstraintRowOperation.CreateWithValue;
}
