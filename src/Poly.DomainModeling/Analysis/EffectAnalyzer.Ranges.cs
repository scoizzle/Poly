// EffectAnalyzer partial: the unverified-write channel and derived value range checks.
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;
using Add = Poly.DomainModeling.Ontology.Add;
using Divide = Poly.DomainModeling.Ontology.Divide;
using Multiply = Poly.DomainModeling.Ontology.Multiply;
using Negate = Poly.DomainModeling.Ontology.Negate;
using Subtract = Poly.DomainModeling.Ontology.Subtract;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Analysis;

internal sealed partial class EffectAnalyzer {
    /// <summary>One constraint decided against one stage context's value.</summary>
    private readonly record struct WriteFinding(
        WriteVerdict Verdict, Constraint Constraint, AbstractValue? Value, ValueRange? Length);

    /// <summary>
    /// The unverified-write channel (Q4) for an assign whose value is not a literal or a bare parameter.
    /// The value flows from the effect's postcondition in each stage context; every write-relevant
    /// constraint of the target is decided against it. The write gets exactly ONE verdict, the worst
    /// across constraints and stage contexts (Violated, then Unverified, then Satisfied), so one
    /// finding is reported and one fact recorded, and the write is verified only if every context is
    /// Satisfied. A context with no postcondition is Unverified (unknown bound), never skipped.
    /// <list type="bullet">
    /// <item>Satisfied: silent, counted in <see cref="WriteVerificationFacts.Verified"/>.</item>
    /// <item>Violated: DMEFF008 error (entirely outside).</item>
    /// <item>Undecided with a known value range: DMEFF008 warning ("can fall outside").</item>
    /// <item>Undecided with no range: DMCS003 warning naming the write, the property and the constraint.</item>
    /// </list>
    /// </summary>
    private static void ValidateAssignedValue(
        AnalysisContext context,
        Domain domain,
        AssignEffect assign,
        Entity entity,
        Action? action,
        Property targetProp) {
        var values = AssignedValues(context, domain, assign, entity, action);
        ValidateWrittenValue(
            context, domain, assign, assign.Value,
            $"assign {targetProp.Name} to {StructuralExpressionPrinter.PrintExpression(assign.Value)}",
            targetProp, values, TextLengths.Of(assign.Value, entity, action, domain, context));
    }

    /// <summary>
    /// The create-initializer arm of the same channel (S4): one verdict, one finding and one fact for
    /// the initializer. The expression is inferred in the CREATOR's scope (the entity whose action
    /// creates) with the creating action's parameters in scope — never in the created entity's scope,
    /// where a same-named property would answer with the wrong constraints (A1).
    /// </summary>
    private static void ValidateInitializerValue(
        AnalysisContext context,
        Domain domain,
        PropertyBinding initializer,
        Entity creatorEntity,
        Action? action,
        Entity targetEntity,
        Property targetProp) {
        if (initializer.Expression is Literal literal) {
            ValidateLiteralAgainstConstraints(context, initializer, literal.Value, targetProp, domain);
            return;
        }

        ValidateWrittenValue(
            context, domain, initializer, initializer.Expression,
            $"create {targetEntity.Name} {{ {targetProp.Name}: {StructuralExpressionPrinter.PrintExpression(initializer.Expression)} }}",
            targetProp, InitializerValues(context, domain, initializer, creatorEntity, action),
            TextLengths.Of(initializer.Expression, creatorEntity, action, domain, context));
    }

    /// <summary>
    /// The initializer's value in each stage context (V-18, #809): the value the invariant walk recorded at the
    /// create (<see cref="ActionStageInvariant.InitializerValues"/>), so it reads the guard, branch and assign facts
    /// an assignment reads. A context with no record (a create in a loop body or after an effect the walk does not
    /// model), and a create outside an action body, are judged against declared ranges, never left unverified.
    /// </summary>
    private static IReadOnlyList<AbstractValue?> InitializerValues(
        AnalysisContext context, Domain domain, PropertyBinding initializer, Entity creatorEntity, Action? action) {
        var declared = EffectInvariantAnalyzer.InferValue(initializer.Expression, creatorEntity, action, domain: domain);
        if (action is null || context.GetMetadata<ActionInvariantMetadata>(action) is not { StageContexts.Count: > 0 } meta)
            return [declared];
        return meta.StageContexts
            .Select(ctx => ctx.InitializerValues.FirstOrDefault(v => ReferenceEquals(v.Initializer, initializer))?.Value ?? declared)
            .ToList();
    }

    /// <summary>The shared decision: every write-relevant constraint against every value, worst wins.
    /// <paramref name="length"/> is the assigned expression's length interval (null when it is not a
    /// bounded Text), which a <c>length(...)</c> target is decided against.</summary>
    private static void ValidateWrittenValue(
        AnalysisContext context,
        Domain domain,
        Node errorNode,
        DomainExpression valueExpression,
        string writeText,
        Property targetProp,
        IReadOnlyList<AbstractValue?> values,
        ValueRange? length) {
        WriteFinding? worst = null;
        foreach (var constraint in targetProp.Constraints) {
            if (!ConstraintValidation.IsWriteRelevant(constraint)) continue;
            foreach (var value in values) {
                var finding = new WriteFinding(DecideWrite(constraint, value, valueExpression, length), constraint, value, length);
                // A strictly worse verdict replaces the current one; on an equal rank the FIRST
                // decided value wins, consistent with WriteVerdict.Worst returning `this` on a tie.
                // (Ranks order the Unverified reasons too, so the outcome does not depend on the
                // stage order — review H4.)
                if (worst is null || finding.Verdict.Worst(worst.Value.Verdict) != worst.Value.Verdict)
                    worst = finding;
            }
        }
        if (worst is not { } decided) return;

        ReportWrite(context, errorNode, writeText, targetProp, decided);
        WriteRecorder.Record(
            context, domain, errorNode, targetProp.Name, ConstraintValidation.Describe(decided.Constraint), decided.Verdict);
    }

    /// <summary>
    /// The assigned value in each stage context (null where the postcondition is missing). An effect
    /// outside an action body (entry, exit, a when handler) has no postcondition: its value is inferred
    /// in place against the declared ranges, as a create initializer's is.
    /// </summary>
    private static IReadOnlyList<AbstractValue?> AssignedValues(
        AnalysisContext context, Domain domain, AssignEffect assign, Entity entity, Action? action) {
        if (action is null) {
            var (lo, hi) = EffectInvariantAnalyzer.InferNumericRange(assign.Value, entity, null, null, domain);
            return [lo is null && hi is null ? AbstractValue.Unknown : AbstractValue.From([new RangeConstraint(lo, hi)])];
        }

        var meta = context.GetMetadata<ActionInvariantMetadata>(action);
        if (meta is null || meta.StageContexts.Count == 0) return [null];
        return meta.StageContexts
            .Select(ctx => ctx.Postconditions.FirstOrDefault(p => ReferenceEquals(p.Effect, assign))?.Value)
            .ToList();
    }

    private static WriteVerdict DecideWrite(
        Constraint constraint, AbstractValue? value, DomainExpression assigned, ValueRange? length) {
        if (ConstraintKinds.Of(constraint) is null)
            return WriteVerdict.Unverified(
                UnverifiedReason.NonFlowCheckedKind, DomainModelDiagnosticCodes.ConstraintUndecided);
        if (value is null)
            return WriteVerdict.Unverified(UnverifiedReason.UnknownBound, DomainModelDiagnosticCodes.ConstraintUndecided);
        var decision = ConstraintValidation.Decide(constraint, value);
        // A known length interval decides a Text target the value's own length does not: inside is
        // verified, and anything else is a known length that can fall outside. Row V-08 still owns the
        // error side, so a disjoint interval is a warning, never Violated. The value's own length wins
        // when it proves containment — a stage policy narrowing it makes it the narrower truth.
        if (decision != ConstraintVerdict.Satisfied
            && constraint is LengthConstraint lengthTarget && length is { } declaredLength) {
            decision = WriteVerification.DecideLength(lengthTarget, declaredLength);
            if (decision != ConstraintVerdict.Satisfied)
                return WriteVerdict.Unverified(
                    UnverifiedReason.PossibleViolation, DomainModelDiagnosticCodes.EffectConstraintViolation);
        }
        switch (decision) {
            case ConstraintVerdict.Satisfied:
                return WriteVerdict.Satisfied;
            case ConstraintVerdict.Violated:
                return WriteVerdict.Violated;
            default:
                if (constraint is RangeConstraint && value.NumericRange is not null)
                    return WriteVerdict.Unverified(
                        UnverifiedReason.PossibleViolation, DomainModelDiagnosticCodes.EffectConstraintViolation);
                // A non-range value that carries a bound of the target's own kind has a bound, just not an
                // inside one: say so, rather than that it has none.
                return constraint is not RangeConstraint && value.Constraints.Any(c => c.GetType() == constraint.GetType())
                    ? WriteVerdict.Unverified(
                        UnverifiedReason.PossibleViolation, DomainModelDiagnosticCodes.ConstraintUndecided)
                    : WriteVerdict.Unverified(OpaqueReason(assigned), DomainModelDiagnosticCodes.ConstraintUndecided);
        }
    }

    /// <summary>
    /// Why an expression with no usable range could not be bounded: an operator the interval flow does
    /// not model anywhere in the tree (a call, a remainder, an existential, ...) is named first;
    /// otherwise the modelled node simply lost its bound because an operand has none.
    /// </summary>
    private static UnverifiedReason OpaqueReason(DomainExpression assigned) =>
        HasUnmodelledValue(assigned) ? UnverifiedReason.UnsupportedOperator : UnverifiedReason.UnknownBound;

    /// <summary>True when any node of the expression is an operator the interval flow does not model (pre-order).
    /// The one purity gate: the shared evaluator's X − X cancellation uses it (B7).
    /// A division and a match are still operators it will not duplicate or cancel — a division can throw,
    /// a match can read a leaf — even though both now carry a value interval (#1040).</summary>
    internal static bool HasUnmodelledOperator(DomainExpression expression) => expression switch {
        Add add => HasUnmodelledOperator(add.Left) || HasUnmodelledOperator(add.Right),
        Subtract sub => HasUnmodelledOperator(sub.Left) || HasUnmodelledOperator(sub.Right),
        Multiply mul => HasUnmodelledOperator(mul.Left) || HasUnmodelledOperator(mul.Right),
        Negate negate => HasUnmodelledOperator(negate.Operand),
        MemberAccess member => HasUnmodelledOperator(member.Target),
        PropertyAccess or ParameterAccess or RelationshipNavigation or Literal => false,
        _ => true,
    };

    /// <summary>True when any VALUE node of the expression has no interval transfer of its own — a call, a
    /// remainder, an existential, …: the reason the write has no range names an operator rather than a
    /// missing bound. Division and match have transfers since #1040, so this walk recurses through them; a
    /// division whose divisor can be 0 is a missing bound (#502 owns the zero case), not an unmodelled
    /// operator.</summary>
    internal static bool HasUnmodelledValue(DomainExpression expression) => expression switch {
        Add add => HasUnmodelledValue(add.Left) || HasUnmodelledValue(add.Right),
        Subtract sub => HasUnmodelledValue(sub.Left) || HasUnmodelledValue(sub.Right),
        Multiply mul => HasUnmodelledValue(mul.Left) || HasUnmodelledValue(mul.Right),
        Divide divide => HasUnmodelledValue(divide.Left) || HasUnmodelledValue(divide.Right),
        Negate negate => HasUnmodelledValue(negate.Operand),
        MatchExpr match => match.Arms.Any(a => HasUnmodelledValue(a.Value)) || HasUnmodelledValue(match.Else),
        MemberAccess member => HasUnmodelledValue(member.Target),
        PropertyAccess or ParameterAccess or RelationshipNavigation or Literal => false,
        _ => true,
    };

    private static void ReportWrite(
        AnalysisContext context, Node errorNode, string writeText, Property targetProp, WriteFinding finding) {
        var constraint = finding.Constraint;
        var described = ConstraintValidation.Describe(constraint);
        var numeric = finding.Value?.NumericRange;
        switch (finding.Verdict.Outcome) {
            case WriteOutcome.Violated:
                context.ReportError(
                    errorNode,
                    numeric is { } nr && constraint is RangeConstraint
                        ? $"Assigned expression value range [{FormatBound(nr.Min, lower: true)}, {FormatBound(nr.Max, lower: false)}] is entirely outside " +
                          $"constraint {described} on property '{targetProp.Name}'."
                        : $"Constraint {described} on property '{targetProp.Name}' has a bound that cannot be ordered against a number, so no assigned value can satisfy it.",
                    finding.Verdict.Code!);
                break;
            case WriteOutcome.Unverified when finding.Verdict.Reason == UnverifiedReason.PossibleViolation && numeric is { } range:
                context.ReportWarning(
                    errorNode,
                    $"Assigned expression value range [{FormatBound(range.Min, lower: true)}, {FormatBound(range.Max, lower: false)}] can fall outside " +
                    $"constraint {described} on property '{targetProp.Name}'.",
                    finding.Verdict.Code!);
                break;
            case WriteOutcome.Unverified when finding.Verdict.Reason == UnverifiedReason.PossibleViolation
                && constraint is LengthConstraint && finding.Length is { } length:
                context.ReportWarning(
                    errorNode,
                    $"Assigned expression length [{FormatLengthBound(length.Min, lower: true)}, {FormatLengthBound(length.Max, lower: false)}] can fall outside " +
                    $"constraint {described} on property '{targetProp.Name}'.",
                    finding.Verdict.Code!);
                break;
            case WriteOutcome.Unverified:
                context.ReportWarning(
                    errorNode,
                    $"Cannot verify '{writeText}' against constraint " +
                    $"{described} on property '{targetProp.Name}': {UnverifiedReasonText.Of(finding.Verdict.Reason)}.",
                    finding.Verdict.Code!);
                break;
        }
    }

    /// <summary>A length endpoint as text. A string's length cannot exceed <see cref="int.MaxValue"/>, so
    /// that is the exact open side a Text with no <c>length(...)</c> carries; it prints as <c>+∞</c>.</summary>
    private static string FormatLengthBound(decimal? bound, bool lower) =>
        bound is not { } value ? (lower ? "0" : "+∞")
        : !lower && value >= int.MaxValue ? "+∞"
        : FormatRangeValue(value);

    private static bool IsRangeSubsumed(RangeConstraint inner, RangeConstraint outer) {
        // #367: a bound that is not a number is never ordered, so it is never subsumed (the old
        // Convert.ToDouble path threw and answered false). A numeric bound keeps master's fallback.
        if (!IsNumericBound(inner.Minimum) || !IsNumericBound(inner.Maximum)
            || !IsNumericBound(outer.Minimum) || !IsNumericBound(outer.Maximum))
            return false;
        // Exact: an absent inner side is −∞/ +∞, so an inner side can only be inside a bounded outer
        // side when it is itself bounded.
        var lowerOk = outer.Minimum is null
            || (inner.Minimum is not null && ConstraintMerge.TryCompare(inner.Minimum, outer.Minimum) is >= 0);
        var upperOk = outer.Maximum is null
            || (inner.Maximum is not null && ConstraintMerge.TryCompare(inner.Maximum, outer.Maximum) is <= 0);
        return lowerOk && upperOk;
    }

    private static bool IsNumericBound(object? bound) => bound is null || ConstraintMerge.IsNumeric(bound);
}