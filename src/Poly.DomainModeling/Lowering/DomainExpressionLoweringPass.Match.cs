using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;
using Poly.Introspection.CommonLanguageRuntime;

using SN = Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// match expressions: right-nested Conditional chain with the else value innermost.

public sealed partial class DomainExpressionLoweringPass {
    /// <summary>
    /// The result local of each absent-able <c>match</c> (#936): the chain fills it with the selected arm's value
    /// and leaves it absent, so a consumer asks this local's own null test instead of rebuilding the arm
    /// conditions. Keyed by node identity; the entry is written when <see cref="LowerMatch"/> builds the chain,
    /// before any consumer asks (each consumer lowers the value first).
    /// </summary>
    private readonly Dictionary<MatchExpr, Node> _matchResults = new(Poly.Interpretation.ReferenceEqualityComparer.Instance);

    /// <summary>
    /// <c>match</c> (#409) lowers to a right-nested <see cref="SN.Conditional"/> chain with the
    /// <c>else</c> value innermost, so simulation and printed C# share one conditional. Statements
    /// hoisted by an arm (quantifier loops) are read-only and run before the chain.
    /// </summary>
    protected override LoweredExpression MatchExpr(MatchExpr m) => LowerMatch(m, target: null);

    /// <summary>
    /// The one chain builder. A <c>match</c> has one type, the one analysis stamped (<see cref="MatchTypingMetadata"/>): every
    /// arm is converted to it explicitly, so a Decimal arm and a Number arm share one representation (T-09a). A non-null
    /// <paramref name="target"/> adapts every arm value to the slot the chain is lowered into
    /// (<c>assign Tier to match { … -> Gold }</c> prints qualified members); the bare <c>match</c> form has no target and
    /// lowers each arm normally. The adapter never builds a chain of its own — it calls here. A match that was never
    /// analysed has no type and does not lower.
    /// </summary>
    internal LoweredExpression LowerMatch(MatchExpr m, DomainTypeReference? target) {
        var typing = _analysis.GetMetadata<MatchTypingMetadata>(m)
            ?? throw new InvalidOperationException(
                $"'match' has no analysed type {m.Location.Suffix()}: its arms cannot be converted to one type, so it does not lower.");
        // A match that can be absent (an arm is `null` or optional) fills a local of the optional type instead of a
        // conditional: `(T?)null` cannot share one word with a present arm. Analysis refuses a `null` arm into a required
        // slot (#606). The slot is the target's, or the match's own type when it has no target (an operand, an argument).
        var slot = typing.Unified.Optional ? SlotOf(typing.Unified, target) : null;
        var toDecimal = DomainTypeSystem.WordOf(typing.Unified.Definition) is "Decimal"
            || slot is not null && target is not null && TargetTypeAdapter.IsDecimal(_domain, target.TypeName);
        var arms = m.Arms
            .Select((a, i) => (Condition: RouteCondition(a.Condition), Value: Arm(a.Value, target, typing.ArmTypes[i], toDecimal, slot)))
            .ToList();
        var otherwise = Arm(m.Else, target, typing.ArmTypes[^1], toDecimal, slot);
        // An arm value that reads through an unlinked hop is absent (#936): the arm's own presence guard decides
        // whether the value is read at all, so the chain never dereferences a missing hop. The chain leaves the
        // result local absent when the selected arm is absent, which is the presence a consumer of the match asks
        // for (#936): no condition is evaluated a second time.
        var presences = m.Arms.Select(a => PresenceOf(a.Value, _currentSubject))
            .Append(PresenceOf(m.Else, _currentSubject))
            .ToList();
        if (slot is not null)
            return LowerOptionalMatch(m, arms, otherwise, presences, slot);
        return LowerConditionalMatch(m, typing, arms, otherwise);
    }

    /// <summary>
    /// An absent-able match fills a local of the optional type. Every arm's statements (quantifier loops,
    /// #502 failure guards) run only inside the branch that selects that arm; the else arm's statements run
    /// only in the innermost else. The result local starts absent.
    /// </summary>
    private LoweredExpression LowerOptionalMatch(
        MatchExpr m,
        IReadOnlyList<(LoweredExpression Condition, LoweredExpression Value)> arms,
        LoweredExpression otherwise,
        IReadOnlyList<ValuePresence> presences,
        SN.OptionalTypeReference slot) {
        var result = _names.Next("match");
        bool Lazy(DomainExpression arm) =>
            arm is MatchExpr inner && _analysis.GetMetadata<MatchTypingMetadata>(inner) is { Unified.Optional: true };
        Node Take(LoweredExpression lowered, DomainExpression arm, ValuePresence presence) {
            var bodyNodes = new List<Node>(lowered.Statements);
            if (Lazy(arm)) {
                bodyNodes.Add(new Assignment(result, lowered.Value));
            }
            else if (presence.Guard is { } guard) {
                bodyNodes.Add(new IfStatement(guard, new Block([new Assignment(result, lowered.Value)])));
            }
            else {
                bodyNodes.Add(new Assignment(result, lowered.Value));
            }
            Node body = new Block(bodyNodes, lowered.Variables);
            return _subjectPresence is { } subjectGuard ? new IfStatement(subjectGuard, body) : body;
        }
        Node Build(int index) {
            if (index >= arms.Count)
                return Take(otherwise, m.Else, presences[^1]);
            var arm = arms[index];
            var taken = Take(arm.Value, m.Arms[index].Value, presences[index]);
            var rest = Build(index + 1);
            var ifStmt = new IfStatement(arm.Condition.Value, taken, new Block([rest]));
            return new Block([.. arm.Condition.Statements, ifStmt], arm.Condition.Variables);
        }
        var chain = Build(0);
        _matchResults[m] = result;
        return new LoweredExpression(
            [new Assignment(result, new SN.TypeCast(new Constant(null), slot)), chain], [result], result);
    }

    /// <summary>
    /// A present-typed match with no arm statements keeps the flat right-nested conditional chain. When any
    /// arm or condition has statements (a quantifier loop, a #502 failure guard), the chain fills a result
    /// local and each arm's statements run only inside the branch that selects it, so an untaken arm never
    /// runs a failure guard.
    /// </summary>
    private LoweredExpression LowerConditionalMatch(
        MatchExpr m,
        MatchTypingMetadata typing,
        IReadOnlyList<(LoweredExpression Condition, LoweredExpression Value)> arms,
        LoweredExpression otherwise) {
        if (arms.All(a => a.Condition.Statements.Count == 0 && a.Value.Statements.Count == 0)
            && otherwise.Statements.Count == 0) {
            var value = otherwise.Value;
            for (var i = arms.Count - 1; i >= 0; i--)
                value = new SN.Conditional(arms[i].Condition.Value, arms[i].Value.Value, value);
            return LoweredExpression.Combine([.. arms.SelectMany(a => new[] { a.Condition, a.Value }), otherwise], value);
        }
        var result = _names.Next("match");
        if (DeclaredTypeOf(typing.Unified) is { } declared)
            result = result with { DeclaredType = declared };
        Node Build(int index) {
            if (index >= arms.Count)
                return new Block([.. otherwise.Statements, new Assignment(result, otherwise.Value)], otherwise.Variables);
            var arm = arms[index];
            var taken = new Block([.. arm.Value.Statements, new Assignment(result, arm.Value.Value)], arm.Value.Variables);
            var rest = Build(index + 1);
            var ifStmt = new IfStatement(arm.Condition.Value, taken, new Block([rest]));
            return new Block([.. arm.Condition.Statements, ifStmt], arm.Condition.Variables);
        }
        var chain = Build(0);
        return new LoweredExpression([chain], [result], result);
    }

    private Node? DeclaredTypeOf(ExprType type) {
        if (type.Definition?.GetRuntimeType() is { } runtime)
            return TypeReference.To(runtime);
        return type.DomainName is { } name
            ? DomainModuleLowering.MapDomainTypeRef(new DomainTypeReference(name), _domain, _analysis)
            : null;
    }

    /// <summary>
    /// The optional type of the local an absent-able match fills: the target's own (an enum or primitive slot), else the
    /// match's unified type; null for any other type, which keeps the conditional.
    /// </summary>
    private SN.OptionalTypeReference? SlotOf(ExprType unified, DomainTypeReference? target) {
        if (target is not null && TargetTypeAdapter.OptionalSlot(target, _context) is { } fromTarget)
            return fromTarget;
        var name = unified.DomainName ?? DomainTypeSystem.WordOf(unified.Definition) switch {
            "Number" => "Number",
            "Decimal" => "Decimal",
            "Text" => "Text",
            "Boolean" => "Boolean",
            "Uuid" => "Uuid",
            "Date" => "Date",
            "DateTime" => "DateTime",
            "Time" => "Time",
            "Duration" => "Duration",
            _ => null,
        };
        return name is null ? null : TargetTypeAdapter.OptionalSlot(new DomainTypeReference(name), _context);
    }

    /// <summary>
    /// One arm lowered to the match's type. A conditional arm does not ride the analyzer's implicit-conversion rewrite (that
    /// wraps an <c>Assignment</c>, not a <c>Conditional</c> arm), so a present integer arm of a Decimal match is cast to
    /// <c>decimal</c> here (#605, #623): a scalar word and a Decimal handle never meet in one conditional. A <c>null</c> arm
    /// is the slot's own absent value. The arm's hoisted statements are kept.
    /// </summary>
    private LoweredExpression Arm(
        DomainExpression value, DomainTypeReference? target, ExprType armType, bool toDecimal, SN.OptionalTypeReference? slot) {
        var lowered = value is Literal { Value: null } && slot is not null
            ? LoweredExpression.Of(new SN.TypeCast(new Constant(null), slot))
            : target is null ? Route(value) : AdaptTo(value, target, _currentSubject);
        return toDecimal && !armType.Optional && DomainTypeSystem.WordOf(armType.Definition) is "Int32" or "Number"
            ? lowered with { Value = new SN.TypeCast(lowered.Value, TypeReference.To(typeof(decimal))) }
            : lowered;
    }
}