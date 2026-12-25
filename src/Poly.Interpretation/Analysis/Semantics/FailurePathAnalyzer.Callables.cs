using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

internal sealed partial class FailurePathAnalyzer {
    private sealed class CallableFacts {
        public List<string> Exceptions { get; } = [];
        public List<FailureTransaction> Transactions { get; } = [];
        public List<string> Calls { get; } = [];
    }

    private sealed record CallableEffect(
        IReadOnlyList<FailurePathCondition> Fallthrough,
        IReadOnlyList<FailurePathCondition> Returns,
        IReadOnlyList<FailurePathCondition> Raise,
        bool Unknown) {
        public IReadOnlyList<FailurePathCondition> Normal => Union(Fallthrough, Returns);
        public static CallableEffect True { get; } = new([FailurePathCondition.True], [], [], false);
        public static CallableEffect ReturnsNormally { get; } = new([], [FailurePathCondition.True], [], false);
        public static CallableEffect False { get; } = new([], [], [], false);
        public static CallableEffect Raises { get; } = new([], [], [FailurePathCondition.True], false);
        public static CallableEffect UnknownCall { get; } = new([], [], [], true);
    }

    private static void RecordHelperCall(
        AnalysisContext context, Invoke invoke, FailurePathWalk walk, IFailurePathRules? rules) {
        if (rules is null || walk.CurrentCatch is not { } scope || walk.CurrentCallableId is not { } caller)
            return;
        var effective = context.GetEffectiveNode(invoke);
        var member = context.GetResolvedMember(invoke) ?? context.GetResolvedMember(effective);
        if (member is null || rules.TransactionActionOf(member) != FailureTransactionAction.None)
            return;
        var callee = rules.CallableOf(member);
        if (callee is null)
            return;
        var propagation = scope.Flow is { } flow
            ? flow.Fallthrough || flow.ReturnVoid || flow.ReturnValue
                ? FailurePropagation.Swallowed
                : flow.ThrowRethrow
                    ? FailurePropagation.Escapes
                    : flow.ThrowReplacement ? FailurePropagation.Replaced : FailurePropagation.Unknown
            : FailurePropagation.Unknown;
        walk.HelperCalls.Add(new FailurePathHelperCallSite(caller, callee, invoke, scope.Handler, propagation));
    }

    private static FailureCallableEffect DescribeCallable(
        AnalysisContext context, Node declaration, FailureCallable callable, IFailurePathRules rules,
        FailurePathWalk walk) {
        var body = declaration switch {
            MethodDefinitionNode method => method.Body,
            ConstructorDefinitionNode constructor => constructor.Body,
            _ => null,
        };
        var declarationMember = context.GetResolvedMember(declaration)
            ?? context.GetResolvedMember(context.GetEffectiveNode(declaration));
        if (declarationMember is not null && rules.IsDynamicDispatch(declarationMember)) {
            var dynamicFacts = new CallableFacts();
            if (body is not null)
                _ = EvaluateCallableEffect(context, body, rules, dynamicFacts);
            return new FailureCallableEffect(
                callable, MissingBody: body is null, ContainsUnknown: true,
                [], [],
                [.. dynamicFacts.Exceptions.Distinct(StringComparer.Ordinal)],
                [.. dynamicFacts.Transactions.Distinct()],
                [.. dynamicFacts.Calls.Distinct(StringComparer.Ordinal)]);
        }
        if (declarationMember is not null && rules.ClassifyCall(declarationMember) == FailureCallKind.AlwaysRaises)
            return new FailureCallableEffect(callable, MissingBody: false, ContainsUnknown: false,
                [], [FailurePathCondition.True], [], [], []);
        if (body is null)
            return new FailureCallableEffect(callable, MissingBody: true, ContainsUnknown: false,
                [], [], [], [], []);
        var facts = new CallableFacts();
        var effect = EvaluateCallableEffect(context, body, rules, facts);
        return new FailureCallableEffect(
            callable, MissingBody: false, effect.Unknown,
            effect.Normal, effect.Raise,
            [.. facts.Exceptions.Distinct(StringComparer.Ordinal)],
            [.. facts.Transactions.Distinct()],
            [.. facts.Calls.Distinct(StringComparer.Ordinal)]);
    }

    private static CallableEffect EvaluateCallableEffect(
        AnalysisContext context, Node node, IFailurePathRules rules, CallableFacts facts) {
        switch (node) {
            case MethodDefinitionNode or ConstructorDefinitionNode or Lambda:
                return CallableEffect.True;
            case Block block:
                return EvaluateSequence(context, block.Nodes, rules, facts);
            case Return ret:
                if (ret.Value is null)
                    return CallableEffect.ReturnsNormally;
                var returned = EvaluateCallableEffect(context, ret.Value, rules, facts);
                return new CallableEffect(
                    [], returned.Normal, returned.Raise, returned.Unknown);
            case ThrowStatement throwStatement:
                if (throwStatement.Operand is not null)
                    _ = EvaluateCallableEffect(context, throwStatement.Operand, rules, facts);
                else if (throwStatement.Exception is not null)
                    _ = EvaluateCallableEffect(context, throwStatement.Exception, rules, facts);
                CollectThrowName(context, throwStatement.Operand ?? throwStatement.Exception, throwStatement.IsRethrow, rules, facts);
                return CallableEffect.Raises;
            case ThrowExpression throwExpression:
                _ = EvaluateCallableEffect(context, throwExpression.Operand ?? throwExpression.Value, rules, facts);
                CollectThrowName(context, throwExpression.Operand ?? throwExpression.Value, isRethrow: false, rules, facts);
                return CallableEffect.Raises;
            case IfStatement conditional: {
                    var condition = EvaluateCallableEffect(context, conditional.Condition, rules, facts);
                    var thenEffect = EvaluateCallableEffect(context, conditional.ThenBranch, rules, facts);
                    var elseEffect = conditional.ElseBranch is null
                        ? CallableEffect.True
                        : EvaluateCallableEffect(context, conditional.ElseBranch, rules, facts);
                    return Sequence(condition, Branch(thenEffect, elseEffect));
                }
            case Conditional conditional: {
                    var condition = EvaluateCallableEffect(context, conditional.Condition, rules, facts);
                    var ifTrue = EvaluateCallableEffect(context, conditional.IfTrue, rules, facts);
                    var ifFalse = EvaluateCallableEffect(context, conditional.IfFalse, rules, facts);
                    return Sequence(condition, Branch(ifTrue, ifFalse));
                }
            case Coalesce coalesce: {
                    var left = EvaluateCallableEffect(context, coalesce.LeftHandValue, rules, facts);
                    var right = EvaluateCallableEffect(context, coalesce.RightHandValue, rules, facts);
                    return Sequence(left, Branch(right, CallableEffect.True));
                }
            case WhileLoop loop: {
                    var condition = EvaluateCallableEffect(context, loop.Condition, rules, facts);
                    if (TryConstantCondition(context, loop.Condition, out var constant)) {
                        if (!constant)
                            return condition;
                        var body = loop.Body is null ? CallableEffect.True : EvaluateCallableEffect(context, loop.Body, rules, facts);
                        return Sequence(condition, EndlessLoopEffect(body, ContainsBreak(loop.Body)));
                    }
                    var repeated = loop.Body is null ? CallableEffect.True : EvaluateCallableEffect(context, loop.Body, rules, facts);
                    return Sequence(condition, Branch(repeated, CallableEffect.True));
                }
            case DoWhileLoop loop: {
                    var body = EvaluateCallableEffect(context, loop.Body, rules, facts);
                    var condition = EvaluateCallableEffect(context, loop.Condition, rules, facts);
                    if (TryConstantCondition(context, loop.Condition, out var constant)) {
                        if (!constant)
                            return Sequence(body, condition);
                        var loopEffect = EndlessLoopEffect(body, ContainsBreak(loop.Body));
                        return new CallableEffect(
                            loopEffect.Fallthrough, loopEffect.Returns, loopEffect.Raise,
                            loopEffect.Unknown || condition.Unknown);
                    }
                    return Sequence(body, condition);
                }
            case ForLoop loop: {
                    var initializer = loop.Initializer is null ? CallableEffect.True : EvaluateCallableEffect(context, loop.Initializer, rules, facts);
                    var condition = loop.Condition is null ? CallableEffect.True : EvaluateCallableEffect(context, loop.Condition, rules, facts);
                    if (loop.Condition is null || (TryConstantCondition(context, loop.Condition, out var constant) && constant)) {
                        var body = loop.Body is null ? CallableEffect.True : EvaluateCallableEffect(context, loop.Body, rules, facts);
                        var increment = loop.Increment is null ? CallableEffect.True : EvaluateCallableEffect(context, loop.Increment, rules, facts);
                        var iteration = Sequence(body, increment);
                        return Sequence(initializer, EndlessLoopEffect(iteration, ContainsBreak(loop.Body)));
                    }
                    if (TryConstantCondition(context, loop.Condition, out var falseValue) && !falseValue)
                        return Sequence(initializer, condition);
                    var repeated = loop.Body is null ? CallableEffect.True : EvaluateCallableEffect(context, loop.Body, rules, facts);
                    var step = loop.Increment is null ? CallableEffect.True : EvaluateCallableEffect(context, loop.Increment, rules, facts);
                    return Sequence(initializer, Sequence(condition, Branch(Sequence(repeated, step), CallableEffect.True)));
                }
            case ForEachLoop loop: {
                    var collection = EvaluateCallableEffect(context, loop.Collection, rules, facts);
                    var body = loop.Body is null ? CallableEffect.True : EvaluateCallableEffect(context, loop.Body, rules, facts);
                    return Sequence(collection, Branch(body, CallableEffect.True));
                }
            case SwitchStatement switchStatement: {
                    var value = EvaluateCallableEffect(context, switchStatement.Value, rules, facts);
                    var arms = CallableEffect.False;
                    foreach (var item in switchStatement.Cases) {
                        var arm = EvaluateCallableEffect(context, item.Body, rules, facts);
                        if (item.Guard is not null)
                            arm = Sequence(EvaluateCallableEffect(context, item.Guard, rules, facts), arm);
                        if (item.Pattern is not null)
                            arm = Sequence(EvaluateCallableEffect(context, item.Pattern, rules, facts), arm);
                        arms = Branch(arms, arm);
                    }
                    arms = switchStatement.DefaultCase is { } defaultCase
                        ? Branch(arms, EvaluateCallableEffect(context, defaultCase, rules, facts))
                        : Branch(arms, CallableEffect.True);
                    return Sequence(value, arms);
                }
            case SwitchExpression switchExpression: {
                    var subject = EvaluateCallableEffect(context, switchExpression.Subject, rules, facts);
                    var arms = switchExpression.Arms.Count == 0 ? CallableEffect.True : CallableEffect.False;
                    foreach (var arm in switchExpression.Arms) {
                        var value = EvaluateCallableEffect(context, arm.Value, rules, facts);
                        if (arm.Guard is not null)
                            value = Sequence(EvaluateCallableEffect(context, arm.Guard, rules, facts), value);
                        if (arm.Pattern is not null)
                            value = Sequence(EvaluateCallableEffect(context, arm.Pattern, rules, facts), value);
                        arms = Branch(arms, value);
                    }
                    return Sequence(subject, arms);
                }
            case TryCatchFinally tryCatch: {
                    var tried = EvaluateCallableEffect(context, tryCatch.TryBlock, rules, facts);
                    var clauses = tryCatch.CatchClauses ?? [];
                    var catches = CallableEffect.False;
                    var mayNotCatch = false;
                    foreach (var clause in clauses) {
                        var hasFilter = clause.Filter is not null;
                        var resolvedType = clause.ExceptionType is { } exceptionNode
                            ? ResolvedType(context, exceptionNode)
                            : null;
                        var catchAll = clause.ExceptionType is null
                            ? rules.IsCatchAll(null, hasFilter)
                            : resolvedType is not null && rules.IsCatchAll(resolvedType, hasFilter);
                        if (!catchAll)
                            mayNotCatch = true;
                        catches = Branch(catches, EvaluateCallableEffect(context, clause.Body, rules, facts));
                    }
                    var combined = clauses.Count > 0
                        ? (mayNotCatch ? tried : Branch(tried, catches))
                        : tried;
                    if (mayNotCatch)
                        combined = new CallableEffect(
                            combined.Fallthrough, combined.Returns, combined.Raise, true);
                    return tryCatch.FinallyBlock is { } finallyBlock
                        ? ApplyFinally(combined, EvaluateCallableEffect(context, finallyBlock, rules, facts))
                        : combined;
                }
            case UsingStatement usingStatement:
                return Sequence(
                    EvaluateCallableEffect(context, usingStatement.Resource, rules, facts),
                    EvaluateCallableEffect(context, usingStatement.Body, rules, facts));
            case LabelDeclaration labeled:
                return EvaluateCallableEffect(context, labeled.Statement, rules, facts);
            case BreakStatement or ContinueStatement or GotoStatement or YieldStatement:
                return CallableEffect.True;
            case Invoke invoke:
                return Sequence(
                    EvaluateChildrenCallable(context, invoke.Children, rules, facts),
                    CallEffect(context, invoke, rules, facts));
            case New or TargetTypedNew:
                return Sequence(
                    EvaluateChildrenCallable(context, node.Children, rules, facts),
                    CallEffect(context, node, rules, facts));
            case ExtensionNode:
                return node.Children.Any()
                    ? EvaluateChildrenCallable(context, node.Children, rules, facts)
                    : CallableEffect.UnknownCall;
            case Poly.AbstractSyntax.Nodes.Expression or Poly.AbstractSyntax.Nodes.Statement:
                return node.Children.Any()
                    ? EvaluateChildrenCallable(context, node.Children, rules, facts)
                    : CallableEffect.True;
            default:
                return node.Children.Any()
                    ? EvaluateChildrenCallable(context, node.Children, rules, facts)
                    : CallableEffect.True;
        }
    }

    private static CallableEffect ApplyFinally(CallableEffect result, CallableEffect fin) {
        var reachable = Union(Union(result.Fallthrough, result.Returns), result.Raise);
        return new CallableEffect(
            And(result.Fallthrough, fin.Fallthrough),
            Union(And(result.Returns, fin.Fallthrough), And(reachable, fin.Returns)),
            Union(And(result.Raise, fin.Fallthrough), And(reachable, fin.Raise)),
            result.Unknown || (reachable.Count > 0 && fin.Unknown));
    }

    private static CallableEffect EndlessLoopEffect(CallableEffect body, bool hasBreak) {
        if (hasBreak)
            return body;
        return new CallableEffect([], body.Returns, body.Raise, body.Unknown);
    }

    private static bool ContainsBreak(Node? node) {
        if (node is null)
            return false;
        return node switch {
            BreakStatement => true,
            WhileLoop or DoWhileLoop or ForLoop or ForEachLoop or SwitchStatement or SwitchExpression or Lambda => false,
            _ => node.Children.Any(static child => ContainsBreak(child)),
        };
    }

    private static CallableEffect EvaluateSequence(
        AnalysisContext context, IEnumerable<Node> nodes, IFailurePathRules rules, CallableFacts facts) {
        var effect = CallableEffect.True;
        foreach (var node in nodes)
            effect = Sequence(effect, EvaluateCallableEffect(context, node, rules, facts));
        return effect;
    }

    private static CallableEffect EvaluateChildrenCallable(
        AnalysisContext context, IEnumerable<Node> children, IFailurePathRules rules, CallableFacts facts) =>
        EvaluateSequence(context, children, rules, facts);

    private static CallableEffect CallEffect(
        AnalysisContext context, Node call, IFailurePathRules rules, CallableFacts facts) {
        var effective = context.GetEffectiveNode(call);
        var member = context.GetResolvedMember(call) ?? context.GetResolvedMember(effective);
        if (member is null)
            return CallableEffect.UnknownCall;
        var action = rules.TransactionActionOf(member);
        if (action != FailureTransactionAction.None) {
            string? savepoint = null;
            if (action is FailureTransactionAction.RollbackToSavepoint or FailureTransactionAction.Savepoint
                && call is Invoke { Arguments.Length: > 0 } invoke) {
                var argument = invoke.Arguments[0];
                var argumentEffective = context.GetEffectiveNode(argument);
                if ((argumentEffective as Constant ?? argument as Constant) is { Value: string name } && !string.IsNullOrWhiteSpace(name))
                    savepoint = name;
            }
            facts.Transactions.Add(new FailureTransaction(action, savepoint));
        }
        var callable = rules.CallableOf(member);
        var kind = rules.ClassifyCall(member);
        if (callable is not null) {
            facts.Calls.Add(callable.Id);
            return kind switch {
                FailureCallKind.AlwaysRaises => CallableEffect.Raises,
                FailureCallKind.Returns or FailureCallKind.None => CallableEffect.True,
                _ => new CallableEffect(
                    [new FailurePathCondition([new FailurePathConditionAtom(callable.Id, FailureCallableOutcome.ReturnsNormally)])],
                    [],
                    [new FailurePathCondition([new FailurePathConditionAtom(callable.Id, FailureCallableOutcome.AlwaysRaises)])],
                    false),
            };
        }
        return kind switch {
            FailureCallKind.AlwaysRaises => CallableEffect.Raises,
            FailureCallKind.Returns or FailureCallKind.None => CallableEffect.True,
            _ => CallableEffect.UnknownCall,
        };
    }

    private static void CollectThrowName(
        AnalysisContext context, Node? operand, bool isRethrow, IFailurePathRules rules, CallableFacts facts) {
        if (isRethrow || operand is null)
            return;
        var effective = context.GetEffectiveNode(operand);
        var type = context.GetResolvedType(operand) ?? context.GetResolvedType(effective);
        var name = type is null ? null : rules.ExceptionName(type);
        if (string.IsNullOrWhiteSpace(name)
            && (effective as Constant ?? operand as Constant) is { Value: string text }
            && !string.IsNullOrWhiteSpace(text))
            name = text;
        if (!string.IsNullOrWhiteSpace(name))
            facts.Exceptions.Add(name);
    }

    private static CallableEffect Sequence(CallableEffect first, CallableEffect second) => new(
        And(first.Fallthrough, second.Fallthrough),
        Union(first.Returns, And(first.Fallthrough, second.Returns)),
        Union(first.Raise, And(first.Fallthrough, second.Raise)),
        first.Unknown || (first.Fallthrough.Count > 0 && second.Unknown));

    private static CallableEffect Branch(CallableEffect left, CallableEffect right) => new(
        Union(left.Fallthrough, right.Fallthrough),
        Union(left.Returns, right.Returns),
        Union(left.Raise, right.Raise),
        left.Unknown || right.Unknown);

    private static IReadOnlyList<FailurePathCondition> And(
        IReadOnlyList<FailurePathCondition> left, IReadOnlyList<FailurePathCondition> right) {
        if (left.Count == 0 || right.Count == 0)
            return [];
        var result = new List<FailurePathCondition>();
        foreach (var first in left)
            foreach (var second in right) {
                var atoms = new List<FailurePathConditionAtom>(first.Atoms.Count + second.Atoms.Count);
                atoms.AddRange(first.Atoms);
                atoms.AddRange(second.Atoms);
                AddCondition(result, atoms);
            }
        return result;
    }

    private static IReadOnlyList<FailurePathCondition> Union(
        IReadOnlyList<FailurePathCondition> left, IReadOnlyList<FailurePathCondition> right) {
        var result = new List<FailurePathCondition>(left.Count + right.Count);
        foreach (var condition in left)
            AddCondition(result, condition.Atoms);
        foreach (var condition in right)
            AddCondition(result, condition.Atoms);
        return result;
    }

    private static void AddCondition(List<FailurePathCondition> conditions, IReadOnlyList<FailurePathConditionAtom> atoms) {
        if (conditions.Any(existing => existing.Atoms.Count == atoms.Count
                && existing.Atoms.Zip(atoms).All(static pair => pair.First == pair.Second)))
            return;
        conditions.Add(atoms.Count == 0 ? FailurePathCondition.True : new FailurePathCondition(atoms));
    }
}
