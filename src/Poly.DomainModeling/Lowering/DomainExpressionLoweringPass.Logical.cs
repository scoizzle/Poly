using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;

using And = Poly.DomainModeling.Ontology.And;
using Not = Poly.DomainModeling.Ontology.Not;
using Or = Poly.DomainModeling.Ontology.Or;
using SN = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Logical: Comparison (with enum-literal and value-hop guards), And, Or, Not.

public sealed partial class DomainExpressionLoweringPass {
    protected override LoweredExpression Comparison(Comparison c) {
        // An emptiness test the facts method takes as a parameter (ActionAggregateFacts).
        if (AggregateFact(c) is { } fact)
            return fact;
        // An enum-typed property on one side decides the other side's type: a string
        // literal or a bare member name becomes qualified member access, through the
        // one target-type adapter. The property side adapts to itself, which the
        // shadow guard leaves as an instance read.
        var left = EnumTargetOf(c.Right) is { } leftTarget
            ? AdaptTo(c.Left, leftTarget, _currentSubject)
            : Route(c.Left);
        var right = EnumTargetOf(c.Left) is { } rightTarget
            ? AdaptTo(c.Right, rightTarget, _currentSubject)
            : Route(c.Right);
        if (_analysis.GetMetadata<ActorIdentityComparisonMetadata>(c) is { } actorComparison) {
            if (actorComparison.LeftKeyProperty is { } leftKey)
                left = WrapActorKey(c.Left, left, leftKey);
            if (actorComparison.RightKeyProperty is { } rightKey)
                right = WrapActorKey(c.Right, right, rightKey);
        }
        return LowerComparisonOperands(c, c.Left, left, c.Right, right);
    }

    /// <summary>
    /// Wraps an actor-typed comparison operand in a null-safe read of its actor key (#1504 D4):
    /// the bare <c>actor</c> root is already resolved and non-null; any other actor entity
    /// reference (for example an optional navigation) reads the key only when present, so a
    /// missing navigation compares unequal instead of dereferencing null and <c>null == null</c>
    /// stays true.
    /// </summary>
    private LoweredExpression WrapActorKey(DomainExpression operand, LoweredExpression lowered, string keyProperty) {
        if (operand is ActorReference)
            return lowered with { Value = new Member(lowered.Value, keyProperty) };
        var reference = _names.Next("actorRef");
        var statements = new List<Node>(lowered.Statements) { new Assignment(reference, lowered.Value) };
        var variables = new List<Variable>(lowered.Variables) { reference };
        var value = new Conditional(
            new Equal(reference, new Constant(null)),
            new Constant(null),
            new Member(reference, keyProperty));
        return new LoweredExpression(statements, variables, value);
    }

    /// <summary>
    /// The shared comparison lowering. <paramref name="leftOperand"/> and
    /// <paramref name="rightOperand"/> name the authored operand nodes (normalized path on the
    /// left for a path-prefix comparison) used for presence, temporal and optional-Boolean rules.
    /// </summary>
    private LoweredExpression LowerComparisonOperands(
        Comparison c,
        DomainExpression leftOperand,
        LoweredExpression left,
        DomainExpression rightOperand,
        LoweredExpression right,
        ValuePresence? leftPresenceOverride = null,
        ValuePresence? rightPresenceOverride = null,
        DomainExpressionLoweringPass? rightPass = null) {
        var loweredLeft = left.Value;
        var loweredRight = right.Value;

        // A DateTime comparison (ordering or equality) compares instants, not clock times (#569/#1550).
        // A null comparison is a presence test, not an instant comparison.
        var presenceGuards = new List<Node>();
        if (IsInstantComparison(c.Kind)
            && leftOperand is not Literal { Value: null }
            && rightOperand is not Literal { Value: null }) {
            var preserveNull = !IsInstantOrdering(c.Kind);
            loweredLeft = AsUtcInstant(leftOperand, loweredLeft, presenceGuards, preserveNull);
            loweredRight = (rightPass ?? this).AsUtcInstant(rightOperand, loweredRight, presenceGuards, preserveNull);
        }

        // Count is an int; compare it to an int literal so the printed form is
        // `Count > 0`, not `Count > 0L` (G18). Sum accumulators stay long.
        if ((IsCount(loweredLeft) || IsLinqCount(loweredLeft))
            && loweredRight is Constant { Value: long leftCount }) {
            loweredRight = CountConstant(leftCount);
        }
        else if ((IsCount(loweredRight) || IsLinqCount(loweredRight))
            && loweredLeft is Constant { Value: long rightCount }) {
            loweredLeft = CountConstant(rightCount);
        }

        // string.Length is int; lower the Length builtin's long cast to int when compared
        // with an int-range constant, so guards print `x.Length > 0`, not `(long)x.Length > 0L`.
        if (loweredLeft is SN.TypeCast {
                Operand: SN.Member { MemberName: "Length" } lengthMember,
                TargetTypeReference: var leftCastType
            } && IsLongType(leftCastType) && TryIntRange(loweredRight, out var rightInt)) {
            loweredLeft = lengthMember;
            loweredRight = new Constant(rightInt);
        }
        else if (loweredRight is SN.TypeCast {
                     Operand: SN.Member { MemberName: "Length" } rightLengthMember,
                     TargetTypeReference: var rightCastType
                 } && IsLongType(rightCastType) && TryIntRange(loweredLeft, out var leftInt)) {
            loweredRight = rightLengthMember;
            loweredLeft = new Constant(leftInt);
        }

        // Text.Length and a bare collection count are in [0, int.MaxValue]. A bound outside
        // that range is unconditionally true or false, so `Length(x) >= 0` from length(0, N)
        // and `count lines >= 0` emit no dead guard (#1600).
        if (FoldLengthComparison(leftOperand, loweredLeft, c.Kind, loweredRight, out var foldedLength)
            || FoldLengthComparison(rightOperand, loweredRight, InvertComparison(c.Kind), loweredLeft, out foldedLength)
            || FoldBareCountComparison(leftOperand, loweredLeft, c.Kind, loweredRight, out foldedLength)
            || FoldBareCountComparison(rightOperand, loweredRight, InvertComparison(c.Kind), loweredLeft, out foldedLength))
            return LoweredExpression.Combine([left, right], new Constant(foldedLength));

        // Simplify boolean comparisons: boolProp == true  → boolProp
        //                            boolProp == false → !boolProp
        // An optional Boolean keeps the lifted comparison: `Flag is false` is false when Flag is absent.
        Node value;
        var foldable = !IsOptionalBoolean(leftOperand);
        if (foldable && c.Kind == ComparisonKind.Equal
            && loweredRight is Constant { Value: bool b }) {
            value = b ? loweredLeft : new SN.Not(loweredLeft);
        }
        else if (foldable && c.Kind == ComparisonKind.NotEqual
            && loweredRight is Constant { Value: bool b2 }) {
            value = b2 ? new SN.Not(loweredLeft) : loweredLeft;
        }
        else {
            value = c.Kind switch {
                ComparisonKind.Equal => new Equal(loweredLeft, loweredRight),
                ComparisonKind.NotEqual => new NotEqual(loweredLeft, loweredRight),
                ComparisonKind.LessThan => new LessThan(loweredLeft, loweredRight),
                ComparisonKind.LessThanOrEqual => new LessThanOrEqual(loweredLeft, loweredRight),
                ComparisonKind.GreaterThan => new GreaterThan(loweredLeft, loweredRight),
                ComparisonKind.GreaterThanOrEqual => new GreaterThanOrEqual(loweredLeft, loweredRight),
                _ => throw new NotSupportedException($"Comparison kind '{c.Kind}' is not supported."),
            };
        }

        // An optional DateTime is ordered only when it is present: C#'s lifted rule for `<` and friends.
        for (var i = presenceGuards.Count - 1; i >= 0; i--)
            value = new SN.And(presenceGuards[i], value);

        // A read through an unlinked to-one hop yields absent (#936), the same value an omitted optional
        // property has, so the comparison answers the guide's optional-value rule: `==` is true only when
        // both sides are absent, `!=` is true when exactly one is, and an ordering is false. The guard
        // precedes the operands inside `&&`, so a dereference is never evaluated on the absent side. When
        // no operand reads through a hop the comparison is unchanged: C# already lifts an optional value.
        var leftPresence = leftPresenceOverride ?? PresenceOf(leftOperand, _currentSubject);
        var rightPresence = rightPresenceOverride ?? PresenceOf(rightOperand, _currentSubject);
        if (leftPresence.ThroughHop || rightPresence.ThroughHop)
            value = AbsentAware(c, leftPresence.Guard, rightPresence.Guard, value);

        return LoweredExpression.Combine([left, right], value);
    }

    protected override LoweredExpression And(And a) {
        var left = RouteCondition(a.Left);
        var right = RouteCondition(a.Right);
        if (right.Statements.Count == 0)
            return LoweredExpression.Combine([left, right], SimplifyAnd(left.Value, right.Value));
        return ShortCircuit(left, right, whenTrue: true);
    }

    /// <summary>Flattens a conjunction and drops repeated null guards, so an optional hop read in
    /// several comparisons keeps one <c>x != null</c> (and no dead duplicate for CA1508).</summary>
    private static Node SimplifyAnd(Node left, Node right) {
        var operands = new List<Node>();
        void Collect(Node node) {
            if (node is SN.And and) {
                Collect(and.LeftHandValue);
                Collect(and.RightHandValue);
            }
            else {
                operands.Add(node);
            }
        }
        Collect(left);
        Collect(right);
        var guards = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<Node>(operands.Count);
        var changed = false;
        foreach (var operand in operands) {
            if (operand is NotEqual { RightHandValue: Constant { Value: null }, LeftHandValue: var tested }) {
                var key = SameExpressionKey(tested);
                if (!guards.Add(key)) {
                    changed = true;
                    continue;
                }
            }
            kept.Add(operand);
        }
        if (!changed)
            return new SN.And(left, right);
        var rebuilt = kept[0];
        for (var i = 1; i < kept.Count; i++)
            rebuilt = new SN.And(rebuilt, kept[i]);
        return rebuilt;
    }

    protected override LoweredExpression Or(Or o) {
        var left = RouteCondition(o.Left);
        var right = RouteCondition(o.Right);
        if (right.Statements.Count == 0) {
            var value = SimplifyOrChain(left.Value, right.Value);
            return LoweredExpression.Combine([left, right], value);
        }
        return ShortCircuit(left, right, whenTrue: false);
    }

    /// <summary>Flattens an OR chain and drops the repeated guard in
    /// <c>x == null || (x != null &amp;&amp; p)</c>, leaving <c>x == null || p</c>: the right
    /// operand only runs after the left proved x non-null, so the read stays safe.</summary>
    private static Node SimplifyOrChain(Node left, Node right) {
        var operands = new List<Node>();
        void Collect(Node node) {
            if (node is SN.Or or) {
                Collect(or.LeftHandValue);
                Collect(or.RightHandValue);
            }
            else {
                operands.Add(node);
            }
        }
        Collect(left);
        Collect(right);
        var changed = false;
        var result = new List<Node>(operands.Count);
        for (var i = 0; i < operands.Count; i++) {
            if (i + 1 < operands.Count
                && TryNullEquality(operands[i], out var tested)
                && operands[i + 1] is SN.And {
                    LeftHandValue: NotEqual { RightHandValue: Constant { Value: null }, LeftHandValue: var again },
                    RightHandValue: var rest
                }
                && SameExpressionKey(tested) == SameExpressionKey(again)) {
                result.Add(new SN.Or(operands[i], rest));
                i++;
                changed = true;
                continue;
            }
            result.Add(operands[i]);
        }
        if (!changed)
            return new SN.Or(left, right);
        var rebuilt = result[0];
        for (var i = 1; i < result.Count; i++)
            rebuilt = new SN.Or(rebuilt, result[i]);
        return rebuilt;
    }

    private static bool TryNullEquality(Node node, out Node tested) {
        switch (node) {
            case Equal { RightHandValue: Constant { Value: null }, LeftHandValue: var left }:
                tested = left;
                return true;
            case Equal { LeftHandValue: Constant { Value: null }, RightHandValue: var right }:
                tested = right;
                return true;
            default:
                tested = null!;
                return false;
        }
    }

    internal static string ExpressionKey(Node node) => SameExpressionKey(node);

    private static string SameExpressionKey(Node node) => node switch {
        ThisReference => "this",
        Parameter parameter => "param:" + parameter.Name,
        Variable variable => "var:" + variable.Name,
        Member member => SameExpressionKey(member.Value) + "." + member.MemberName,
        NullForgiving forgiving => SameExpressionKey(forgiving.Operand),
        _ => node.Id.ToString(),
    };

    protected override LoweredExpression Not(Not n) {
        var operand = RouteCondition(n.Operand);
        var value = operand.Value switch {
            Constant { Value: true } => new Constant(false),
            Constant { Value: false } => new Constant(true),
            _ => (Node)new SN.Not(operand.Value),
        };
        return operand with { Value = value };
    }

    /// <summary>
    /// Lowers a condition: an <c>if</c>, a <c>for … where</c>, a policy root, or (through <see cref="RouteCondition"/>)
    /// an <c>and</c>/<c>or</c>/<c>not</c> operand, a <c>match</c> arm condition and a quantifier body.
    /// </summary>
    internal LoweredExpression LowerCondition(DomainExpression condition, Node subject) {
        _currentSubject = subject;
        return RouteCondition(condition);
    }

    /// <summary>
    /// An optional Boolean in a condition position means <c>X == true</c> (T-06, #862): stored false and absent are
    /// both false, on both hosts, as the lifted comparison. The analyzer stamps such an operand
    /// (<c>ExpressionTypeAnalyzer.StampOptionalBoolean</c>, beside each of its Boolean-position checks), so the two
    /// lists of positions are one list. An invoke or function argument is an assignment, not a condition: never here.
    /// A read through an unlinked to-one hop is absent (#936), so its guard precedes the read: the condition is false,
    /// and <c>not</c> over it is true, as the guide states for an absent optional Boolean.
    /// </summary>
    private LoweredExpression RouteCondition(DomainExpression condition) {
        var lowered = Route(condition);
        if (IsOptionalBoolean(condition))
            lowered = lowered with { Value = new Equal(lowered.Value, new Constant(true)) };
        var presence = PresenceOf(condition, _currentSubject);
        return presence.ThroughHop && presence.Guard is not null
            ? lowered with { Value = SimplifyAnd(presence.Guard, lowered.Value) }
            : lowered;
    }

    private bool IsOptionalBoolean(DomainExpression expr) {
        if (_analysis.GetMetadata<TypedExpressionMetadata>(expr) is { Type: { Optional: true, Definition: { } definition } }
            && Poly.DomainModeling.Meaning.DomainTypeSystem.WordOf(definition) is "Boolean")
            return true;
        if (expr is RelationshipNavigation navigation && PathLeaf(navigation) is { } leaf)
            return _analysis.GetMetadata<TypedExpressionMetadata>(leaf) is { Type: { Optional: true, Definition: { } leafDefinition } }
                && Poly.DomainModeling.Meaning.DomainTypeSystem.WordOf(leafDefinition) is "Boolean";
        return false;
    }

    /// <summary>
    /// Preserves source-order short-circuit when the right operand has statements:
    /// evaluate left, then run the right statements only if the left requires it
    /// (<c>if (t)</c> for and, <c>if (!t)</c> for or).
    /// </summary>
    private LoweredExpression ShortCircuit(LoweredExpression left, LoweredExpression right, bool whenTrue) {
        var t = _names.Next("t");
        Node gate = whenTrue ? t : new SN.Not(t);
        var thenBlock = new Block(
            [.. right.Statements, new Assignment(t, right.Value)],
            right.Variables);
        List<Node> statements = [.. left.Statements, new Assignment(t, left.Value), new IfStatement(gate, thenBlock)];
        return new LoweredExpression(statements, [.. left.Variables, t], t);
    }

    private static bool IsLongType(Node type) => type switch {
        TypeReference { TypeName: "long" or "Int64" or "System.Int64" } => true,
        TypeDefinitionReference { TypeDefinition.Name: "Int64" or "long" or "System.Int64" } => true,
        _ => false,
    };

    private static bool IsLengthBuiltin(DomainExpression operand) =>
        operand is FunctionCall { Name: "Length", Arguments.Count: 1 };

    private static ComparisonKind InvertComparison(ComparisonKind kind) => kind switch {
        ComparisonKind.LessThan => ComparisonKind.GreaterThan,
        ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThanOrEqual,
        ComparisonKind.GreaterThan => ComparisonKind.LessThan,
        ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThanOrEqual,
        _ => kind,
    };

    private static bool FoldLengthComparison(
        DomainExpression lengthOperand, Node loweredLength, ComparisonKind kind, Node loweredBound, out bool alwaysTrue) {
        alwaysTrue = false;
        if (!IsLengthBuiltin(lengthOperand)
            || loweredLength is not SN.Member { MemberName: "Length" })
            return false;
        return FoldBoundedComparison(kind, loweredBound, 0m, int.MaxValue, out alwaysTrue);
    }

    /// <summary>A bare collection count is a stored collection's Count in [0, int.MaxValue].</summary>
    private static bool FoldBareCountComparison(
        DomainExpression countOperand, Node loweredCount, ComparisonKind kind, Node loweredBound, out bool alwaysTrue) {
        alwaysTrue = false;
        if (countOperand is not CountExpr { Body: null }
            || loweredCount is not SN.Member { MemberName: "Count" })
            return false;
        return FoldBoundedComparison(kind, loweredBound, 0m, int.MaxValue, out alwaysTrue);
    }

    private static bool FoldBoundedComparison(
        ComparisonKind kind, Node loweredBound, decimal min, decimal max, out bool alwaysTrue) {
        alwaysTrue = false;
        decimal bound;
        switch (loweredBound) {
            case Constant { Value: int i }: bound = i; break;
            case Constant { Value: long l }: bound = l; break;
            case Constant { Value: decimal m }: bound = m; break;
            case Constant { Value: short sh }: bound = sh; break;
            case Constant { Value: byte b }: bound = b; break;
            case Constant { Value: double d } when d == Math.Floor(d): bound = (decimal)d; break;
            default:
                return false;
        }
        switch (kind) {
            case ComparisonKind.GreaterThanOrEqual:
                if (bound <= min) { alwaysTrue = true; return true; }
                if (bound > max) { alwaysTrue = false; return true; }
                return false;
            case ComparisonKind.GreaterThan:
                if (bound < min) { alwaysTrue = true; return true; }
                if (bound >= max) { alwaysTrue = false; return true; }
                return false;
            case ComparisonKind.LessThanOrEqual:
                if (bound >= max) { alwaysTrue = true; return true; }
                if (bound < min) { alwaysTrue = false; return true; }
                return false;
            case ComparisonKind.LessThan:
                if (bound > max) { alwaysTrue = true; return true; }
                if (bound <= min) { alwaysTrue = false; return true; }
                return false;
            case ComparisonKind.Equal:
                if (bound < min || bound > max) { alwaysTrue = false; return true; }
                return false;
            case ComparisonKind.NotEqual:
                if (bound < min || bound > max) { alwaysTrue = true; return true; }
                return false;
            default:
                return false;
        }
    }

    private static bool TryIntRange(Node node, out int value) {
        switch (node) {
            case Constant { Value: int i }:
                value = i;
                return true;
            case Constant { Value: long l } when l is >= int.MinValue and <= int.MaxValue:
                value = (int)l;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool IsCount(Node node) =>
        node is Member { MemberName: "Count" };

    private static bool IsLinqCount(Node node) =>
        node is Invoke {
            Delegate: Member { MemberName: "Count", Value: NamedTypeReference { FullName: "System.Linq.Enumerable" } }
        };

    private static Node CountConstant(long value) =>
        value is >= int.MinValue and <= int.MaxValue
            ? new Constant((int)value)
            : new Constant(value);
}