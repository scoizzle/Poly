using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Access: property, parameter, literal and owned-member reads.

public sealed partial class DomainExpressionLoweringPass {
    protected override LoweredExpression PropertyAccess(PropertyAccess p) {
        // Session ident folds (clocks) and Guid through LowerDefaultExpression.
        // Bare fragments without those tables stay Member so analysis can fail
        // closed on unknown property.
        var runtime = EffectLoweringPass.LowerDefaultExpression(
            p, typeHint: null, EffectiveMeaning, EffectiveForms);
        if (runtime is not null) return LoweredExpression.Of(runtime);

        // An actor key/claim read inside the actor entity's own policy body (#1504 slice 5):
        // principal-sourced (claims first, stored row fallback) like actor.<Member>.
        if (_analysis.GetMetadata<ActorSelfPropertyMetadata>(p) is { } actorSelf)
            return LowerActorSelfProperty(actorSelf);

        // A name analysis resolved to a named policy is a call to the generated result-typed
        // policy method (#1549). This precedes the parameter table: a policy wins over a
        // same-named action parameter, matching the named `require` rule (analysis stamped the node).
        if (_analysis.GetMetadata<PolicyReferenceMetadata>(p) is { } policyReference) {
            if (InlineFactPolicy(policyReference) is { } inlined)
                return inlined;
            if (_analysis.GetMetadata<ActorAuthorizationMetadata>(_domain)?.Policies.FirstOrDefault(candidate =>
                    candidate.Kind == ActorPolicyKind.PrincipalOnly
                    && candidate.PrincipalEvaluatorMethodName is not null
                    && string.Equals(candidate.EntityName, policyReference.Owner.Name, StringComparison.Ordinal)
                    && string.Equals(candidate.PolicyName, policyReference.Policy.Name, StringComparison.Ordinal))
                is { } principalOnly) {
                return LoweredExpression.Of(new Invoke(
                    new Member(new NamedTypeReference(policyReference.Owner.Name), principalOnly.PrincipalEvaluatorMethodName!),
                    new Parameter(ActorRuntimeNames.PrincipalParameter)));
            }
            return DomainModuleLowering.IsInfalliblePolicy(
                policyReference.Owner, policyReference.Policy, _domain, _analysis)
                ? LoweredExpression.Of(new Invoke(new Member(_currentSubject, policyReference.Policy.Name)))
                : LowerPolicyCall(policyReference.Policy.Name);
        }

        // Parameter-backed names (action parameters, peer binders, loop/function binders)
        // render as the bound parameter, never as a member of the current subject.
        if (_parameters.TryGetValue(p.Name, out var bound))
            return LoweredExpression.Of(bound);
        // Action parameters win over a property of the same name, including
        // inside a quantifier body (the nested pass inherits ActionParameterNames).
        if (_actionParameterNames?.Contains(p.Name) == true)
            return LoweredExpression.Of(new Parameter(p.Name));
        var member = (Node)new Member(_currentSubject, ResolveName(p.Name));
        if (!_suppressNamedMemberUnwrap && TryNamedPropertyRead(p.Name, out var namedType, out var optional, out var baseType)) {
            // A named constrained property is stored as a record struct; expression meaning,
            // guards and SQL read the canonical base scalar. An optional slot is absent when its
            // nullable struct is null, so it reads as a nullable base scalar.
            if (!optional)
                return LoweredExpression.Of(new Member(member, "Value"));
            var optionalBase = new OptionalTypeReference(baseType);
            return LoweredExpression.Of(new Conditional(
                new Equal(member, new Constant(null)),
                new TypeCast(new Constant(null), optionalBase),
                new Member(new Member(member, "Value"), "Value")));
        }
        return LoweredExpression.Of(member);
    }

    private bool TryNamedPropertyRead(string name, out NamedConstrainedType namedType, out bool optional, out Node baseType) {
        namedType = null!;
        optional = false;
        baseType = null!;
        var entity = _domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, _context.SourceEntityName, StringComparison.Ordinal));
        if (entity is null
            || !DirectRelationshipFacts.TryGetProperty(_domain, entity, name, _analysis, out var property)
            || property.Type.NamedType is not { } namedName)
            return false;
        var local = _domain.Types.OfType<NamedConstrainedType>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, namedName, StringComparison.Ordinal));
        if (local is null)
            return false;
        namedType = local;
        optional = property.Constraints.OfType<Ontology.Constraints.OptionalConstraint>().Any();
        baseType = DomainModuleLowering.MapDomainTypeRef(new DomainTypeReference(property.Type.TypeName), _domain, _analysis);
        // Optional named slots stay the nullable base scalar rather than a nullable record struct.
        return !optional;
    }

    /// <summary>Lowers an assign destination without unwrapping a named member (the target stays the struct slot).</summary>
    internal LoweredExpression LowerAssignmentTarget(DomainExpression target, Node subject) {
        var saved = _suppressNamedMemberUnwrap;
        _suppressNamedMemberUnwrap = true;
        try { return LowerExpression(target, subject); }
        finally { _suppressNamedMemberUnwrap = saved; }
    }

    /// <summary>
    /// A named policy of the acting entity that reads an aggregate fact (<see cref="LoweringContext.AggregateFacts"/>)
    /// is lowered inline in its own scope (no action parameters), so the fact parameter replaces the policy method's
    /// loaded-collection read. A fallible policy inlines its checked arithmetic with the failure its result method
    /// would propagate (<see cref="DomainModuleLowering.LowerPolicyInline"/>).
    /// </summary>
    private LoweredExpression? InlineFactPolicy(PolicyReferenceMetadata reference) {
        if (_context.AggregateFacts is not { } facts || _currentSubject is not ThisReference
            || !string.Equals(reference.Owner.Name, _context.ActionEntityName ?? _context.SourceEntityName, StringComparison.Ordinal)
            || _context.InlinedPolicies?.Contains(reference.Policy.Name) == true
            || !DomainModuleLowering.ReadsAggregateFact(reference.Policy.Expression, facts, _analysis))
            return null;
        return DomainModuleLowering.LowerPolicyInline(_context, reference.Owner, reference.Policy);
    }

    protected override LoweredExpression ParameterAccess(ParameterAccess p)
        => LoweredExpression.Of(
            _parameters.TryGetValue(p.Name, out var param) ? param : new Parameter(p.Name));

    protected override LoweredExpression MemberAccess(MemberAccess m) {
        if (_analysis.GetMetadata<ActorMemberMetadata>(m) is { } actorMember)
            return LowerActorMember(m, actorMember);
        if (TryResolvePeerField(m, out var peerField))
            return LoweredExpression.Of(peerField);
        if (_analysis.GetMetadata<CrossDomainMemberReadMetadata>(m) is { } crossDomain)
            return LowerCrossDomainMemberRead(crossDomain);
        var target = Route(m.Target);
        return new LoweredExpression(
            target.Statements,
            target.Variables,
            new Member(target.Value, m.MemberName));
    }

    protected override LoweredExpression Literal(Literal l)
        => LoweredExpression.Of(new Constant(l.Value));

    protected override LoweredExpression OwnedAccess(OwnedAccess oa) =>
        AggregateFact(oa) ?? Route(oa.Inner, new Member(_currentSubject, ResolveName(oa.OwnedName)));

    /// <summary>
    /// Lowers one create/create-in initializer value. A bare name is explicitly bound to the
    /// action owner (<see cref="LoweringContext.SourceEntityName"/>) — never to the target entity
    /// or the generated factory parameter — and an ambiguous bare name that is both a parameter
    /// and an owner member is refused as a compile error.
    /// </summary>
    internal LoweredExpression LowerCreateInitializer(
        DomainExpression expression, DomainTypeReference? targetType, Node ownerSubject) {
        if (expression is PropertyAccess access
            && _analysis.GetMetadata<PolicyReferenceMetadata>(access) is null) {
            var owner = SourceEntity();
            Property? property = null;
            if (owner is not null
                && DirectRelationshipFacts.TryGetProperty(_domain, owner, access.Name, _analysis, out var found))
                property = found;
            var navigation = owner?.Navigations.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, access.Name, StringComparison.Ordinal));
            var hasOwnerMember = property is not null || navigation is not null;
            var hasParameter = _parameters.ContainsKey(access.Name)
                || _actionParameterNames?.Contains(access.Name) == true;
            if (hasOwnerMember && hasParameter)
                throw new InvalidOperationException(
                    $"Create initializer value '{access.Name}' is ambiguous: it is both an action parameter "
                    + $"and a member of entity '{owner!.Name}'. Rename the parameter or the member.");
            if (hasOwnerMember)
                return LoweredExpression.Of(new Member(
                    ownerSubject,
                    property is not null ? access.Name : ResolveName(access.Name)));
        }
        return targetType is null
            ? LowerExpression(expression, ownerSubject)
            : AdaptTo(expression, targetType, ownerSubject);
    }

    /// <summary>Applies the navigation name resolver (DSL nav → generated member name).</summary>
    private string ResolveName(string name) => _navigationNameResolver?.Invoke(name) ?? name;

    /// <summary>
    /// Evaluates a named policy through its result-typed method (#1549). A failure propagates as
    /// <c>FailureKind.Arithmetic</c>: in a guard it carries the guard text, in a result-returning body it
    /// propagates the policy's error, and in a bool predicate body it collapses to <c>false</c>.
    /// </summary>
    private LoweredExpression LowerPolicyCall(string policyName) {
        var result = _names.Next("policyResult");
        var statements = new List<Node> {
            new Assignment(result, new Invoke(new Member(
                _currentSubject,
                DomainModuleLowering.PolicyResultMethodName(policyName)))),
        };
        var failed = new Poly.AbstractSyntax.Nodes.Not(new Member(result, "IsSuccess"));
        if (_context.ActionResultType is { } resultType) {
            var failure = _context.ActiveGuard is not null && ElementPath is { } guardPath
                ? FailureLowering.PropagateWithPath(resultType, result, guardPath)
                : FailureLowering.Propagate(resultType, result);
            statements.Add(new IfStatement(failed, new Block([failure])));
        }
        else if (_context.BoolPredicateFailsClosed) {
            statements.Add(new IfStatement(failed, new Block([new Return(new Constant(false))])));
        }
        else {
            throw new InvalidOperationException(
                $"Policy reference '{policyName}' requires a result-returning or bool-predicate lowering context.");
        }
        return new LoweredExpression(statements, [result], new Member(result, "Value"));
    }
}