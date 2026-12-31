using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Meaning;

namespace Poly.DomainModeling.Analysis;

// Comparison arm: operand compatibility plus enum-member literal validity.

internal sealed partial class ExpressionTypeAnalyzer : INodeAnalyzer {
    private void CheckComparison(
        AnalysisContext context,
        Comparison cmp,
        Dictionary<string, string> props,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes) =>
        CheckComparisonWithScopes(context, cmp, props, props, parameters, enumTypes, leftScopePath: null);

    /// <summary>
    /// Checks a comparison whose operands live in different scopes: a path-prefix comparison
    /// (<c>Rel Prop op value</c>) has its left property on the related entity and its right
    /// operand in the enclosing entity scope.
    /// </summary>
    private void CheckComparisonWithScopes(
        AnalysisContext context,
        Comparison cmp,
        Dictionary<string, string> leftProps,
        Dictionary<string, string> rightProps,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes,
        string? leftScopePath = null) {
        StampComparisonSites(context, cmp, leftProps, rightProps, parameters, enumTypes);
        ResolveActorComparisonOperand(context, cmp.Left, cmp.Right, rightProps, parameters, enumTypes, reportErrors: true);
        ResolveActorComparisonOperand(context, cmp.Right, cmp.Left, leftProps, parameters, enumTypes, reportErrors: true);
        StampComparedMatch(context, cmp.Left, cmp.Right, rightProps, parameters, enumTypes);
        StampComparedMatch(context, cmp.Right, cmp.Left, leftProps, parameters, enumTypes);
        var left = InferType(context, cmp.Left, leftProps, parameters, enumTypes);
        var right = InferType(context, cmp.Right, rightProps, parameters, enumTypes);
        // A6: a bare name against an enum operand is a member of that enum (`Level is High`).
        left = AsEnumMember(cmp.Left, left, right, leftProps, parameters, enumTypes);
        // A path comparison's right enum member keeps precedence over an enclosing-scope
        // property of the same name, matching the related entity's own scope (master).
        right = AsEnumMember(cmp.Right, right, left, leftProps, parameters, enumTypes);

        if (cmp.Kind is ComparisonKind.Equal or ComparisonKind.NotEqual
            && (UseActorRoot(cmp.Left) || UseActorRoot(cmp.Right))
            && cmp.Left is not Literal { Value: null } && cmp.Right is not Literal { Value: null }) {
            var leftActorKey = IsActorOperandType(context, left) ? EntityNamed(context, left.DomainName)?.Actor?.PrincipalKeyProperty : null;
            var rightActorKey = IsActorOperandType(context, right) ? EntityNamed(context, right.DomainName)?.Actor?.PrincipalKeyProperty : null;
            if (leftActorKey is not null || rightActorKey is not null)
                context.SetMetadata(cmp, new ActorIdentityComparisonMetadata(leftActorKey, rightActorKey));
        }
        if (cmp.Kind is ComparisonKind.Equal or ComparisonKind.NotEqual)
            context.SetMetadata(cmp, new GuardComparisonMetadata(
                Family(left) is TypeFamily.Enum || Family(right) is TypeFamily.Enum,
                cmp.Left is Literal { Value: null } || cmp.Right is Literal { Value: null }));

        // enum member literal validity: Enum prop compared to a string must be a member
        if (Family(left) is TypeFamily.Enum && cmp.Right is Literal { Value: string s })
            CheckEnumMember(context, cmp.Right, left.DomainName!, s, enumTypes);
        if (Family(right) is TypeFamily.Enum && cmp.Left is Literal { Value: string s2 })
            CheckEnumMember(context, cmp.Left, right.DomainName!, s2, enumTypes);

        // C4e (c): if (Level is Nope) — bare identifier on the other side of an enum
        // comparison must be a member of that enum (string literals already checked).
        if (Family(left) is TypeFamily.Enum && cmp.Right is PropertyAccess { Name: var rightName }
            && ResolvePropertyType(rightName, rightProps, parameters) is null)
            CheckEnumMember(context, cmp.Right, left.DomainName!, rightName, enumTypes);
        if (Family(right) is TypeFamily.Enum && cmp.Left is PropertyAccess { Name: var leftName }
            && ResolvePropertyType(leftName, leftProps, parameters) is null)
            CheckEnumMember(context, cmp.Left, right.DomainName!, leftName, enumTypes);

        // Date (DateOnly) and DateTime do not compare. Now is DateTime; Today is Date.
        // Assign still widens Date onto DateTime; this rejection is comparison only.
        // A fractional literal against Number / Int / Int64 is rejected here. Both
        // sides are category Number, so Compatible would allow the pair.
        ReportFractionalLiteral(context, cmp.Left, left, cmp.Right, right);
        if (!IsTyped(left)) RequireTyped(context, cmp.Left, left, cmp, leftProps, parameters, enumTypes);
        if (!IsTyped(right)) RequireTyped(context, cmp.Right, right, cmp, rightProps, parameters, enumTypes);
        // `Flag is true` on an optional Boolean is the lifted comparison: lowering must not fold it to `Flag`.
        if (cmp.Right is Literal { Value: bool })
            StampOptionalBoolean(context, cmp.Left, left);
        // The null rule is for `==` and `!=`: an ordering against `null` is never defined.
        var actorIdentity = (cmp.Left is ActorReference && Family(right) is TypeFamily.Text)
            || (cmp.Right is ActorReference && Family(left) is TypeFamily.Text);
        var actorOrdering = IsOrdering(cmp.Kind)
            && (cmp.Left is ActorReference || cmp.Right is ActorReference
                || IsActorOperandType(context, left) || IsActorOperandType(context, right));
        if (actorOrdering)
            Report(context, cmp, "ordering is not defined for actor references");
        else if (MixedDateGranularity(left, right)
            || (IsTyped(left) && IsTyped(right) && !Compatible(left, right) && !actorIdentity && !NullEqualityInsideHop(cmp, left, right, leftProps))
            || (IsOrdering(cmp.Kind) && (Family(left) is TypeFamily.Null || Family(right) is TypeFamily.Null)))
            Report(context, cmp,
                $"comparison between incompatible types '{Describe(left)}' and '{Describe(right)}'");
        else if (IsOrdering(cmp.Kind) && IsTyped(left) && IsTyped(right)
            && left.Definition is { } leftDefinition && right.Definition is { } rightDefinition
            && context.TypeSystem.Operator(OperatorTable.KindOf(cmp.Kind), leftDefinition, rightDefinition) is null)
            Report(context, cmp, $"ordering is not defined for '{Describe(left)}'");

        // Operand identity is scope-aware for both operands: a path-prefix comparison's left operand
        // is read through its navigation path while the right operand either resolves in the caller's
        // scope (distinct from the target, even when leaf text matches) or, when the caller lacks the
        // name, in the target's scope (the same property as the left leaf). A non-path comparison's
        // two operands share one scope. A path comparison that truly reads the same target property
        // from both sides still warns.
        var rightResolvesInTarget = leftScopePath is not null && ReferenceEquals(leftProps, rightProps);
        if (TryOperandIdentity(context, cmp.Left, leftScopePath, rightResolvesInTarget, isRight: false,
                out var leftIdentity, out var leftText)
            && TryOperandIdentity(context, cmp.Right, leftScopePath, rightResolvesInTarget, isRight: true,
                out var rightIdentity, out _)
            && string.Equals(leftIdentity, rightIdentity, StringComparison.Ordinal))
            context.ReportWarning(
                cmp,
                $"comparison compares '{leftText}' with itself: the result is constant",
                DomainModelDiagnosticCodes.SelfComparison);

        WalkExpression(context, cmp.Left, leftProps, parameters, enumTypes);
        WalkExpression(context, cmp.Right, rightProps, parameters, enumTypes);
    }

    /// <summary>
    /// Scope-aware identity of one comparison operand: its entity/scope path plus its member path.
    /// A path-prefix left operand and a target-scoped right operand both sit under the hop path; a
    /// caller-scoped right operand sits under the caller scope and can never equal the hop path. A
    /// non-path comparison puts both operands in the caller scope. False for unprintable library
    /// forms so they are never mistaken for source.
    /// </summary>
    private static bool TryOperandIdentity(
        AnalysisContext context, DomainExpression expr, string? leftScopePath,
        bool rightResolvesInTarget, bool isRight, out string identity, out string text) {
        if (!TryPrintedText(context, expr, out text)) {
            identity = "";
            return false;
        }
        if (string.IsNullOrEmpty(leftScopePath)) {
            identity = "caller:" + text;
            return true;
        }
        identity = !isRight || rightResolvesInTarget
            ? "target:" + leftScopePath + "." + text
            : "caller:" + text;
        return true;
    }

    /// <summary>
    /// A <c>match</c> against an enum property takes that enum as its slot, as lowering has it (<c>Comparison</c> adapts the
    /// operand to <c>EnumTargetOf</c> of the other side, which is an enum property of the entity and nothing else): an enum member
    /// and a Text string literal in its arms then unify (T-09a fix round, F1).
    /// </summary>
    private void StampComparedMatch(
        AnalysisContext context, DomainExpression operand, DomainExpression other,
        Dictionary<string, string> otherProps, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) {
        if (RewriteLibraryIdent(operand) is not MatchExpr match
            || other is not PropertyAccess { Name: var name } || parameters?.ContainsKey(name) == true || !otherProps.ContainsKey(name))
            return;
        var slot = InferType(context, other, otherProps, parameters, enumTypes);
        if (Family(slot) is TypeFamily.Enum)
            StampMatchTarget(context, match, slot.AsOptional(false));
    }

    /// <summary>
    /// Kept because it runs today: inside a hop's condition (<c>line Qty == null</c>, <c>advisor where Ok == null</c>) any
    /// read compares with <c>null</c> by <c>==</c> or <c>!=</c>, and every host answers by the stored value (always false, or
    /// always true, for a required property). The owner may remove it. An ordering against <c>null</c> is not kept.
    /// </summary>
    private static bool NullEqualityInsideHop(Comparison cmp, ExprType left, ExprType right, Dictionary<string, string> props) =>
        props is EntityScope { ThroughHop: true } && !IsOrdering(cmp.Kind) && left.IsNullLiteral != right.IsNullLiteral;

    private static bool IsOrdering(ComparisonKind kind) =>
        kind is ComparisonKind.LessThan or ComparisonKind.LessThanOrEqual
            or ComparisonKind.GreaterThan or ComparisonKind.GreaterThanOrEqual;

    /// <summary>
    /// #1520: in an <c>if</c> condition, an enum action parameter compared with a Text literal is refused
    /// as a type mismatch (DMSEM003). Inline <c>require</c> guards and enum properties keep the T-07
    /// string-literal spelling, which lowering qualifies to <c>Enum.Member</c>.
    /// </summary>
    private void CheckIfConditionEnumParameterText(
        AnalysisContext context,
        DomainExpression condition,
        Dictionary<string, string> props,
        Dictionary<string, string>? parameters,
        Dictionary<string, EnumType> enumTypes) {
        if (condition is Comparison cmp) {
            var left = InferType(context, cmp.Left, props, parameters, enumTypes);
            var right = InferType(context, cmp.Right, props, parameters, enumTypes);
            var enumParameterText =
                (Family(left) is TypeFamily.Enum && cmp.Right is Literal { Value: string }
                    && IsEnumParameter(cmp.Left, props, parameters))
                || (Family(right) is TypeFamily.Enum && cmp.Left is Literal { Value: string }
                    && IsEnumParameter(cmp.Right, props, parameters));
            if (enumParameterText)
                Report(context, cmp,
                    $"comparison between incompatible types '{Describe(left)}' and '{Describe(right)}'");
            return;
        }
        foreach (var child in condition.Children.OfType<DomainExpression>())
            CheckIfConditionEnumParameterText(context, child, props, parameters, enumTypes);
    }

    /// <summary>True when <paramref name="expr"/> reads an action parameter rather than an entity property.</summary>
    private static bool IsEnumParameter(
        DomainExpression expr, Dictionary<string, string> props, Dictionary<string, string>? parameters) =>
        expr switch {
            ParameterAccess { Name: var name } => parameters?.ContainsKey(name) == true,
            PropertyAccess { Name: var name } => parameters?.ContainsKey(name) == true
                && props?.ContainsKey(name) != true,
            _ => false
        };

    /// <summary>A bare name that is no property or parameter, against an enum that declares it, is that enum's member.</summary>
    private static ExprType AsEnumMember(
        DomainExpression expr, ExprType type, ExprType other,
        Dictionary<string, string> props, Dictionary<string, string>? parameters, Dictionary<string, EnumType> enumTypes) =>
        !type.IsResolved && expr is PropertyAccess { Name: var name }
        && ResolvePropertyType(name, props, parameters) is null
        && Family(other) is TypeFamily.Enum && other.DomainName is { } enumName
        && enumTypes.TryGetValue(enumName, out var declared) && declared.MemberNames.Contains(name, StringComparer.Ordinal)
            ? other
            : type;
}