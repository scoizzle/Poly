using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>The shared failure-path analysis pass: walks the lowered tree once and records the local failure
/// paths the language's <see cref="IFailurePathRules"/> supports.</summary>
internal sealed partial class FailurePathAnalyzer : INodeAnalyzer {
    public const string Id = "FailurePath";
    private const string SwallowedFailureCode = "FLP0001";
    private const string SwallowedFailureMessage =
        "Failure handler completes normally without rethrowing, so the exception is swallowed; handle the failure, rethrow the exception, or remove the handler.";

    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(node);
        var rules = context.TypeSystem.Rule<IFailurePathRules>();
        var candidates = new List<FailurePathMetadata>();
        Visit(context, node, new FailurePathWalk(), rules, candidates);
        context.SetModuleMetadata(new FailurePathCatalogMetadata(candidates));
    }

    partial void OnThrowStatement(AnalysisContext context, ThrowStatement node, FailurePathWalk walk);
    partial void OnAsyncNode(AnalysisContext context, Node node, FailurePathWalk walk);
    partial void OnTransactionCall(AnalysisContext context, Invoke invoke, FailurePathWalk walk);
    partial void OnBoundaryNode(AnalysisContext context, Node node, FailurePathWalk walk);

    private void Visit(
        AnalysisContext context, Node node, FailurePathWalk walk, IFailurePathRules? rules,
        List<FailurePathMetadata> candidates) {
        ArgumentNullException.ThrowIfNull(node);
        ExecutionStack.Ensure();
        var savedCallable = walk.CurrentCallable;
        var savedMember = walk.Member;
        if (node is MethodDefinitionNode or ConstructorDefinitionNode or Lambda) {
            walk.CurrentCallable = node;
            walk.Member = node switch {
                MethodDefinitionNode method => method.Name,
                _ => savedMember,
            };
        }
        OnBoundaryNode(context, node, walk);
        switch (node) {
            case MethodDefinitionNode or Lambda:
                OnAsyncNode(context, node, walk);
                break;
            default:
                break;
        }
        switch (node) {
            case Invoke or New or TargetTypedNew:
                walk.VisitedCalls.Add(node.Id);
                break;
            default:
                break;
        }
        switch (node) {
            case TryCatchFinally tryCatch:
                VisitChild(context, node, tryCatch.TryBlock, walk, rules, candidates,
                    FailurePathExpressionPosition.None);
                foreach (var clause in tryCatch.CatchClauses ?? []) {
                    var exceptionType = clause.ExceptionType is { } exceptionNode
                        ? ResolvedType(context, exceptionNode)
                        : null;
                    if (rules is not null && rules.Supports(FailurePathKind.SwallowedFailure))
                        AnalyzeCatchClause(context, clause, rules, exceptionType, candidates);
                    if (clause.ExceptionType is { } typeNode)
                        VisitChild(context, node, typeNode, walk, rules, candidates, FailurePathExpressionPosition.None);
                    if (clause.Filter is { } filter)
                        VisitChild(context, node, filter, walk, rules, candidates, FailurePathExpressionPosition.None);
                    foreach (var other in clause.AlsoCatches ?? [])
                        VisitChild(context, node, other, walk, rules, candidates, FailurePathExpressionPosition.None);
                    walk.PushScope(new FailurePathCatchScope(clause, exceptionType));
                    VisitChild(context, node, clause.Body, walk, rules, candidates, FailurePathExpressionPosition.None);
                    walk.PopScope();
                }
                if (tryCatch.FinallyBlock is { } finallyBlock)
                    VisitChild(context, node, finallyBlock, walk, rules, candidates, FailurePathExpressionPosition.None);
                break;
            case ThrowStatement throwStatement:
                OnThrowStatement(context, throwStatement, walk);
                VisitChildren(context, node, walk, rules, candidates);
                break;
            case Invoke invoke:
                OnTransactionCall(context, invoke, walk);
                VisitChildren(context, node, walk, rules, candidates);
                break;
            default:
                VisitChildren(context, node, walk, rules, candidates);
                break;
        }
        walk.CurrentCallable = savedCallable;
        walk.Member = savedMember;
    }

    private void VisitChildren(
        AnalysisContext context, Node node, FailurePathWalk walk, IFailurePathRules? rules,
        List<FailurePathMetadata> candidates) {
        foreach (var child in node.Children)
            VisitChild(context, node, child, walk, rules, candidates, PositionOf(node, child));
    }

    private void VisitChild(
        AnalysisContext context, Node parent, Node child, FailurePathWalk walk, IFailurePathRules? rules,
        List<FailurePathMetadata> candidates, FailurePathExpressionPosition position) {
        var savedParent = walk.Parent;
        var savedPosition = walk.Position;
        walk.Parent = parent;
        walk.Position = position;
        Visit(context, child, walk, rules, candidates);
        walk.Parent = savedParent;
        walk.Position = savedPosition;
    }

    private static FailurePathExpressionPosition PositionOf(Node parent, Node child) =>
        parent is Block && child is Poly.AbstractSyntax.Nodes.Expression
            ? parent is Assignment { Destination: Variable { Name: "_" } } ? FailurePathExpressionPosition.Discard
                : FailurePathExpressionPosition.Statement
            : parent is Assignment { Destination: Variable { Name: "_" } } assignment && ReferenceEquals(assignment.Value, child)
                ? FailurePathExpressionPosition.Discard
                : FailurePathExpressionPosition.None;

    private static ITypeDefinition? ResolvedType(AnalysisContext context, Node node) =>
        context.GetResolvedType(node) ?? context.GetResolvedType(context.GetEffectiveNode(node));

    private static void AnalyzeCatchClause(
        AnalysisContext context, CatchClause clause, IFailurePathRules rules, ITypeDefinition? resolvedType,
        List<FailurePathMetadata> candidates) {
        var hasFilter = clause.Filter is not null;
        var catchesAll = rules.IsCatchAll(resolvedType, hasFilter);
        var bodyEmpty = IsEmptyBody(clause.Body);
        var names = new List<string>();
        if (clause.ExceptionType is { } exceptionNode)
            AddExceptionName(names, rules, resolvedType, exceptionNode, context);
        foreach (var other in clause.AlsoCatches ?? [])
            AddExceptionName(names, rules, ResolvedType(context, other), other, context);
        var flow = Evaluate(context, clause.Body, rules);
        var canCompleteNormally = flow.Fallthrough || flow.ReturnVoid || flow.ReturnValue;
        if (!canCompleteNormally)
            return;
        var outcome = flow.ReturnValue ? FailureHandlerOutcome.ReturnsValue : FailureHandlerOutcome.ReturnsNormally;
        var observation = FailurePathObservation.None;
        if (flow.Fallthrough)
            observation = FailurePathObservation.Or(observation, flow.FallthroughObs);
        if (flow.ReturnVoid || flow.ReturnValue)
            observation = FailurePathObservation.Or(observation, flow.ReturnObs);
        var handler = new FailureHandler(names, catchesAll, hasFilter, bodyEmpty, outcome);
        var site = rules.HandlerSite(bodyEmpty, catchesAll, hasFilter);
        var category = rules.Language switch {
            "csharp" => "csharp.swallowed-failure",
            "plsql" => "plsql.handler",
            var language => $"{language}.swallowed-failure",
        };
        var severity = catchesAll || bodyEmpty ? FailurePathSeverity.Warning : FailurePathSeverity.Hint;
        var cleared = observation.Clears;
        var clearance = cleared
            ? (observation.UnknownCallee || observation.Opaque
                ? FailurePathClearance.UnknownCallee : FailurePathClearance.ProvenRaises)
            : FailurePathClearance.None;
        var propagation = cleared ? FailurePropagation.Unknown : FailurePropagation.Swallowed;
        var metadata = new FailurePathMetadata(
            clause.Body, FailurePathKind.SwallowedFailure, site, category, severity, SwallowedFailureCode,
            SwallowedFailureMessage, handler, propagation, new FailureCrossing(false), FailurePathTraits.None,
            clearance);
        candidates.Add(metadata);
        if (context.GetMetadata<FailurePathMetadata>(clause.Body) is null)
            context.SetMetadata(clause.Body, metadata);
        if (cleared)
            return;
        var diagnosticSeverity = severity switch {
            FailurePathSeverity.Warning => DiagnosticSeverity.Warning,
            FailurePathSeverity.Hint => DiagnosticSeverity.Hint,
        };
        context.ReportDiagnostic(clause.Body, diagnosticSeverity, metadata.Message, metadata.Code);
    }

    private static void AddExceptionName(
        List<string> names, IFailurePathRules rules, ITypeDefinition? resolvedType, Node exceptionNode,
        AnalysisContext context) {
        var name = rules.ExceptionName(resolvedType);
        if (string.IsNullOrWhiteSpace(name)) {
            var effective = context.GetEffectiveNode(exceptionNode);
            name = (effective as TypeReference)?.TypeName ?? effective.ToString();
        }
        if (!string.IsNullOrWhiteSpace(name))
            names.Add(name);
    }

    private static bool IsEmptyBody(Node body) =>
        body is Block block && block.Nodes.All(static node => IsEmptyBody(node));

    // ── Local handler-path evaluation ──

    private static FailurePathFlow Evaluate(
        AnalysisContext context, Node node, IFailurePathRules rules) {
        ExecutionStack.Ensure();
        switch (node) {
            case Block block:
                return EvaluateSequence(context, block.Nodes, rules);
            case ThrowStatement throwStatement:
                return throwStatement.IsRethrow ? FailurePathFlow.Rethrow : FailurePathFlow.Replacement;
            case ThrowExpression:
                return FailurePathFlow.Replacement;
            case Return ret:
                return EvaluateReturn(context, ret, rules);
            case IfStatement conditional:
                return EvaluateIf(context, conditional, rules);
            case WhileLoop loop:
                return EvaluateLoop(context, loop.Condition, loop.Body, rules);
            case DoWhileLoop loop:
                return EvaluateDoWhile(context, loop, rules);
            case ForLoop loop:
                return EvaluateFor(context, loop, rules);
            case ForEachLoop loop:
                return EvaluateForEach(context, loop, rules);
            case SwitchStatement switchStatement:
                return EvaluateSwitch(context, switchStatement, rules);
            case SwitchExpression switchExpression:
                return EvaluateSwitchExpression(context, switchExpression, rules);
            case TryCatchFinally tryCatch:
                return EvaluateTry(context, tryCatch, rules);
            case UsingStatement usingStatement:
                return FailurePathFlow.Then(
                    Evaluate(context, usingStatement.Resource, rules),
                    Evaluate(context, usingStatement.Body, rules));
            case LabelDeclaration labeled:
                return Evaluate(context, labeled.Statement, rules);
            case BreakStatement or ContinueStatement or Comment:
                return FailurePathFlow.Normal;
            case GotoStatement:
                return FailurePathFlow.Normal.WithNormalObservation(new FailurePathObservation(false, false, true));
            case YieldStatement:
                return FailurePathFlow.Normal.WithNormalObservation(new FailurePathObservation(false, false, true));
            case Lambda:
                return FailurePathFlow.Normal;
            case ExtensionNode:
                return FailurePathFlow.Normal.WithNormalObservation(new FailurePathObservation(false, false, true));
            case Conditional conditional:
                return EvaluateConditional(context, conditional, rules);
            case Coalesce coalesce: {
                    var left = Evaluate(context, coalesce.LeftHandValue, rules);
                    var right = FailurePathFlow.Then(left, Evaluate(context, coalesce.RightHandValue, rules));
                    return FailurePathFlow.Union(left, right);
                }
            case Invoke or New or TargetTypedNew:
                return EvaluateCall(context, node, rules);
            case Poly.AbstractSyntax.Nodes.Expression expression:
                return EvaluateChildren(context, expression.Children, rules);
            case Statement:
                return FailurePathFlow.Normal.WithNormalObservation(new FailurePathObservation(false, false, true));
            default:
                return EvaluateChildren(context, node.Children, rules);
        }
    }

    private static FailurePathFlow EvaluateSequence(
        AnalysisContext context, IEnumerable<Node> nodes, IFailurePathRules rules) {
        var flow = FailurePathFlow.Normal;
        foreach (var node in nodes)
            flow = FailurePathFlow.Then(flow, Evaluate(context, node, rules));
        return flow;
    }

    private static FailurePathFlow EvaluateChildren(
        AnalysisContext context, IEnumerable<Node> children, IFailurePathRules rules) {
        var flow = FailurePathFlow.Normal;
        foreach (var child in children)
            flow = FailurePathFlow.Then(flow, Evaluate(context, child, rules));
        return flow;
    }

    private static FailurePathFlow EvaluateReturn(
        AnalysisContext context, Return ret, IFailurePathRules rules) {
        if (ret.Value is null)
            return new FailurePathFlow(false, FailurePathObservation.None, true, false,
                FailurePathObservation.None, false, false);
        var value = Evaluate(context, ret.Value, rules);
        var returnObs = value.Fallthrough ? value.FallthroughObs : FailurePathObservation.None;
        return new FailurePathFlow(false, FailurePathObservation.None, false, true, returnObs,
            value.ThrowRethrow, value.ThrowReplacement);
    }

    private static FailurePathFlow EvaluateIf(
        AnalysisContext context, IfStatement conditional, IFailurePathRules rules) {
        var condition = Evaluate(context, conditional.Condition, rules);
        var thenFlow = FailurePathFlow.Then(condition, Evaluate(context, conditional.ThenBranch, rules));
        var elseFlow = conditional.ElseBranch is null
            ? condition
            : FailurePathFlow.Then(condition, Evaluate(context, conditional.ElseBranch, rules));
        return FailurePathFlow.Union(thenFlow, elseFlow);
    }

    private static FailurePathFlow EvaluateConditional(
        AnalysisContext context, Conditional conditional, IFailurePathRules rules) {
        var condition = Evaluate(context, conditional.Condition, rules);
        var ifTrue = FailurePathFlow.Then(condition, Evaluate(context, conditional.IfTrue, rules));
        var ifFalse = FailurePathFlow.Then(condition, Evaluate(context, conditional.IfFalse, rules));
        return FailurePathFlow.Union(ifTrue, ifFalse);
    }

    private static FailurePathFlow EvaluateLoop(
        AnalysisContext context, Node? conditionNode, Node? bodyNode, IFailurePathRules rules) {
        var condition = conditionNode is null ? FailurePathFlow.Normal : Evaluate(context, conditionNode, rules);
        var body = bodyNode is null ? FailurePathFlow.Normal : Evaluate(context, bodyNode, rules);
        var once = FailurePathFlow.Then(condition, body);
        var exit = FailurePathFlow.Then(once, conditionNode is null ? FailurePathFlow.Normal : condition);
        return FailurePathFlow.Union(FailurePathFlow.Union(condition, once), exit);
    }

    private static FailurePathFlow EvaluateDoWhile(
        AnalysisContext context, DoWhileLoop loop, IFailurePathRules rules) {
        var body = Evaluate(context, loop.Body, rules);
        var condition = Evaluate(context, loop.Condition, rules);
        return FailurePathFlow.Then(body, condition);
    }

    private static FailurePathFlow EvaluateFor(
        AnalysisContext context, ForLoop loop, IFailurePathRules rules) {
        var initializer = loop.Initializer is null ? FailurePathFlow.Normal : Evaluate(context, loop.Initializer, rules);
        var condition = loop.Condition is null ? FailurePathFlow.Normal : Evaluate(context, loop.Condition, rules);
        var body = Evaluate(context, loop.Body, rules);
        var increment = loop.Increment is null ? FailurePathFlow.Normal : Evaluate(context, loop.Increment, rules);
        var once = FailurePathFlow.Then(FailurePathFlow.Then(condition, body), increment);
        var exit = FailurePathFlow.Then(once, condition);
        var loopFlow = FailurePathFlow.Union(FailurePathFlow.Union(condition, once), exit);
        return FailurePathFlow.Then(initializer, loopFlow);
    }

    private static FailurePathFlow EvaluateForEach(
        AnalysisContext context, ForEachLoop loop, IFailurePathRules rules) {
        var collection = Evaluate(context, loop.Collection, rules);
        var body = Evaluate(context, loop.Body, rules);
        return FailurePathFlow.Union(collection, FailurePathFlow.Then(collection, body));
    }

    private static FailurePathFlow EvaluateSwitch(
        AnalysisContext context, SwitchStatement switchStatement, IFailurePathRules rules) {
        var value = Evaluate(context, switchStatement.Value, rules);
        var arms = FailurePathFlow.None;
        foreach (var item in switchStatement.Cases) {
            var body = Evaluate(context, item.Body, rules);
            if (item.Guard is { } guard)
                body = FailurePathFlow.Then(Evaluate(context, guard, rules), body);
            body = FailurePathFlow.Then(Evaluate(context, item.Pattern, rules), body);
            arms = FailurePathFlow.Union(arms, body);
        }
        if (switchStatement.DefaultCase is { } defaultCase)
            arms = FailurePathFlow.Union(arms, Evaluate(context, defaultCase, rules));
        else
            arms = FailurePathFlow.Union(arms, FailurePathFlow.Normal);
        return FailurePathFlow.Then(value, arms);
    }

    private static FailurePathFlow EvaluateSwitchExpression(
        AnalysisContext context, SwitchExpression switchExpression, IFailurePathRules rules) {
        var subject = Evaluate(context, switchExpression.Subject, rules);
        if (switchExpression.Arms.Count == 0)
            return subject;
        var arms = FailurePathFlow.None;
        foreach (var arm in switchExpression.Arms) {
            var value = Evaluate(context, arm.Value, rules);
            if (arm.Guard is { } guard)
                value = FailurePathFlow.Then(Evaluate(context, guard, rules), value);
            value = FailurePathFlow.Then(Evaluate(context, arm.Pattern, rules), value);
            arms = FailurePathFlow.Union(arms, value);
        }
        return FailurePathFlow.Then(subject, arms);
    }

    private static FailurePathFlow EvaluateTry(
        AnalysisContext context, TryCatchFinally tryCatch, IFailurePathRules rules) {
        var tryFlow = Evaluate(context, tryCatch.TryBlock, rules);
        var catches = tryCatch.CatchClauses ?? [];
        var result = tryFlow;
        if (catches.Count > 0) {
            var caught = FailurePathFlow.None;
            foreach (var clause in catches)
                caught = FailurePathFlow.Union(caught, Evaluate(context, clause.Body, rules));
            result = FailurePathFlow.Union(tryFlow, caught);
        }
        if (tryCatch.FinallyBlock is { } finallyBlock) {
            var finallyFlow = Evaluate(context, finallyBlock, rules);
            if (finallyFlow.Fallthrough)
                result = result.WithNormalObservation(finallyFlow.FallthroughObs);
            result = new FailurePathFlow(
                result.Fallthrough, result.FallthroughObs,
                result.ReturnVoid || finallyFlow.ReturnVoid,
                result.ReturnValue || finallyFlow.ReturnValue,
                FailurePathObservation.Or(result.ReturnObs, finallyFlow.ReturnObs),
                result.ThrowRethrow || finallyFlow.ThrowRethrow,
                result.ThrowReplacement || finallyFlow.ThrowReplacement);
        }
        return result;
    }

    private static FailurePathFlow EvaluateCall(
        AnalysisContext context, Node call, IFailurePathRules rules) {
        var flow = EvaluateChildren(context, call.Children, rules);
        var kind = rules.ClassifyCall(context.GetResolvedMember(call));
        var observation = kind switch {
            FailureCallKind.Unknown => new FailurePathObservation(true, false, false),
            FailureCallKind.AlwaysRaises => new FailurePathObservation(false, true, false),
            FailureCallKind.Returns => FailurePathObservation.None,
            FailureCallKind.None => FailurePathObservation.None,
        };
        if (!flow.Fallthrough || !observation.Clears)
            return flow;
        return flow.WithNormalObservation(observation);
    }
}

/// <summary>The state the failure-path walk threads through its hooks: active handler scopes, the parent node
/// and expression position, the current callable/member, and the call sites already visited.</summary>
internal sealed class FailurePathWalk {
    private readonly Stack<FailurePathCatchScope> _scopes = new();

    public IReadOnlyCollection<FailurePathCatchScope> Scopes => _scopes;
    public FailurePathCatchScope? CurrentCatch => _scopes.Count == 0 ? null : _scopes.Peek();
    public Node? Parent { get; set; }
    public FailurePathExpressionPosition Position { get; set; }
    public Node? CurrentCallable { get; set; }
    public string? Member { get; set; }
    public HashSet<NodeId> VisitedCalls { get; } = [];

    public void PushScope(FailurePathCatchScope scope) => _scopes.Push(scope);
    public void PopScope() => _scopes.Pop();
}

internal sealed record FailurePathCatchScope(CatchClause Clause, ITypeDefinition? ExceptionType);

internal enum FailurePathExpressionPosition {
    None,
    Statement,
    Discard,
}

internal readonly record struct FailurePathObservation(bool UnknownCallee, bool AlwaysRaises, bool Opaque) {
    public static FailurePathObservation None => default;
    public bool Clears => UnknownCallee || AlwaysRaises || Opaque;

    public static FailurePathObservation Or(FailurePathObservation left, FailurePathObservation right) =>
        new(left.UnknownCallee || right.UnknownCallee, left.AlwaysRaises || right.AlwaysRaises,
            left.Opaque || right.Opaque);
}

internal readonly record struct FailurePathFlow(
    bool Fallthrough,
    FailurePathObservation FallthroughObs,
    bool ReturnVoid,
    bool ReturnValue,
    FailurePathObservation ReturnObs,
    bool ThrowRethrow,
    bool ThrowReplacement) {
    public static FailurePathFlow None => default;
    public static FailurePathFlow Normal => new(true, FailurePathObservation.None, false, false,
        FailurePathObservation.None, false, false);
    public static FailurePathFlow Rethrow => new(false, FailurePathObservation.None, false, false,
        FailurePathObservation.None, true, false);
    public static FailurePathFlow Replacement => new(false, FailurePathObservation.None, false, false,
        FailurePathObservation.None, false, true);

    public bool CanCompleteNormally => Fallthrough || ReturnVoid || ReturnValue;

    public FailurePathFlow WithNormalObservation(FailurePathObservation observation) => new(
        Fallthrough,
        Fallthrough ? FailurePathObservation.Or(FallthroughObs, observation) : FallthroughObs,
        ReturnVoid,
        ReturnValue,
        ReturnVoid || ReturnValue ? FailurePathObservation.Or(ReturnObs, observation) : ReturnObs,
        ThrowRethrow,
        ThrowReplacement);

    public static FailurePathFlow Union(FailurePathFlow left, FailurePathFlow right) => new(
        left.Fallthrough || right.Fallthrough,
        FailurePathObservation.Or(
            left.Fallthrough ? left.FallthroughObs : FailurePathObservation.None,
            right.Fallthrough ? right.FallthroughObs : FailurePathObservation.None),
        left.ReturnVoid || right.ReturnVoid,
        left.ReturnValue || right.ReturnValue,
        FailurePathObservation.Or(
            left.ReturnVoid || left.ReturnValue ? left.ReturnObs : FailurePathObservation.None,
            right.ReturnVoid || right.ReturnValue ? right.ReturnObs : FailurePathObservation.None),
        left.ThrowRethrow || right.ThrowRethrow,
        left.ThrowReplacement || right.ThrowReplacement);

    public static FailurePathFlow Then(FailurePathFlow first, FailurePathFlow second) {
        var fallthrough = first.Fallthrough && second.Fallthrough;
        var fallthroughObs = first.Fallthrough
            ? FailurePathObservation.Or(first.FallthroughObs,
                second.Fallthrough ? second.FallthroughObs : FailurePathObservation.None)
            : FailurePathObservation.None;
        var returnVoid = first.ReturnVoid || (first.Fallthrough && second.ReturnVoid);
        var returnValue = first.ReturnValue || (first.Fallthrough && second.ReturnValue);
        var secondReturn = first.Fallthrough && (second.ReturnVoid || second.ReturnValue);
        var returnObs = FailurePathObservation.Or(
            first.ReturnVoid || first.ReturnValue ? first.ReturnObs : FailurePathObservation.None,
            secondReturn ? FailurePathObservation.Or(first.FallthroughObs, second.ReturnObs) : FailurePathObservation.None);
        return new FailurePathFlow(
            fallthrough,
            fallthroughObs,
            returnVoid,
            returnValue,
            returnObs,
            first.ThrowRethrow || (first.Fallthrough && second.ThrowRethrow),
            first.ThrowReplacement || (first.Fallthrough && second.ThrowReplacement));
    }
}
