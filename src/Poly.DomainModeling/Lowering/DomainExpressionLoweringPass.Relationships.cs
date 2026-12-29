using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;

using SN = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Relationship navigation: path-prefix hops, binder roots, and the unlinked-treats-as-false predicate shape.

public sealed partial class DomainExpressionLoweringPass {
    protected override LoweredExpression RelationshipNavigation(RelationshipNavigation rn) {
        if (TryResolvePeerField(rn, out var peerField))
            return LoweredExpression.Of(peerField);
        if (AggregateFact(rn) is { } aggregateFact)
            return aggregateFact;
        if (_analysis.GetMetadata<CrossDomainMemberReadMetadata>(rn) is { } crossDomain)
            return LowerCrossDomainMemberRead(crossDomain);
        // A path-prefix comparison (`Rel Prop op value`) parses with the comparison under
        // the navigation. Its left property belongs to the related entity, while its right
        // operand belongs to the enclosing entity scope; lower those separately.
        if (TryPathComparison(rn, out var pathComparison, out var leftPath))
            return LowerPathComparison(pathComparison, leftPath);

        // A parameter/binder-backed path-prefix root resolves through the path-root metadata the
        // analyzer stamped (one analysis model; lowering does not re-decide name precedence). The
        // subject is the bound parameter node, and the target path lowers in the parameter entity's
        // scope so multi-hop paths and policy leaves work inside quantifiers and guards (#1527).
        var rootMeta = PathMetadata(rn);
        if (rootMeta?.ParameterName is { } parameterName) {
            var parameterSubject = ParameterSubject(parameterName);
            return IsPathPrefixPredicate(rn.TargetProperty)
                ? LowerAgainstEntity(rootMeta.TargetEntityName, rn.TargetProperty, parameterSubject, condition: true)
                : LowerAgainstEntity(rootMeta.TargetEntityName, rn.TargetProperty, parameterSubject);
        }
        // Fallback for a synthesized path node (a path comparison's normalized left path) or a
        // lowering context with no metadata: the bound parameter still lowers against its entity.
        if (rootMeta is null && _parameters.TryGetValue(rn.RelationshipName, out var fallbackSubject)) {
            var fallbackEntity = _context.ParameterEntityTypes is { } entityTypes
                && entityTypes.TryGetValue(rn.RelationshipName, out var fallbackTypeName)
                ? fallbackTypeName
                : null;
            if (fallbackEntity is not null) {
                return IsPathPrefixPredicate(rn.TargetProperty)
                    ? LowerAgainstEntity(fallbackEntity, rn.TargetProperty, fallbackSubject, condition: true)
                    : LowerAgainstEntity(fallbackEntity, rn.TargetProperty, fallbackSubject);
            }
            if (ContainsRelationshipNavigation(rn.TargetProperty)) {
                throw new InvalidOperationException(
                    $"Nested path-prefix under binder '{rn.RelationshipName}' is not supported. " +
                    "Use a single peer property (e.g. 'order Code'), not nested navigation.");
            }
            return Route(rn.TargetProperty, fallbackSubject);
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
            // A required to-one is non-nullable, so it needs no null check or wrapper.
            Node? hopGuard = IsRequiredToOne(_context.SourceEntityName, rn.RelationshipName)
                ? null
                : new NotEqual(relMember, new Constant(null));
            Node? hopPresence = hopGuard is null
                ? _subjectPresence
                : _subjectPresence is null
                    ? hopGuard
                    : new SN.And(_subjectPresence, hopGuard);
            var condition = LowerAgainstEntity(
                ResolveRelationshipTarget(rn.RelationshipName),
                rn.TargetProperty,
                relMember,
                condition: true,
                subjectPresence: hopPresence);
            if (condition.Statements.Count == 0 || hopPresence is null)
                return condition;
            // The enclosing `if (hopPresence)` already proves the hop, so the nested condition
            // must not repeat the same null check inside its value.
            var conditionValue = condition.Value;
            while (conditionValue is SN.And and && ReferenceEquals(and.LeftHandValue, hopPresence))
                conditionValue = and.RightHandValue;
            var t = _names.Next("t");
            var thenBlock = new Block(
                [.. condition.Statements, new Assignment(t, conditionValue)],
                condition.Variables);
            return new LoweredExpression(
                [new Assignment(t, new Constant(false)), new IfStatement(hopPresence, thenBlock)],
                [t],
                t);
        }
        return LowerAgainstEntity(
            ResolveRelationshipTarget(rn.RelationshipName),
            rn.TargetProperty,
            relMember);
    }

    private LoweredExpression LowerPathComparison(Comparison comparison, RelationshipNavigation leftPath) {
        var left = Route(leftPath);
        if (TryResolvePeerField(leftPath, out var peerValue)) {
            var peerType = peerValue switch {
                Parameter { TypeReference: NamedTypeReference named } => new DomainTypeReference(named.TypeName),
                Parameter { TypeReference: OptionalTypeReference { InnerType: NamedTypeReference named } } =>
                    new DomainTypeReference(named.TypeName),
                _ => null,
            };
            var peerRight = peerType is not null
                ? AdaptTo(comparison.Right, peerType, _currentSubject)
                : Route(comparison.Right);
            return LowerComparisonOperands(
                comparison, leftPath, left, comparison.Right, peerRight, ValuePresence.Present);
        }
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
            var meta = PathMetadata(navigation);
            var parameterName = meta?.ParameterName
                ?? (meta is null && _parameters.ContainsKey(navigation.RelationshipName) ? navigation.RelationshipName : null);
            if (parameterName is not null) {
                current = ParameterSubject(parameterName);
                entityName = meta?.TargetEntityName
                    ?? (_context.ParameterEntityTypes is { } entityTypes
                        && entityTypes.TryGetValue(parameterName, out var entityType) ? entityType : null);
            }
            else {
                var member = new Member(current, ResolveNavName(navigation.RelationshipName));
                var requiredHop = IsRequiredToOne(entityName, navigation.RelationshipName);
                if (!requiredHop) {
                    guards.Add(new NotEqual(member, new Constant(null!)));
                    throughHop = true;
                }
                current = member;
                entityName = meta?.TargetEntityName
                    ?? EntityOf(entityName)?.Navigations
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

    private bool TryPathComparison(
        RelationshipNavigation rn, out Comparison comparison, out RelationshipNavigation leftPath) {
        if (rn.TargetProperty is Comparison cmp && cmp.Left is PropertyAccess leaf) {
            comparison = cmp;
            leftPath = new RelationshipNavigation(rn.RelationshipName, leaf) { Location = rn.Location };
            InheritPathMetadata(leftPath, rn);
            return true;
        }
        if (rn.TargetProperty is RelationshipNavigation nested
            && TryPathComparison(nested, out comparison, out var nestedPath)) {
            leftPath = new RelationshipNavigation(rn.RelationshipName, nestedPath) { Location = rn.Location };
            InheritPathMetadata(leftPath, rn);
            return true;
        }
        comparison = null!;
        leftPath = null!;
        return false;
    }

    /// <summary>Carries the shared analysis path-root stamp onto a synthesized comparison-path node.</summary>
    private void InheritPathMetadata(DomainExpression synthesized, DomainExpression original) {
        if (PathMetadata(original) is { } metadata)
            _pathMetadataOverrides[synthesized] = metadata;
    }

    private static bool ContainsRelationshipNavigation(DomainExpression expr) =>
        expr is RelationshipNavigation
        || expr.Children.OfType<DomainExpression>().Any(ContainsRelationshipNavigation);
}