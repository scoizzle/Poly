using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>The shape of a workspace entity policy that constrains construction (#1596/#1649).</summary>
internal enum InvariantShape { None, Relation, LengthConstraint, Implication, Conjunction }

/// <summary>
/// The construction-invariant classification of one entity policy: enforced in <c>Create</c>,
/// left as an action <c>require</c> predicate, or refused because a construction-invariant
/// shape reads a form the factory cannot soundly evaluate (#1649).
/// </summary>
internal sealed record ConstructionInvariantClassification(
    bool IsInvariant,
    InvariantShape Shape,
    string? UnsupportedReason)
{
    internal static readonly ConstructionInvariantClassification Predicate =
        new(false, InvariantShape.None, null);
}

/// <summary>
/// One classifier read by lowering and analysis, so the guard a factory emits and the diagnostic
/// analysis refuses can never disagree (#1649). A workspace construction invariant (#1596) is an
/// entity policy over the instance's own scalar fields and inputs, in one of the shapes that
/// constrains construction rather than classifying a runtime predicate:
/// <list type="bullet">
/// <item>a relation between two distinct own members (<c>startLine &lt;= endLine</c>);</item>
/// <item>a value-shape constraint through a pure function such as <c>Length</c>
/// (<c>Length(sha) == 40 or Length(sha) == 64</c>);</item>
/// <item>an implication guarded by a state flag (<c>not hasRun or run is not null</c>);</item>
/// <item>a conjunction of own-field predicates (<c>confidence is Inferred and coverage is Partial</c>).</item>
/// </list>
/// Boolean logic is normalized (negation pushed inward by De Morgan, double negation removed,
/// comparisons complemented) so logically equivalent spellings classify the same.
/// A to-one reference supplied through <c>Create</c> may be read through a single hop: a scalar or
/// policy on a constructor-supplied target is evaluated on the constructed instance after the
/// constructor stored its fields and before peers are attached. A construction-invariant shape that
/// reads a navigation and cannot be soundly enforced in <c>Create</c> (a cross-entity path beyond the
/// supplied reference, or a collection/quantifier, owned access or parameter read through a
/// navigation) is refused at analysis with a positioned diagnostic instead of being silently skipped.
/// Everything master classified as a plain action predicate stays a predicate with no diagnostic:
/// classification predicates (<c>Available: policy { implemented }</c>,
/// <c>CanWrite: policy { role is Owner or role is Editor }</c>), collection/quantifier reads on the
/// entity's own collections, owned or parameter reads, and references to another same-entity policy,
/// enforced only by an action's <c>require</c>. A policy that reads action-initialized state is a
/// construction invariant only in implication shape.
/// </summary>
internal static class ConstructionInvariantFacts {
    internal static ConstructionInvariantClassification Classify(
        Entity entity, EntityStructureMetadata structure, Policy policy,
        IReadOnlyList<Property>? effectiveProperties = null) {
        if (policy.IsInlineGuard)
            return ConstructionInvariantClassification.Predicate;

        var properties = effectiveProperties ?? entity.Properties;
        var policyNames = entity.Policies
            .Where(static p => !p.IsInlineGuard)
            .Select(static p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        var boolProperties = properties
            .Where(static p => string.Equals(p.Type.TypeName, "Boolean", StringComparison.Ordinal))
            .Select(static p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        var propertyNames = properties.Select(static p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        var navigationNames = entity.Navigations.Select(static n => n.Name)
            .ToHashSet(StringComparer.Ordinal);
        var memberNames = new HashSet<string>(propertyNames, StringComparer.Ordinal);
        memberNames.UnionWith(navigationNames);
        var suppliedNavigations = structure.CreateSlots
            .Where(static slot => slot.Shape == CreateSlotShape.Reference && slot.Kind != CreateSlotKind.ActionInitialized)
            .Select(static slot => slot.Name)
            .ToHashSet(StringComparer.Ordinal);
        var createInputs = structure.CreateSlots
            .Where(static slot => slot.Kind != CreateSlotKind.ActionInitialized)
            .Select(static slot => slot.Name)
            .ToHashSet(StringComparer.Ordinal);

        var members = new HashSet<string>(StringComparer.Ordinal);
        var readsActionState = false;
        var hasLengthCall = false;
        var excludedPredicate = false;
        string? unsupportedNavigation = null;
        void UnsupportedNavigation(string reason) => unsupportedNavigation ??= reason;

        void WalkTarget(DomainExpression expression) {
            switch (expression) {
                case RelationshipNavigation:
                    UnsupportedNavigation("reads a cross-entity path beyond the supplied to-one reference");
                    return;
                case AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr or Exists or NotExists:
                    UnsupportedNavigation("reads a collection/quantifier through a navigation");
                    return;
                case OwnedAccess:
                    UnsupportedNavigation("reads an owned value access through a navigation");
                    return;
                case ParameterAccess:
                    UnsupportedNavigation("reads an action parameter through a navigation");
                    return;
                default:
                    foreach (var child in expression.Children.OfType<DomainExpression>())
                        WalkTarget(child);
                    return;
            }
        }

        void Walk(DomainExpression expression) {
            switch (expression) {
                case AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr or Exists or NotExists:
                    excludedPredicate = true;
                    return;
                case RelationshipNavigation navigation:
                    if (!navigationNames.Contains(navigation.RelationshipName)
                        || !suppliedNavigations.Contains(navigation.RelationshipName)) {
                        UnsupportedNavigation($"reads navigation '{navigation.RelationshipName}' that is not a constructor-supplied to-one reference");
                        return;
                    }
                    members.Add(navigation.RelationshipName);
                    WalkTarget(navigation.TargetProperty);
                    return;
                case OwnedAccess:
                    excludedPredicate = true;
                    return;
                case ParameterAccess:
                    excludedPredicate = true;
                    return;
                case PropertyAccess property:
                    if (policyNames.Contains(property.Name)) {
                        excludedPredicate = true;
                        return;
                    }
                    if (propertyNames.Contains(property.Name)) {
                        members.Add(property.Name);
                        if (!createInputs.Contains(property.Name))
                            readsActionState = true;
                        return;
                    }
                    if (navigationNames.Contains(property.Name)) {
                        if (!suppliedNavigations.Contains(property.Name))
                            UnsupportedNavigation($"reads navigation '{property.Name}' that is not a constructor-supplied to-one reference");
                        else
                            members.Add(property.Name);
                    }
                    return;
                case FunctionCall call:
                    if (string.Equals(call.Name, "Length", StringComparison.Ordinal))
                        hasLengthCall = true;
                    foreach (var child in call.Children.OfType<DomainExpression>())
                        Walk(child);
                    return;
                default:
                    foreach (var child in expression.Children.OfType<DomainExpression>())
                        Walk(child);
                    return;
            }
        }

        Walk(policy.Expression);
        var shape = ClassifyShape(Normalize(policy.Expression), memberNames, boolProperties);
        if (shape == InvariantShape.None)
            return ConstructionInvariantClassification.Predicate;
        if (excludedPredicate)
            return ConstructionInvariantClassification.Predicate;
        if (unsupportedNavigation is not null)
            return new ConstructionInvariantClassification(false, shape, unsupportedNavigation);
        if (members.Count == 0)
            return ConstructionInvariantClassification.Predicate;
        if (readsActionState && shape != InvariantShape.Implication)
            return ConstructionInvariantClassification.Predicate;
        if (members.Count == 1 && shape != InvariantShape.LengthConstraint)
            return ConstructionInvariantClassification.Predicate;
        if (shape == InvariantShape.LengthConstraint && !hasLengthCall)
            return ConstructionInvariantClassification.Predicate;
        return new ConstructionInvariantClassification(true, shape, null);

        static DomainExpression Normalize(DomainExpression expression) => Rewrite(expression, false);

        static DomainExpression Rewrite(DomainExpression expression, bool negated) {
            switch (expression) {
                case Poly.DomainModeling.Ontology.Not not:
                    return Rewrite(not.Operand, !negated);
                case Poly.DomainModeling.Ontology.And and:
                    return negated
                        ? new Or(Rewrite(and.Left, true), Rewrite(and.Right, true))
                        : new And(Rewrite(and.Left, false), Rewrite(and.Right, false));
                case Poly.DomainModeling.Ontology.Or or:
                    return negated
                        ? new And(Rewrite(or.Left, true), Rewrite(or.Right, true))
                        : new Or(Rewrite(or.Left, false), Rewrite(or.Right, false));
                case Comparison comparison:
                    return new Comparison(comparison.Left, comparison.Right, negated ? Negate(comparison.Kind) : comparison.Kind);
                default:
                    return negated ? new Not(expression) : expression;
            }
        }

        static ComparisonKind Negate(ComparisonKind kind) => kind switch {
            ComparisonKind.Equal => ComparisonKind.NotEqual,
            ComparisonKind.NotEqual => ComparisonKind.Equal,
            ComparisonKind.LessThan => ComparisonKind.GreaterThanOrEqual,
            ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThan,
            ComparisonKind.GreaterThan => ComparisonKind.LessThanOrEqual,
            ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThan,
            _ => kind,
        };

        static InvariantShape ClassifyShape(
            DomainExpression expression, IReadOnlySet<string> members, IReadOnlySet<string> bools) {
            switch (expression) {
                case Comparison comparison:
                    return DistinctMembers(comparison, members) >= 2
                        ? InvariantShape.Relation
                        : IsLengthComparison(comparison, members) ? InvariantShape.LengthConstraint : InvariantShape.None;
                case Poly.DomainModeling.Ontology.Or or:
                    return IsImplicationSide(or.Left, bools) || IsImplicationSide(or.Right, bools)
                        ? InvariantShape.Implication
                        : IsLengthOnly(or, members) ? InvariantShape.LengthConstraint : InvariantShape.None;
                case Poly.DomainModeling.Ontology.And and:
                    return IsFieldConjunction(and, members, bools)
                        ? InvariantShape.Conjunction
                        : InvariantShape.None;
                default:
                    return InvariantShape.None;
            }
        }

        static bool IsImplicationSide(DomainExpression side, IReadOnlySet<string> bools) =>
            side is Poly.DomainModeling.Ontology.Not
            || side is PropertyAccess property && bools.Contains(property.Name)
            || side is Poly.DomainModeling.Ontology.Or or
                && (IsImplicationSide(or.Left, bools) || IsImplicationSide(or.Right, bools));

        static bool IsFieldConjunction(
            DomainExpression expression, IReadOnlySet<string> members, IReadOnlySet<string> bools) {
            switch (expression) {
                case Poly.DomainModeling.Ontology.And and:
                    return IsFieldConjunction(and.Left, members, bools)
                        && IsFieldConjunction(and.Right, members, bools);
                case Poly.DomainModeling.Ontology.Not not:
                    return IsFieldConjunction(not.Operand, members, bools);
                case PropertyAccess property:
                    return bools.Contains(property.Name);
                case Comparison comparison:
                    return MentionsOwnMember(comparison, members);
                default:
                    return false;
            }
        }

        static bool IsLengthOnly(DomainExpression expression, IReadOnlySet<string> members) => expression switch {
            Poly.DomainModeling.Ontology.Or or => IsLengthOnly(or.Left, members) && IsLengthOnly(or.Right, members),
            Comparison comparison => IsLengthComparison(comparison, members),
            _ => false,
        };

        static bool IsLengthComparison(Comparison comparison, IReadOnlySet<string> members) =>
            (ContainsLength(comparison.Left) || ContainsLength(comparison.Right))
            && MentionsOwnMember(comparison, members)
            && !MembersOf(comparison, members).Any(member => !members.Contains(member));

        static bool ContainsLength(DomainExpression expression) =>
            expression is FunctionCall { Name: "Length" }
            || expression.Children.OfType<DomainExpression>().Any(ContainsLength);

        static bool MentionsOwnMember(DomainExpression expression, IReadOnlySet<string> members) =>
            MembersOf(expression, members).Any(members.Contains);

        static IEnumerable<string> MembersOf(DomainExpression expression, IReadOnlySet<string> members) {
            if (expression is PropertyAccess property)
                return [property.Name];
            if (expression is RelationshipNavigation navigation)
                return [navigation.RelationshipName];
            if (expression is FunctionCall { Name: "Length" })
                return expression.Children.OfType<DomainExpression>().SelectMany(child => MembersOf(child, members));
            if (expression is Literal or ParameterAccess or OwnedAccess
                or AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr or Exists or NotExists)
                return [];
            return expression.Children.OfType<DomainExpression>().SelectMany(child => MembersOf(child, members));
        }

        static int DistinctMembers(Comparison comparison, IReadOnlySet<string> members) =>
            MembersOf(comparison, members)
                .Where(members.Contains)
                .Distinct(StringComparer.Ordinal)
                .Count();
    }
}
