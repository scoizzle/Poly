using System.Runtime.CompilerServices;

using Poly.DomainModeling.Analysis;

namespace Poly.DomainModeling.Ontology.Constraints;

/// <summary>
/// What a constraint printer needs from the DSL printer, so a kind's text lives in its
/// <see cref="ConstraintKind"/> row without the Ontology layer referencing the printer.
/// </summary>
public interface IConstraintPrintHost {
    string Expression(DomainExpression expression);

    string Literal(object? value);

    /// <summary>A number as plain DSL digits (never an exponent).</summary>
    string Number(object value);

    /// <summary>A range bound: empty when absent, plain digits when numeric.</summary>
    string Bound(object? bound);

    string EscapeString(string value);
}

/// <summary>
/// One constraint kind and its behaviour at every seam (merge, join, identity, validation,
/// description, DSL printing). Built only through <see cref="ConstraintKinds"/>; the
/// delegates are the single place a kind's rules live (#367 A-1).
/// </summary>
public sealed class ConstraintKind {
    internal ConstraintKind(
        Type type,
        Func<Constraint, Constraint, ConstraintMergeResult> merge,
        Func<Constraint, Constraint, Constraint?> join,
        Func<Constraint, Constraint, bool> identical,
        Func<Constraint, int> hash,
        Func<Constraint, object?, ConstraintVerdict> evaluate,
        Func<Constraint, string> describe,
        Func<Constraint, IConstraintPrintHost, string>? print,
        Func<Constraint, AbstractValue, ConstraintVerdict> decide,
        bool writeRelevant) {
        Type = type;
        Merge = merge;
        Join = join;
        Identical = identical;
        Hash = hash;
        Evaluate = evaluate;
        Describe = describe;
        Print = print;
        Decide = decide;
        WriteRelevant = writeRelevant;
    }

    internal Type Type { get; }

    /// <summary>Intersection (meet) of two constraints of this kind.</summary>
    internal Func<Constraint, Constraint, ConstraintMergeResult> Merge { get; }

    /// <summary>Least upper bound of two constraints of this kind; null drops the axis.</summary>
    internal Func<Constraint, Constraint, Constraint?> Join { get; }

    /// <summary>Structural sameness of two constraints of this kind.</summary>
    internal Func<Constraint, Constraint, bool> Identical { get; }

    /// <summary>A hash consistent with <see cref="Identical"/>: identical constraints hash equal.</summary>
    internal Func<Constraint, int> Hash { get; }

    /// <summary>Three-valued check of a literal against this kind.</summary>
    internal Func<Constraint, object?, ConstraintVerdict> Evaluate { get; }

    /// <summary>Human text for diagnostics.</summary>
    public Func<Constraint, string> Describe { get; }

    /// <summary>
    /// DSL text, or <c>null</c> when the kind has no DSL word (a required property is simply
    /// not marked optional, so the printer omits it).
    /// </summary>
    public Func<Constraint, IConstraintPrintHost, string>? Print { get; }

    /// <summary>
    /// Three-valued check of a non-literal (flow) value against this kind: the flow-side twin of
    /// <see cref="Evaluate"/>. Kinds that have no flow decision answer Undecided, never Satisfied.
    /// </summary>
    internal Func<Constraint, AbstractValue, ConstraintVerdict> Decide { get; }

    /// <summary>
    /// True when a write of a non-literal value must be verified against this kind (the Q4
    /// unverified-write channel consults <see cref="Decide"/> for it). Range, Length, Pattern and
    /// Equality: a kind the runtime enforces on a write sets this together with a real <see cref="Decide"/>.
    /// Excluded: unique (stored state, not the written value), required (DMEFF014) and enum membership (the type check).
    /// </summary>
    internal bool WriteRelevant { get; }

    public bool HasPrintForm => Print is not null;
}

/// <summary>
/// The single registry of constraint kinds: an exhaustive switch over the closed
/// <see cref="Constraint"/> hierarchy, so a new constraint record without a row does not compile.
/// </summary>
public static class ConstraintKinds {
    private static readonly ConstraintKind Range = Row<RangeConstraint>(
        merge: ConstraintMerge.MergeRangeResult,
        join: ConstraintMerge.JoinRange,
        identical: (x, y) => ConstraintMerge.BoundsEqual(x.Minimum, y.Minimum) && ConstraintMerge.BoundsEqual(x.Maximum, y.Maximum) && Equals(x.Intervals, y.Intervals),
        hash: r => {
            var h = new HashCode();
            h.Add(ConstraintMerge.HashBound(r.Minimum));
            h.Add(ConstraintMerge.HashBound(r.Maximum));
            h.Add(r.Intervals);
            return h.ToHashCode();
        },
        evaluate: (r, v) => ConstraintValidation.RangeVerdict(r, v),
        describe: ConstraintValidation.FormatRange,
        // A union has no DSL word; it prints as its hull, a sound widening.
        print: (r, host) => $"range({host.Bound(r.Minimum)}, {host.Bound(r.Maximum)})",
        decide: WriteVerification.DecideRange,
        writeRelevant: true);

    private static readonly ConstraintKind Length = Row<LengthConstraint>(
        merge: (a, b) => ConstraintMerge.MergeLength(a, b) is { } length
            ? ConstraintMergeResult.Of(length)
            : ConstraintMergeResult.Empty,
        join: (a, b) => new LengthConstraint(Math.Min(a.MinLength, b.MinLength), Math.Max(a.MaxLength, b.MaxLength)),
        identical: (x, y) => x.MinLength == y.MinLength && x.MaxLength == y.MaxLength,
        hash: l => HashCode.Combine(l.MinLength, l.MaxLength),
        evaluate: (l, v) => ConstraintValidation.Of(ConstraintValidation.IsValidLength(v, l.MinLength, l.MaxLength)),
        describe: l => $"length({l.MinLength}, {l.MaxLength})",
        print: (l, host) => l.MinLength == l.MaxLength
            ? $"length({host.Number(l.MinLength)})"
            : $"length({host.Number(l.MinLength)}, {host.Number(l.MaxLength)})",
        decide: WriteVerification.DecideLength,
        writeRelevant: true);

    private static readonly ConstraintKind Required = Row<RequiredConstraint>(
        merge: (_, _) => ConstraintMergeResult.Of(new RequiredConstraint()),
        join: (_, _) => new RequiredConstraint(),
        identical: (_, _) => true,
        hash: _ => 0,
        evaluate: (_, v) => ConstraintValidation.Of(v is not null),
        describe: _ => "required (non-null)",
        print: null);

    private static readonly ConstraintKind Optional = Row<OptionalConstraint>(
        merge: (_, _) => ConstraintMergeResult.Of(new OptionalConstraint()),
        join: (_, _) => new OptionalConstraint(),
        identical: (_, _) => true,
        hash: _ => 0,
        evaluate: (_, _) => ConstraintVerdict.Satisfied, // optional is the opt-out of requiredness; any value (incl. null) is legal
        describe: _ => "optional",
        print: (_, _) => "optional");

    private static readonly ConstraintKind Equality = Row<EqualityConstraint>(
        merge: (a, b) => Equals(a.ExpectedValue, b.ExpectedValue)
            ? ConstraintMergeResult.Of(a)
            : ConstraintMergeResult.Empty,
        join: null,
        identical: (x, y) => Equals(x.ExpectedValue, y.ExpectedValue),
        hash: e => e.ExpectedValue?.GetHashCode() ?? 0,
        evaluate: (eq, v) => ConstraintValidation.Of(Equals(v, eq.ExpectedValue)),
        describe: eq => $"== {eq.ExpectedValue}",
        print: (e, host) => $"equals({host.Literal(e.ExpectedValue)})",
        decide: WriteVerification.DecideEquality,
        writeRelevant: true);

    private static readonly ConstraintKind Pattern = Row<PatternConstraint>(
        // Two different patterns are a conjunction (a string can match both), not bottom:
        // not one pattern, so Unmergeable; AbstractValue keeps both (ConstraintMerge.Coexists).
        merge: (a, b) => string.Equals(a.Pattern, b.Pattern, StringComparison.Ordinal)
            ? ConstraintMergeResult.Of(a)
            : ConstraintMergeResult.Unmergeable,
        join: null,
        identical: (x, y) => string.Equals(x.Pattern, y.Pattern, StringComparison.Ordinal),
        hash: p => StringComparer.Ordinal.GetHashCode(p.Pattern),
        evaluate: (p, v) => ConstraintValidation.Of(ConstraintValidation.IsValidPattern(v, p.Pattern)),
        describe: p => $"pattern({p.Pattern})",
        print: (p, host) => $"pattern(\"{host.EscapeString(p.Pattern)}\")",
        decide: WriteVerification.DecidePattern,
        writeRelevant: true);

    private static readonly ConstraintKind Unique = Row<UniqueConstraint>(
        merge: (a, _) => ConstraintMergeResult.Of(a),
        join: null,
        identical: (_, _) => true,
        hash: _ => 0,
        evaluate: (_, _) => ConstraintVerdict.Satisfied, // cannot validate statically; requires instance set
        describe: _ => "unique",
        print: (_, _) => "unique");

    private static readonly ConstraintKind DefaultValue = Row<DefaultValueConstraint>(
        merge: (a, b) => ConstraintMerge.SameDefault(a.Expression, b.Expression)
            ? ConstraintMergeResult.Of(a)
            : ConstraintMergeResult.Empty,
        join: null,
        identical: (x, y) => ConstraintMerge.SameDefault(x.Expression, y.Expression),
        hash: d => DomainExpressionStructuralComparer.Hash(d.Expression),
        evaluate: (_, _) => ConstraintVerdict.Satisfied, // default-expression does not constrain assignment
        describe: _ => "default(...)",
        print: (dv, host) => $"default({host.Expression(dv.Expression)})");

    private static readonly ConstraintKind Prefixed = Row<PrefixedConstraint>(
        merge: (a, b) => string.Equals(a.Prefix, b.Prefix, StringComparison.Ordinal)
            ? ConstraintMergeResult.Of(a)
            : ConstraintMergeResult.Empty,
        join: null,
        identical: (x, y) => string.Equals(x.Prefix, y.Prefix, StringComparison.Ordinal),
        hash: p => StringComparer.Ordinal.GetHashCode(p.Prefix),
        evaluate: (_, _) => ConstraintVerdict.Satisfied, // a create-time mint, not a value predicate
        describe: p => $"prefixed(\"{p.Prefix}\")",
        print: (p, host) => $"prefixed(\"{host.EscapeString(p.Prefix)}\")");

    private static readonly ConstraintKind Relational = Row<RelationalConstraint>(
        // Same pair: intersect the ordering sets (none left = bottom). A different pair is an
        // independent fact: Unmergeable, kept beside it (ConstraintMerge.Coexists).
        merge: (a, b) => !string.Equals(a.Other, b.Other, StringComparison.Ordinal)
            ? ConstraintMergeResult.Unmergeable
            : (a.Orderings & b.Orderings) is var both and not RelationalOrdering.None
                ? ConstraintMergeResult.Of(a with { Orderings = both })
                : ConstraintMergeResult.Empty,
        // Same pair: union of the orderings; all three (no information) or a different pair drops the axis.
        join: (a, b) => string.Equals(a.Other, b.Other, StringComparison.Ordinal)
            && (a.Orderings | b.Orderings) is var either and not RelationalOrdering.All
                ? a with { Orderings = either }
                : null,
        identical: (x, y) => string.Equals(x.Other, y.Other, StringComparison.Ordinal) && x.Orderings == y.Orderings,
        hash: r => HashCode.Combine(StringComparer.Ordinal.GetHashCode(r.Other), (int)r.Orderings),
        // A relation needs the other property's value; a lone literal cannot decide it.
        evaluate: (_, _) => ConstraintVerdict.Undecided,
        describe: r => $"{RelationalConstraint.Symbol(r.Orderings)} {r.Other}",
        print: null);

    /// <summary>
    /// Every registered kind, derived from the exhaustive <see cref="Of"/> switch so the list
    /// cannot fall out of step with it.
    /// </summary>
    internal static IReadOnlyCollection<ConstraintKind> All { get; } = BuildAll();

    private static ConstraintKind[] BuildAll() =>
        [.. typeof(Constraint).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && typeof(Constraint).IsAssignableFrom(type))
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .Select(type => Of((Constraint)RuntimeHelpers.GetUninitializedObject(type)))];

    /// <summary>The kind row for <paramref name="constraint"/>.</summary>
    public static ConstraintKind Of(Constraint constraint) {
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

    private static ConstraintKind Row<T>(
        Func<T, T, ConstraintMergeResult> merge,
        Func<T, T, Constraint?>? join,
        Func<T, T, bool> identical,
        Func<T, int> hash,
        Func<T, object?, ConstraintVerdict> evaluate,
        Func<T, string> describe,
        Func<T, IConstraintPrintHost, string>? print,
        Func<T, AbstractValue, ConstraintVerdict>? decide = null,
        bool writeRelevant = false) where T : Constraint =>
        new(
            typeof(T),
            (a, b) => merge((T)a, (T)b),
            join is null
                ? (a, b) => identical((T)a, (T)b) ? a : null
                : (a, b) => join((T)a, (T)b),
            (a, b) => identical((T)a, (T)b),
            c => hash((T)c),
            (c, v) => evaluate((T)c, v),
            c => describe((T)c),
            print is null ? null : (c, host) => print((T)c, host),
            decide is null ? ConstraintValidation.Undecided : (c, v) => decide((T)c, v),
            writeRelevant);
}