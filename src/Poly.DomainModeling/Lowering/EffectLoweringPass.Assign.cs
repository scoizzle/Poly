using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;

using Syntactic = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Ontology.Effects;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Meaning;
using Poly.Interpretation;

namespace Poly.DomainModeling.Lowering;

// AssignEffect and its assign-time constraint-check machinery.
public sealed partial class EffectLoweringPass {
    protected override Node Assign(AssignEffect a) {
        if (a.Target is PropertyAccess stampTarget
            && DomainModuleLowering.FindActorStampNavigation(_entity, _domain, stampTarget.Name) is { } stampNav) {
            var actorValue = _expressionPass.LowerExpression(a.Value, Subject);
            var stampCall = new Invoke(
                new Member(Subject, DomainModuleLowering.ActorStampMethodName(stampNav)),
                [actorValue.Value]);
            return LoweredExpression.Before([actorValue], stampCall);
        }
        var target = _expressionPass.LowerAssignmentTarget(a.Target, Subject);
        // The target property decides the value's type: enum members, string literals,
        // the default(...) fold, Decimal literals and clock/session folds all adapt here.
        var assignProp = a.Target is PropertyAccess propAccess
            && DirectRelationshipFacts.TryGetProperty(_domain, _entity, propAccess.Name, _analysis, out var resolvedProp)
                ? resolvedProp
                : null;
        var value = assignProp is not null
            ? _expressionPass.AdaptTo(a.Value, assignProp.Type, Subject)
            : _expressionPass.LowerExpression(a.Value, Subject);

        // Date arithmetic (DueDate + 14 → AddDays) is lowered by the expression
        // pass (Add/Subtract) so it applies in every context — nothing more here.

        if (_analysis.GetMetadata<AssignedMemberConversionMetadata>(a) is { } conversion) {
            value = value with {
                Value = new Invoke(
                    new Member(value.Value, conversion.MethodName),
                    [.. conversion.Arguments.Select(arg =>
                        new Member(new NamedTypeReference(arg.TypeName), arg.MemberName))])
            };
        }

        // Item 6: assign-time required/range/length/pattern/enum (+ unique) in the
        // same Lower tree as simulate + C# print. Evaluate RHS once, fail-before-
        // mutate, then assign (EnsureUnique when unique).
        var uniqueName = assignProp is not null && IsUniqueProperty(assignProp.Name)
            ? assignProp.Name
            : null;
        var declaredKey = assignProp is not null && DomainModuleLowering.DeclaredKeyStorageBacked(_domain)
            ? DomainModuleLowering.DeclaredKeyProperties(_entity, _domain, _analysis)
            : null;
        var declaredKeyTarget = declaredKey is not null && assignProp is not null
            && declaredKey.Any(property => string.Equals(property.Name, assignProp.Name, StringComparison.Ordinal))
                ? assignProp
                : null;

        // A value read through an unlinked optional hop is absent (#936): an optional target stores absent,
        // a required target fails the same Required the assign guard gives a null value. The value is read
        // only on the present branch, so an unlinked hop is never dereferenced.
        var presence = _expressionPass.PresenceOf(a.Value, Subject);
        var requiredTarget = assignProp is not null && EntityStructureAnalyzer.IsRequired(assignProp);
        var optionalMatch = ContainsOptionalMatch(a.Value);
        // A match over an absent-able arm lowers to an optional local; the guard above proves it has a value,
        // so the present branch writes the target's own type (the word the printed module declares).
        if (requiredTarget && presence.Guard is not null && optionalMatch)
            value = value with {
                Value = new TypeCast(value.Value,
                    DomainModuleLowering.MapDomainTypeRef(assignProp!.Type, _domain, _analysis))
            };

        var guardFacts = GuardFactsFor(a.Value);
        var needsConstraintWrap = assignProp is not null
            && HasAssignableConstraints(assignProp)
            && !SatisfiesAssignConstraints(assignProp, value.Value)
            && !CopiesStrongerGuardClosedProperty(assignProp, a, value)
            && !(guardFacts is not null && GuardsDischargeAll(assignProp, guardFacts));
        // #1644: normalize a DateTime property write to its UTC instant at the assignment boundary.
        var storedValue = assignProp is not null && DateTimeNormalization.IsDateTimeType(assignProp.Type.TypeName)
            ? DateTimeNormalization.ToUtc(value.Value)
            : value.Value;
        var namedTarget = assignProp is not null && ConstraintRules.IsNamedStructMember(_domain, assignProp);
        Func<Node, Node>? wrapForTarget = namedTarget
            ? value => WrapNamedMemberValue(value, assignProp!, optionalTarget: assignProp!.Constraints.OfType<OptionalConstraint>().Any())
            : null;
        var assignment = uniqueName is null && declaredKeyTarget is null && !needsConstraintWrap && !namedTarget
            ? new Assignment(target.Value, storedValue)
            : WrapConstrainedAssign(
                target.Value,
                needsConstraintWrap ? assignProp : null,
                storedValue,
                uniqueName,
                declaredKeyTarget,
                declaredKey,
                _expressionPass.MayBeAbsent(a.Value, name => _binderEntities?.GetValueOrDefault(name)),
                guardFacts,
                wrapForTarget);

        if (presence.Guard is not null && (presence.ThroughHop || (requiredTarget && optionalMatch))) {
            Node absent = requiredTarget
                ? AssignConstraintFailure(ConstraintCheckWriter.FailureSpec(
                    ConstraintCheckWriter.RequiredCheck(assignProp!.Name, new Constant(null)),
                    _entity.Name, assignProp.Name, _domain.Name))
                // The absent value is the slot's own null, never the word 0 a bare null constant is in a
                // value-type slot: an optional Number target stores absent, as the printed C# does.
                : new Assignment(target.Value, assignProp is null
                    ? new Constant(null)
                    : namedTarget
                        ? WrapNamedMemberValue(new Constant(null), assignProp, optionalTarget: true)
                        : TargetTypeAdapter.Adapt(new Constant(null), assignProp.Type, _context));
            assignment = new IfStatement(presence.Guard, new Block([assignment]), new Block([absent]));
        }

        return LoweredExpression.Before([target, value], assignment);
    }
    /// <summary>Wraps a base scalar value into its named constrained struct (nullable for an optional slot).</summary>
    private static Node WrapNamedMemberValue(Node value, Property property, bool optionalTarget) {
        var named = new NamedTypeReference(property.Type.NamedType!);
        if (!optionalTarget)
            return new New(named, [value]);
        if (value is Constant { Value: null })
            return new Constant(null);
        return new Conditional(
            new Equal(value, new Constant(null)),
            new Constant(null),
            new New(named, [value]));
    }

    /// <summary>
    /// True when <paramref name="value"/> is, or contains, a <c>match</c> whose analysed type can be absent. Such a
    /// match lowers to an optional local, so a required assign target needs the present value's own type on the
    /// guarded branch (the guard proves the local has a value).
    /// </summary>
    private bool ContainsOptionalMatch(DomainExpression value) =>
        (value is MatchExpr match && _analysis.GetMetadata<MatchTypingMetadata>(match) is { Unified.Optional: true })
        || value.Children.OfType<DomainExpression>().Any(ContainsOptionalMatch);

    /// <summary>
    /// True when a constant/enum-member RHS provably satisfies every emit-time
    /// constraint on the property, so the assignment needs no fail-before-mutate
    /// wrap. Non-constant RHS, unique properties, and any unsatisfied check keep
    /// the wrap.
    /// </summary>
    private bool SatisfiesAssignConstraints(Property prop, Node value) {
        if (IsUniqueProperty(prop.Name))
            return false;
        // D14: a constant RHS that provably satisfies a bound is not checked again.
        // Anything this loop cannot prove (an equality guard, a non-constant RHS, an
        // unknown constraint kind) keeps the guard — the default is fail closed.
        foreach (var constraint in prop.Constraints) {
            switch (constraint) {
                case RangeConstraint range when TryNumeric(value, out var number):
                    // Exact comparison: a bound and a value above 2^53 compare equal through double,
                    // which would elide a guard that must fire (#643).
                    if (range.Minimum is not null
                        && (ExactNumber.Compare(number, range.Minimum) is not { } minCompare || minCompare < 0))
                        return false;
                    if (range.Maximum is not null
                        && (ExactNumber.Compare(number, range.Maximum) is not { } maxCompare || maxCompare > 0))
                        return false;
                    break;
                case RangeConstraint:
                    return false;
                case LengthConstraint length when value is Constant { Value: string text }:
                    if (text.Length < length.MinLength || text.Length > length.MaxLength)
                        return false;
                    break;
                case LengthConstraint:
                    return false;
                case PatternConstraint pattern when value is Constant { Value: string text }:
                    if (!PatternSemantics.TryMatch(text, pattern.Pattern))
                        return false;
                    break;
                case PatternConstraint:
                    return false;
                // Markers, not checks: they decide requiredness/defaults, never a guard.
                case DefaultValueConstraint or OptionalConstraint or UniqueConstraint or PrefixedConstraint:
                    break;
                default:
                    return false;
            }
        }
        // Requiredness is a fact on this branch (a property is required unless it is
        // marked 'optional'), not a constraint object, so it is decided here. Required
        // means non-null, so any string constant, "" included, satisfies it; a length or
        // pattern that refuses "" was checked in the loop above.
        if (NeedsRequiredValueCheck(prop)) {
            if (ApplicabilityTarget.LengthApplies(prop.Type.TypeName)) {
                if (value is not Constant { Value: string })
                    return false;
            }
            else if (value is Constant { Value: null }) {
                return false;
            }
        }
        if (!IsValidatedEnumSource(prop, value)
            && DomainModuleLowering.TryResolveEnumType(
                _domain, _analysis, prop.Type.TypeName, out var enumType)
            && enumType is not null)
            return false;
        return true;
    }

    /// <summary>True when the assigned value is already a validated member of the target enum:
    /// a declared enum member, or a read of a same-enum stored property whose writes are guarded.</summary>
    private bool IsValidatedEnumSource(Property target, Node value) {
        if (!DomainModuleLowering.TryResolveEnumType(
                _domain, _analysis, target.Type.TypeName, out var targetEnum)
            || targetEnum is null)
            return false;
        if (value is Member { Value: NamedTypeReference typeRef, MemberName: var member }
            && string.Equals(typeRef.TypeName, targetEnum.Name, StringComparison.Ordinal)
            && targetEnum.MemberNames.Contains(member, StringComparer.Ordinal))
            return true;
        return value is Member { Value: ThisReference, MemberName: var sourceName }
            && DirectRelationshipFacts.TryGetProperty(_domain, _entity, sourceName, _analysis, out var source)
            && string.Equals(source.Type.TypeName, target.Type.TypeName, StringComparison.Ordinal);
    }

    /// <summary>
    /// #367 C-1. <c>assign Target to Source</c> needs no assign guard when (a) Source is a different plain
    /// property of this entity that the analysis proves guard-closed (every writer of Source leaves it within
    /// Source's own constraints), and (b) Source's constraints imply every check the guard would emit for Target
    /// (<see cref="SourceConstraintsImplyTarget"/>). The checks that remain are Source's own guards on each write
    /// to Source (Create factory, in-range literal default/assign), which guard-closed guarantees exist, so a
    /// violating value is still rejected where it enters Source. Anything not proven keeps the guard.
    /// Restricted to an action body (it has an <see cref="LoweringContext.ActionName"/>): not in the initial entry or a
    /// subscription handler, where Source may still hold its CLR default before it is written. Both return a
    /// <c>DomainResult</c> since L-04a, so a result type no longer tells an action from them.
    /// </summary>
    private bool CopiesStrongerGuardClosedProperty(Property target, AssignEffect a, LoweredExpression value) {
        if (a.Value is not PropertyAccess sourceAccess
            || _context.ActionName is null
            || _entriesInlining.Count > 0
            || _exitsInlining.Count > 0
            || value.Statements.Count > 0
            || string.Equals(sourceAccess.Name, target.Name, StringComparison.Ordinal)
            || _context.ActionParameterNames?.Contains(sourceAccess.Name) == true
            || (_context.Parameters?.ContainsKey(sourceAccess.Name) ?? false))
            return false;

        // The lowered RHS must be exactly Subject.Source (a named source reads Subject.Source.Value):
        // no clock/guid fold, no conversion, no enum rewrite.
        if (!IsSubjectPropertyRead(value.Value, sourceAccess.Name))
            return false;

        if (!DirectRelationshipFacts.TryGetProperty(_domain, _entity, sourceAccess.Name, _analysis, out var source))
            return false;

        var closed = _analysis.GetStructure(_entity)?.GuardClosedPropertyNames;
        if (closed is null || !closed.Contains(source.Name))
            return false;

        return SourceConstraintsImplyTarget(source, target);
    }

    private bool IsSubjectPropertyRead(Node value, string propertyName) {
        if (value is Member { MemberName: "Value", Value: Member { MemberName: var wrapped, Value: var wrappedSubject } }
            && string.Equals(wrapped, propertyName, StringComparison.Ordinal)
            && wrappedSubject is ThisReference)
            return true;
        if (value is Member { MemberName: "Value", Value: Member { MemberName: var single, Value: var singleSubject } }
            && string.Equals(single, propertyName, StringComparison.Ordinal)
            && singleSubject is ThisReference)
            return true;
        return value is Member { MemberName: var memberName } member
            && string.Equals(memberName, propertyName, StringComparison.Ordinal)
            && Equals(member.Value, Subject);
    }

    /// <summary>
    /// The implication, per kind. Every constraint on <paramref name="target"/> must be matched by a
    /// constraint on <paramref name="source"/> at least as strong; an unmatched or unknown kind refuses.
    /// <list type="bullet">
    /// <item>type: identical Text/String, numeric or Boolean type name; enums and everything else refuse.</item>
    /// <item>required: a required target needs a required source (and a source never <c>optional</c>), so a
    ///   null/empty source cannot reach the target; guard-closed makes the source's own required guard hold.</item>
    /// <item>range: every target bound needs a source bound at least as tight (min_s &gt;= min_t, max_s &lt;= max_t);
    ///   a union (Intervals) on the target refuses.</item>
    /// <item>length: source MinLength &gt;= target MinLength, source MaxLength &lt;= target MaxLength.</item>
    /// <item>pattern: only a source pattern with the identical regex string. Regex containment is not decided.</item>
    /// <item>equality: only the identical expected value (same runtime type).</item>
    /// <item>excluded, never elided: unique, relational, any unmodelled constraint record, enum types.</item>
    /// </list>
    /// </summary>
    // The domain's session target decides which constraints apply (#998 T7), as for the guards ConstraintCheckWriter emits.
    private Poly.Introspection.ITypeSystem ApplicabilityTarget => RuntimeAnalysisCache.Session(_domain).TargetTypeSystem;

    private bool SourceConstraintsImplyTarget(Property source, Property target) {
        var typeName = target.Type.TypeName;
        if (!string.Equals(source.Type.TypeName, typeName, StringComparison.Ordinal))
            return false;
        var isText = ApplicabilityTarget.LengthApplies(typeName);
        var isNumber = ApplicabilityTarget.RangeApplies(typeName);
        var isBoolean = ApplicabilityTarget.IsBooleanWord(typeName);
        if (!isText && !isNumber && !isBoolean)
            return false;
        if (IsUniqueProperty(target.Name)
            || DomainModuleLowering.TryResolveEnumType(_domain, _analysis, typeName, out _))
            return false;
        if (source.Constraints.OfType<OptionalConstraint>().Any())
            return false;
        if (NeedsRequiredValueCheck(target) && !NeedsRequiredValueCheck(source))
            return false;

        var sourceRanges = source.Constraints.OfType<RangeConstraint>().ToList();
        var sourceLengths = source.Constraints.OfType<LengthConstraint>().ToList();
        var sourcePatterns = source.Constraints.OfType<PatternConstraint>().ToList();
        var sourceEqualities = source.Constraints.OfType<EqualityConstraint>().ToList();

        foreach (var constraint in target.Constraints) {
            switch (constraint) {
                case RangeConstraint range when isNumber:
                    if (range.Intervals is not null)
                        return false;
                    if (range.Minimum is not null
                        && !sourceRanges.Any(s => s.Intervals is null && s.Minimum is not null
                            && ConstraintMerge.TryCompare(s.Minimum, range.Minimum) is >= 0))
                        return false;
                    if (range.Maximum is not null
                        && !sourceRanges.Any(s => s.Intervals is null && s.Maximum is not null
                            && ConstraintMerge.TryCompare(s.Maximum, range.Maximum) is <= 0))
                        return false;
                    break;
                case LengthConstraint length when isText:
                    if (length.MinLength > 0 && !sourceLengths.Any(s => s.MinLength >= length.MinLength))
                        return false;
                    if (length.MaxLength < int.MaxValue && !sourceLengths.Any(s => s.MaxLength <= length.MaxLength))
                        return false;
                    break;
                case PatternConstraint pattern when isText:
                    if (!sourcePatterns.Any(s => string.Equals(s.Pattern, pattern.Pattern, StringComparison.Ordinal)))
                        return false;
                    break;
                case EqualityConstraint equality:
                    if (!sourceEqualities.Any(s => s.ExpectedValue.GetType() == equality.ExpectedValue.GetType()
                        && Equals(s.ExpectedValue, equality.ExpectedValue)))
                        return false;
                    break;
                case DefaultValueConstraint or OptionalConstraint or UniqueConstraint:
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static bool TryNumeric(Node value, out object number) {
        switch (value) {
            case Constant { Value: long or int or double or decimal } constant:
                number = constant.Value!;
                return true;
            default:
                number = 0;
                return false;
        }
    }

    private bool HasAssignableConstraints(Property prop) =>
        NeedsRequiredValueCheck(prop)
        || prop.Constraints.Any(c => c is RangeConstraint
            or LengthConstraint
            or PatternConstraint
            or EqualityConstraint)
        || (DomainModuleLowering.TryResolveEnumType(
                _domain, _analysis, prop.Type.TypeName, out var enumType)
            && enumType is { MemberNames.Count: > 0 });

    /// <summary>
    /// Unique is the declared <see cref="UniqueConstraint"/> on the entity property — the same
    /// expression the storage analyzer records, read from the model so the two cannot disagree.
    /// </summary>
    private bool IsUniqueProperty(string propertyName) =>
        DirectRelationshipFacts.TryGetProperty(_domain, _entity, propertyName, _analysis, out var property)
        && property.Constraints.OfType<UniqueConstraint>().Any();

    /// <summary>
    /// Fail-before-mutate wrap for assign: local RHS, constraint Failure checks
    /// (required → range → length → pattern → equality → enum member), optional EnsureUnique, then assign.
    /// </summary>
    private Node WrapConstrainedAssign(
        Node destination,
        Property? property,
        Node value,
        string? uniquePropertyName,
        Property? declaredKeyTarget,
        IReadOnlyList<Property>? declaredKey,
        bool valueMayBeAbsent,
        ParameterGuardFacts? guardFacts = null,
        Func<Node, Node>? wrapForTarget = null) {
        var assignedVar = _names.Next("assignValue");
        var locals = new List<Node> { assignedVar };
        var nodes = new List<Node> {
            new Assignment(assignedVar, value)
        };

        if (property is not null)
            AppendAssignConstraintChecks(nodes, property, assignedVar, valueMayBeAbsent, value, guardFacts);

        if (uniquePropertyName is not null) {
            var checkVar = _names.Next("uniqueCheck");
            locals.Add(checkVar);
            nodes.Add(new Assignment(checkVar, new Invoke(
                new Member(Subject, "EnsureUnique"),
                new Constant(uniquePropertyName),
                assignedVar)));
            nodes.Add(new IfStatement(
                new Syntactic.Not(new Member(checkVar, "IsSuccess")),
                new Block([ReturnOwnGuardFailureFrom(checkVar)])));
        }

        if (declaredKeyTarget is not null && declaredKey is not null) {
            AppendDeclaredKeyAssignGuard(nodes, locals, declaredKeyTarget, declaredKey, assignedVar);
        }

        nodes.Add(new Assignment(destination, wrapForTarget is null ? assignedVar : wrapForTarget(assignedVar)));
        return new Block(nodes, locals);
    }

    /// <summary>
    /// The fail-before-mutate guard for assigning a declared key member: when the assigned value
    /// changes and every key member is present, probe the new key tuple through the storage port
    /// and refuse a duplicate with the declared-key failure before the write.
    /// </summary>
    private void AppendDeclaredKeyAssignGuard(
        List<Node> nodes, List<Node> locals, Property target,
        IReadOnlyList<Property> keyProperties, Node assignedVar) {
        var keyNames = keyProperties.Select(static property => property.Name).ToList();
        var canonicalValues = new List<Node>(keyProperties.Count);
        var presence = new List<Node>();
        if (target.Constraints.OfType<OptionalConstraint>().Any())
            presence.Add(new NotEqual(assignedVar, new Constant(null)));
        foreach (var property in keyProperties) {
            Node value;
            if (string.Equals(property.Name, target.Name, StringComparison.Ordinal)) {
                value = assignedVar;
            }
            else {
                value = new Member(Subject, property.Name);
                if (property.Constraints.OfType<OptionalConstraint>().Any())
                    presence.Add(new NotEqual(value, new Constant(null)));
            }
            canonicalValues.Add(DomainModuleLowering.DeclaredKeyCanonicalValue(
                value,
                DomainModuleLowering.MapDomainTypeRef(property.Type, _domain, _analysis),
                RuntimeAnalysisCache.ResolveClrType(_domain, property.Type.TypeName),
                DomainModuleLowering.TryResolveEnumType(_domain, _analysis, property.Type.TypeName, out _)));
        }
        var db = new Parameter("db", new NamedTypeReference("Poly.Runtime.IStoragePort"));
        var probe = DomainModuleLowering.DeclaredKeyProbeFor(
            _domain, _entity, keyNames, canonicalValues, db, _names);
        nodes.AddRange(probe.Prelude);
        locals.AddRange(probe.Variables);
        var keyPath = DomainModuleLowering.DeclaredKeyPath(_entity.Name, keyNames);
        var failure = AssignConstraintFailure(new FailureLowering.Spec(
            FailureKind.Unique,
            new Constant(DomainModuleLowering.DeclaredKeyViolation(_entity.Name, keyNames)),
            keyPath,
            Code: FailureCodes.At(_domain.Name, keyPath, FailureKind.Unique)));
        Node check = new IfStatement(probe.Call, new Block([failure]));
        var unchanged = new Invoke(
            new Member(TypeReference.To(typeof(object)), "Equals"),
            new Member(Subject, target.Name),
            assignedVar);
        Node guard = new IfStatement(
            new Syntactic.Not(unchanged),
            new Block([check]));
        if (presence.Count > 0) {
            Node condition = presence[0];
            for (var i = 1; i < presence.Count; i++)
                condition = new Syntactic.And(condition, presence[i]);
            guard = new IfStatement(condition, new Block([guard]));
        }
        nodes.Add(guard);
    }

    /// <summary>
    /// Emits assign-time constraint guards matching Create factory /
    /// <c>ValidateConstraints</c> messages. Enum-typed properties get a
    /// not-any-member guard. An <c>optional</c> length skips empty values.
    /// Uses a resolved CLR type reference for string/Regex statics so the VM
    /// resolves MethodInfo (NamedTypeReference is export-shaped only).
    /// Void export contexts (ctor / OnEntry, no ActionResultType) throw like create-in.
    /// </summary>
    private void AppendAssignConstraintChecks(
        List<Node> nodes, Property prop, Node valueRef, bool valueMayBeAbsent,
        Node sourceValue, ParameterGuardFacts? guardFacts = null) {

        Node Fail(ConstraintCheckWriter.Check check) =>
            AssignConstraintFailure(ConstraintCheckWriter.FailureSpec(check, _entity.Name, prop.Name, _domain.Name));

        // Optional length checks share one outer !IsNullOrEmpty guard; the writer owns
        // the predicate (check.Presence), the call site owns the grouping Block.
        var lengthChecks = new List<ConstraintCheckWriter.Check>();
        Node? lengthGroup = null;

        void FlushLength() {
            if (lengthChecks.Count == 0)
                return;
            var inner = new List<Node>();
            foreach (var c in lengthChecks)
                inner.Add(new IfStatement(c.Condition, new Block([Fail(c)])));
            if (lengthGroup is not null)
                nodes.Add(new IfStatement(lengthGroup, new Block(inner)));
            else
                nodes.AddRange(inner);
            lengthChecks.Clear();
            lengthGroup = null;
        }

        var skipEnumMemberCheck = IsValidatedEnumSource(prop, sourceValue);
        foreach (var check in BuiltinConstraintCompiler.Checks(
                     _entity, prop, _domain, _analysis,
                     ConstraintCheckWriter.ConstraintCheckStyle.Assign,
                     valueRef, nullableValue: valueMayBeAbsent && !EntityStructureAnalyzer.IsRequired(prop), includeRequired: true,
                     skipEnumMemberCheck: skipEnumMemberCheck)) {
            if (guardFacts is not null && IsDischarged(check, guardFacts))
                continue;
            if (check.Kind is ConstraintCheckWriter.Kind.LengthMinimum
                or ConstraintCheckWriter.Kind.LengthMaximum) {
                lengthChecks.Add(check);
                lengthGroup = check.Presence;
                continue;
            }
            FlushLength();
            nodes.Add(new IfStatement(check.GuardedCondition, new Block([Fail(check)])));
        }
        FlushLength();
    }

    /// <summary>
    /// Requiredness is "no <c>optional</c>": a reference-typed property, Text included,
    /// rejects null. Value types have no null to reject.
    /// </summary>
    private bool NeedsRequiredValueCheck(Property prop) =>
        ConstraintCheckWriter.RequiredApplies(_entity, prop, _domain, _analysis);

    private ParameterGuardFacts? GuardFactsFor(DomainExpression value) {
        if (_context.ParameterGuards is not { } guards)
            return null;
        var name = value switch {
            PropertyAccess property when _context.ActionParameterNames?.Contains(property.Name) == true => property.Name,
            ParameterAccess parameter when _context.ActionParameterNames?.Contains(parameter.Name) == true => parameter.Name,
            _ => null,
        };
        return name is not null && guards.TryGetValue(name, out var facts) ? facts : null;
    }

    private bool GuardsDischargeAll(Property prop, ParameterGuardFacts facts) {
        if (NeedsRequiredValueCheck(prop) && !facts.NonNull)
            return false;
        foreach (var constraint in prop.Constraints) {
            switch (constraint) {
                case RangeConstraint range:
                    if (range.Minimum is not null
                        && !(facts.RangeMin is { } rangeMin && rangeMin >= ToDecimal(range.Minimum)))
                        return false;
                    if (range.Maximum is not null
                        && !(facts.RangeMax is { } rangeMax && rangeMax <= ToDecimal(range.Maximum)))
                        return false;
                    break;
                case LengthConstraint length:
                    if (length.MinLength > 0
                        && !(facts.LengthMin is { } lengthMin && lengthMin >= length.MinLength))
                        return false;
                    if (length.MaxLength < int.MaxValue
                        && !(facts.LengthMax is { } lengthMax && lengthMax <= length.MaxLength))
                        return false;
                    break;
                case PatternConstraint pattern:
                    if (facts.Patterns?.Contains(pattern.Pattern) != true)
                        return false;
                    break;
                case EqualityConstraint equality:
                    if (facts.EqualValues?.Any(value => value.GetType() == equality.ExpectedValue.GetType()
                        && Equals(value, equality.ExpectedValue)) != true)
                        return false;
                    break;
                case UniqueConstraint:
                    return false;
                case RequiredConstraint:
                    if (!facts.NonNull)
                        return false;
                    break;
                case DefaultValueConstraint or OptionalConstraint or PrefixedConstraint or RelationalConstraint:
                    break;
                default:
                    return false;
            }
        }
        if (DomainModuleLowering.TryResolveEnumType(_domain, _analysis, prop.Type.TypeName, out _))
            return false;
        return true;
    }

    private static bool IsDischarged(ConstraintCheckWriter.Check check, ParameterGuardFacts facts) =>
        check.Kind switch {
            ConstraintCheckWriter.Kind.Required => facts.NonNull,
            ConstraintCheckWriter.Kind.LengthMinimum =>
                BoundValue(check.Condition, length: true) is { } min
                && facts.LengthMin is { } lengthMin && lengthMin >= min,
            ConstraintCheckWriter.Kind.LengthMaximum =>
                BoundValue(check.Condition, length: true) is { } max
                && facts.LengthMax is { } lengthMax && lengthMax <= max,
            ConstraintCheckWriter.Kind.RangeMinimum =>
                BoundValue(check.Condition, length: false) is { } rangeMin
                && facts.RangeMin is { } guardMin && guardMin >= rangeMin,
            ConstraintCheckWriter.Kind.RangeMaximum =>
                BoundValue(check.Condition, length: false) is { } rangeMax
                && facts.RangeMax is { } guardMax && guardMax <= rangeMax,
            _ => false,
        };

    private static decimal? BoundValue(Node condition, bool length) {
        Node? bound = (condition, length) switch {
            (LessThan less, true) => less.RightHandValue,
            (GreaterThan greater, true) => greater.RightHandValue,
            (LessThan less, false) => less.RightHandValue,
            (GreaterThan greater, false) => greater.RightHandValue,
            _ => null,
        };
        return bound switch {
            Constant { Value: long l } => l,
            Constant { Value: int i } => i,
            Constant { Value: decimal m } => m,
            Constant { Value: double d } when d == Math.Floor(d) => (decimal)d,
            _ => null,
        };
    }

    private static decimal ToDecimal(object value) => value switch {
        decimal m => m,
        long l => l,
        int i => i,
        double d => (decimal)d,
        float f => (decimal)f,
        short s => s,
        byte b => b,
        _ => throw new InvalidOperationException($"Unsupported range bound type '{value.GetType().Name}'."),
    };
}