using Poly.DomainModeling.Ontology;

using SN = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Relationship navigation: path-prefix hops, binder roots, and the unlinked-treats-as-false predicate shape.

public sealed partial class DomainExpressionLoweringPass {
    protected override LoweredExpression RelationshipNavigation(RelationshipNavigation rn) {
        // A path-prefix comparison (`Rel Prop op value`) parses with the comparison under
        // the navigation. Its left property belongs to the related entity, while its right
        // operand belongs to the enclosing entity scope; lower those separately.
        if (TryPathComparison(rn, out var pathComparison, out var leftPath))
            return LowerPathComparison(pathComparison, leftPath);

        // Peer binder / other parameter-backed path-prefix roots: subject is the
        // parameter node, not Member(this, name). Nested path-prefix under that
        // root is unsupported (analysis rejects; fail loud here for defense).
        if (_parameters.TryGetValue(rn.RelationshipName, out var parameterSubject)) {
            if (ContainsRelationshipNavigation(rn.TargetProperty)) {
                throw new InvalidOperationException(
                    $"Nested path-prefix under binder '{rn.RelationshipName}' is not supported. " +
                    "Use a single peer property (e.g. 'order Code'), not nested navigation.");
            }
            return Route(rn.TargetProperty, parameterSubject);
        }

        // Every hop in a path-prefix is a relationship navigation.
        // Predicate leaves: an unlinked to-one is false. A statement-free predicate
        // leaf is `rel != null && <leaf>`. When the leaf has statements (a quantifier
        // on the target), those statements run only inside `if (rel != null)` after
        // a temp is set to false. Value leaves stay the hop. NullForgiving on the
        // hop is CS8602 only; require gates own DomainResult.Failure
        // ("requires a linked") in BuildActionBodyWithGuards.
        // Collection hops cannot be a singular path-prefix — fail closed (use any/all).
        if (IsCollectionNav(rn.RelationshipName)) {
            throw new InvalidOperationException(
                $"Path-prefix on relationship '{rn.RelationshipName}' requires exactly one linked target. " +
                "Use any/all quantifiers for collections.");
        }
        var relMember = new Member(_currentSubject, ResolveNavName(rn.RelationshipName));
        if (IsPathPrefixPredicate(rn.TargetProperty)) {
            // A navigation to a condition reads its subject through the hop, so the subject is absent when
            // the hop is unlinked (#936). The condition answers that absence itself: a comparison's `!=` is
            // true, an ordering false, `is null` true. No `hop != null &&` wrapper, which would answer false
            // for every operator. Statements (a quantifier leaf) keep the fail-closed shape: false while unlinked.
            var hopGuard = new NotEqual(relMember, new Constant(null));
            Node hopPresence = _subjectPresence is null
                ? hopGuard
                : new SN.And(_subjectPresence, hopGuard);
            var condition = LowerAgainstEntity(
                ResolveRelationshipTarget(rn.RelationshipName),
                rn.TargetProperty,
                new NullForgiving(relMember),
                condition: true,
                subjectPresence: hopPresence);
            if (condition.Statements.Count == 0)
                return condition;
            var t = _names.Next("t");
            var thenBlock = new Block(
                [.. condition.Statements, new Assignment(t, condition.Value)],
                condition.Variables);
            return new LoweredExpression(
                [new Assignment(t, new Constant(false)), new IfStatement(hopPresence, thenBlock)],
                [t],
                t);
        }
        return LowerAgainstEntity(
            ResolveRelationshipTarget(rn.RelationshipName),
            rn.TargetProperty,
            new NullForgiving(relMember));
    }

    private LoweredExpression LowerPathComparison(Comparison comparison, RelationshipNavigation leftPath) {
        var left = Route(leftPath);
        var enumTarget = EnumTargetOf(leftPath);
        var leftPresence = PresenceOf(leftPath, _currentSubject);
        if (PathTarget(leftPath, out var targetEntity, out var targetSubject)
            && RightResolvesInTargetScope(comparison.Right, targetEntity)) {
            var hopPresence = HopPresence(leftPath, _currentSubject);
            var rightPass = EntityPass(targetEntity!.Name);
            // Both operands answer absent while the hop is unlinked (#936): the right
            // operand's target-scope reads share the left path's hop guards.
            rightPass._subjectPresence = hopPresence.Guard;
            var right = enumTarget is { } target
                ? rightPass.AdaptTo(comparison.Right, target, targetSubject)
                : rightPass.LowerExpression(comparison.Right, targetSubject);
            var rightPresence = rightPass.PresenceOf(comparison.Right, targetSubject, targetEntity.Name);
            if (right.Statements.Count > 0 && hopPresence.Guard is { } hopGuard) {
                // Hoisted statements (a quantifier loop, sum) must not run while the hop is
                // unlinked; the result defaults false exactly as the guarded predicate did.
                var t = _names.Next("t");
                var thenBlock = new Block([.. right.Statements, new Assignment(t, right.Value)], right.Variables);
                right = new LoweredExpression(
                    [new Assignment(t, new Constant(false)), new IfStatement(hopGuard, thenBlock)],
                    [t], t);
                rightPresence = ValuePresence.Present;
            }
            return LowerComparisonOperands(
                comparison, leftPath, left, comparison.Right, right, leftPresence, rightPresence, rightPass);
        }
        var rightOuter = enumTarget is { } rightTarget
            ? AdaptTo(comparison.Right, rightTarget, _currentSubject)
            : Route(comparison.Right);
        return LowerComparisonOperands(
            comparison, leftPath, left, comparison.Right, rightOuter, leftPresence);
    }

    private ValuePresence HopPresence(RelationshipNavigation path, Node subject) {
        var guards = new List<Node>();
        var current = subject;
        var entityName = _context.SourceEntityName;
        var throughHop = false;
        DomainExpression hop = path;
        while (hop is RelationshipNavigation navigation) {
            if (_parameters.TryGetValue(navigation.RelationshipName, out var binder)) {
                current = binder;
                entityName = null;
            }
            else {
                var member = new Member(current, ResolveNavName(navigation.RelationshipName));
                guards.Add(new NotEqual(member, new Constant(null!)));
                throughHop = true;
                current = member;
                entityName = EntityOf(entityName)?.Navigations
                        .FirstOrDefault(n => string.Equals(n.Name, navigation.RelationshipName, StringComparison.Ordinal))?
                        .Target.TypeName
                    ?? ResolveRelationshipTarget(navigation.RelationshipName);
            }
            hop = navigation.TargetProperty;
        }
        return guards.Count == 0
            ? ValuePresence.Present
            : new ValuePresence(guards.Count == 1 ? guards[0] : Conjoin(guards), throughHop);
    }

    private static bool TryPathComparison(
        RelationshipNavigation rn, out Comparison comparison, out RelationshipNavigation leftPath) {
        if (rn.TargetProperty is Comparison cmp && cmp.Left is PropertyAccess leaf) {
            comparison = cmp;
            leftPath = new RelationshipNavigation(rn.RelationshipName, leaf) { Location = rn.Location };
            return true;
        }
        if (rn.TargetProperty is RelationshipNavigation nested
            && TryPathComparison(nested, out comparison, out var nestedPath)) {
            leftPath = new RelationshipNavigation(rn.RelationshipName, nestedPath) { Location = rn.Location };
            return true;
        }
        comparison = null!;
        leftPath = null!;
        return false;
    }

    private static bool ContainsRelationshipNavigation(DomainExpression expr) =>
        expr is RelationshipNavigation
        || expr.Children.OfType<DomainExpression>().Any(ContainsRelationshipNavigation);
}