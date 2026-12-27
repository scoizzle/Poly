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
/// A to-one reference supplied through <c>Create</c> may be read through a single hop: a scalar or
/// policy on a constructor-supplied target is evaluated on the constructed instance after the
/// constructor stored its fields and before peers are attached. Any other construction-invariant
/// shape that reads a collection/quantifier, a cross-entity path beyond the supplied reference, a
/// parameter, an owned value or another policy on the same entity is refused at analysis with a
/// positioned diagnostic instead of being silently skipped. Classification predicates
/// (<c>Available: policy { implemented }</c>, <c>CanWrite: policy { role is Owner or role is Editor }</c>)
/// and collection-aggregate predicates stay predicates, enforced only by an action's <c>require</c>.
/// A policy that reads action-initialized state is a construction invariant only in implication shape.
/// </summary>
internal static class ConstructionInvariantFacts {
    internal static ConstructionInvariantClassification Classify(
        Entity entity, EntityStructureMetadata structure, Policy policy) {
        if (policy.IsInlineGuard)
            return ConstructionInvariantClassification.Predicate;

        var policyNames = entity.Policies
            .Where(static p => !p.IsInlineGuard)
            .Select(static p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        var boolProperties = entity.Properties
            .Where(static p => string.Equals(p.Type.TypeName, "Boolean", StringComparison.Ordinal))
            .Select(static p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        var propertyNames = entity.Properties.Select(static p => p.Name)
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
        string? unsupported = null;
        void Unsupported(string reason) => unsupported ??= reason;

        void WalkTarget(DomainExpression expression) {
            switch (expression) {
                case RelationshipNavigation:
                    Unsupported("reads a cross-entity path beyond the supplied to-one reference");
                    return;
                case AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr or Exists or NotExists:
                    Unsupported("reads a collection/quantifier through a navigation");
                    return;
                case OwnedAccess:
                    Unsupported("reads an owned value access through a navigation");
                    return;
                case ParameterAccess:
                    Unsupported("reads an action parameter through a navigation");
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
                    Unsupported("reads a collection/quantifier");
                    return;
                case RelationshipNavigation navigation:
                    if (!navigationNames.Contains(navigation.RelationshipName)
                        || !suppliedNavigations.Contains(navigation.RelationshipName)) {
                        Unsupported($"reads navigation '{navigation.RelationshipName}' that is not a constructor-supplied to-one reference");
                        return;
                    }
                    members.Add(navigation.RelationshipName);
                    WalkTarget(navigation.TargetProperty);
                    return;
                case OwnedAccess:
                    Unsupported("reads an owned value access");
                    return;
                case ParameterAccess:
                    Unsupported("reads an action parameter");
                    return;
                case PropertyAccess property:
                    if (policyNames.Contains(property.Name)) {
                        Unsupported($"references policy '{property.Name}'");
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
                            Unsupported($"reads navigation '{property.Name}' that is not a constructor-supplied to-one reference");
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
        var shape = ClassifyShape(policy.Expression, memberNames, boolProperties);
        if (shape == InvariantShape.None)
            return ConstructionInvariantClassification.Predicate;
        if (unsupported is not null)
            return new ConstructionInvariantClassification(false, shape, unsupported);
        if (members.Count == 0)
            return ConstructionInvariantClassification.Predicate;
        if (readsActionState && shape != InvariantShape.Implication)
            return ConstructionInvariantClassification.Predicate;
        if (members.Count == 1 && shape != InvariantShape.LengthConstraint)
            return ConstructionInvariantClassification.Predicate;
        if (shape == InvariantShape.LengthConstraint && !hasLengthCall)
            return ConstructionInvariantClassification.Predicate;
        return new ConstructionInvariantClassification(true, shape, null);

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
