using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>
/// Validates the parameter and argument modifiers the C# surface reads, and proves an
/// <c>out</c> parameter is definitely assigned on every normal exit (CS0177) and never
/// read before assignment (CS0269).
/// </summary>
internal sealed class ParameterModifierAnalyzer : INodeAnalyzer {
    public const string Id = "ParameterModifiers";
    public const string DiagnosticCode = "ParameterModifier";
    public const string OutAssignmentCode = "CS0177";
    public const string UnassignedReadCode = "CS0269";
    public const string AmbiguousCallCode = "CS0121";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        switch (node) {
            case MethodDefinitionNode method:
                ValidateParameterList(context, method.Parameters, "method", allowOut: true, allowParams: true);
                ValidateOutAssignments(context, method.Parameters, method.Body);
                break;
            case ConstructorDefinitionNode constructor:
                ValidateParameterList(context, constructor.Parameters, "constructor", allowOut: true, allowParams: true);
                ValidateOutAssignments(context, constructor.Parameters, constructor.Body);
                break;
            case Lambda lambda:
                ValidateParameterList(context, lambda.Parameters, "lambda", allowOut: false, allowParams: false);
                ValidateNoOutParameterCapture(context, lambda);
                break;
            case PropertyDefinitionNode property:
                ValidateParameterList(context, property.IndexParameters, "indexer", allowOut: false, allowParams: false);
                break;
            case TypeDefinitionNode type:
                ValidateParameterList(context, type.PrimaryConstructorParameters, "primary constructor", allowOut: true, allowParams: true);
                break;
            case Invoke invoke:
                ValidateArguments(context, invoke.Arguments);
                break;
            case New created:
                ValidateArguments(context, created.Arguments);
                break;
            case TargetTypedNew targetTypedNew:
                ValidateArguments(context, targetTypedNew.Arguments);
                break;
        }
        this.AnalyzeChildren(context, node);
    }

    private static void ValidateParameterList(
        AnalysisContext context, IReadOnlyList<Parameter>? parameters, string owner,
        bool allowOut, bool allowParams) {
        if (parameters is null)
            return;
        for (var i = 0; i < parameters.Count; i++) {
            var parameter = parameters[i];
            if (parameter.Modifier == ParameterModifier.Out && !allowOut)
                context.ReportError(parameter,
                    $"out parameters are not supported on a {owner}.", DiagnosticCode);
            if (parameter.Modifier == ParameterModifier.Params)
                ValidateParamsParameter(context, parameters, i, owner, allowParams);
            if (parameter.Modifier == ParameterModifier.Out && parameter.DefaultValue is not null)
                context.ReportError(parameter,
                    $"out parameter '{parameter.Name}' cannot have a default value.", DiagnosticCode);
            if (parameter.DefaultValue is not null && parameter.Modifier == ParameterModifier.Params)
                context.ReportError(parameter,
                    $"params parameter '{parameter.Name}' cannot have a default value.", DiagnosticCode);
        }
    }

    private static void ValidateParamsParameter(
        AnalysisContext context, IReadOnlyList<Parameter> parameters, int index, string owner, bool allowParams) {
        var parameter = parameters[index];
        if (!allowParams) {
            context.ReportError(parameter,
                $"params parameters are not supported on a {owner}.", DiagnosticCode);
            return;
        }
        if (index != parameters.Count - 1) {
            context.ReportError(parameter,
                $"params parameter '{parameter.Name}' must be the last parameter.", DiagnosticCode);
            return;
        }
        var type = parameter.TypeReference;
        if (type is not CollectionTypeReference { Kind: CollectionKind.Array } collection
            || collection.ElementType is CollectionTypeReference { Kind: CollectionKind.Array }) {
            context.ReportError(parameter,
                $"params parameter '{parameter.Name}' must be a single-dimensional array.", DiagnosticCode);
        }
    }

    private static void ValidateArguments(AnalysisContext context, IReadOnlyList<Node> arguments) {
        for (var i = 0; i < arguments.Count; i++) {
            var argument = arguments[i];
            if (argument is Variable { IsOut: true })
                continue;
            if (ContainsNestedOut(argument, out var outVariable)) {
                context.ReportError(argument,
                    $"out argument '{outVariable.Name}' must be a local variable or parameter; fields and array elements are not supported.",
                    DiagnosticCode);
            }
        }
    }

    /// <summary>An out-marked variable nested inside a member/index target rather than a direct argument.</summary>
    private static bool ContainsNestedOut(Node node, out Variable outVariable) {
        switch (node) {
            case Variable { IsOut: true } variable:
                outVariable = variable;
                return true;
            case Invoke or New or Lambda or MethodDefinitionNode or ConstructorDefinitionNode:
                outVariable = null!;
                return false;
            case Member member:
                return ContainsNestedOut(member.Value, out outVariable);
            case IndexAccess index:
                if (ContainsNestedOut(index.Value, out outVariable))
                    return true;
                foreach (var argument in index.Arguments)
                    if (ContainsNestedOut(argument, out outVariable))
                        return true;
                outVariable = null!;
                return false;
            default:
                outVariable = null!;
                return false;
        }
    }

    private static void ValidateNoOutParameterCapture(AnalysisContext context, Lambda lambda) {
        if (FindOutParameterUse(context, lambda, lambda.Body) is { } parameter)
            context.ReportError(lambda,
                $"Cannot use ref, out, or in parameter '{parameter.Name}' inside an anonymous method, lambda expression, query expression, or local function (CS1628).",
                "CS1628");
    }

    private static Parameter? FindOutParameterUse(AnalysisContext context, Lambda root, Node? node) {
        if (node is null || (node is Lambda nested && !ReferenceEquals(nested, root)))
            return null;
        if (node is Variable variable) {
            var parameter = context.GetMetadata<VariableAnalysisMetadata>(variable)
                ?.ParameterReferences.GetValueOrDefault(variable);
            if (parameter is not null && parameter.Modifier == ParameterModifier.Out)
                return parameter;
        }
        if (node is Parameter direct) {
            var declaration = context.GetMetadata<ParameterBindingMetadata>(direct)?.Declaration ?? direct;
            if (declaration.Modifier == ParameterModifier.Out)
                return declaration;
        }
        foreach (var child in node.Children) {
            if (FindOutParameterUse(context, root, child) is { } found)
                return found;
        }
        return null;
    }

    private static void ValidateOutAssignments(
        AnalysisContext context, IReadOnlyList<Parameter>? parameters, Node? body) {
        if (parameters is null || body is null)
            return;
        var outParameters = parameters.Where(parameter => parameter.Modifier == ParameterModifier.Out).ToArray();
        if (outParameters.Length == 0)
            return;
        var walker = new OutAssignmentWalker(context, outParameters);
        var flow = walker.Visit(body, new HashSet<Parameter>(ReferenceEqualityComparer.Instance));
        var exits = new List<HashSet<Parameter>>();
        if (flow.Normal is not null)
            exits.Add(flow.Normal);
        exits.AddRange(flow.Returns);
        foreach (var (_, state) in flow.Gotos)
            exits.Add(state);
        foreach (var parameter in outParameters) {
            if (exits.Any(exit => !exit.Contains(parameter)))
                context.ReportError(parameter,
                    $"The out parameter '{parameter.Name}' must be assigned to before control leaves the current method.",
                    OutAssignmentCode);
        }
    }

    /// <summary>Definite-assignment flow for <c>out</c> parameters over the structured AST.
    /// States are sets of definitely-assigned out parameters; <c>null</c> means no path.</summary>
    internal sealed class OutAssignmentWalker(AnalysisContext context, Parameter[] outParameters) {
        private readonly HashSet<Node> _reportedReads = new(ReferenceEqualityComparer.Instance);

        internal sealed class Flow {
            public HashSet<Parameter>? Normal;
            public List<HashSet<Parameter>> Returns { get; } = [];
            public List<(string? Label, HashSet<Parameter> State)> Breaks { get; } = [];
            public List<(string? Label, HashSet<Parameter> State)> Continues { get; } = [];
            public List<(string Target, HashSet<Parameter> State)> Gotos { get; } = [];

            public void MergeNormal(HashSet<Parameter>? state) {
                if (state is null)
                    return;
                Normal = Normal is null ? Copy(state) : Intersect(Normal, state);
            }

            public void AbsorbNonNormal(Flow other, bool includeBreaks = true, bool includeContinues = true) {
                foreach (var state in other.Returns)
                    Returns.Add(Copy(state));
                if (includeBreaks)
                    foreach (var (label, state) in other.Breaks)
                        Breaks.Add((label, Copy(state)));
                if (includeContinues)
                    foreach (var (label, state) in other.Continues)
                        Continues.Add((label, Copy(state)));
                foreach (var (target, state) in other.Gotos)
                    Gotos.Add((target, Copy(state)));
            }
        }

        private static HashSet<Parameter> Copy(HashSet<Parameter> state) =>
            new(state, ReferenceEqualityComparer.Instance);

        /// <summary>Combine alternate paths: an unreachable path contributes nothing; two
        /// reachable paths keep only what both definitely assign.</summary>
        private static HashSet<Parameter>? Intersect(HashSet<Parameter>? left, HashSet<Parameter>? right) {
            if (left is null)
                return right is null ? null : Copy(right);
            if (right is null)
                return Copy(left);
            var result = Copy(left);
            result.IntersectWith(right);
            return result;
        }

        private static HashSet<Parameter> Add(HashSet<Parameter> state, Parameter parameter) {
            var result = Copy(state);
            result.Add(parameter);
            return result;
        }

        private sealed class ExprFlow(HashSet<Parameter>? whenTrue, HashSet<Parameter>? whenFalse) {
            public HashSet<Parameter>? WhenTrue { get; } = whenTrue;
            public HashSet<Parameter>? WhenFalse { get; } = whenFalse;
            public HashSet<Parameter>? After => Intersect(WhenTrue, WhenFalse);
            public static ExprFlow Both(HashSet<Parameter>? state) =>
                new(state is null ? null : Copy(state), state is null ? null : Copy(state));
            public static ExprFlow Unreachable => new(null, null);
        }

        private static Flow ContinueWith(HashSet<Parameter>? state) =>
            new() { Normal = state is null ? null : Copy(state) };

        private static Flow ExpressionFlow(ExprFlow expression) =>
            new() { Normal = expression.After };

        internal Flow Visit(Node? node, HashSet<Parameter>? assigned) {
            if (node is null)
                return ContinueWith(assigned);
            switch (node) {
                case Block block:
                    return VisitBlock(block, assigned);
                case Return ret: {
                        var expression = VisitExpression(ret.Value, assigned);
                        var flow = new Flow();
                        if (expression.After is { } after)
                            flow.Returns.Add(after);
                        return flow;
                    }
                case ThrowStatement thrown:
                    _ = VisitExpression(thrown.Exception, assigned);
                    return new Flow();
                case Comment:
                    return ContinueWith(assigned);
                case Lambda or MethodDefinitionNode or ConstructorDefinitionNode:
                    return ContinueWith(assigned);
                case IfStatement ifStatement:
                    return VisitIf(ifStatement, assigned);
                case WhileLoop whileLoop:
                    return VisitWhile(whileLoop, assigned);
                case DoWhileLoop doWhile:
                    return VisitDoWhile(doWhile, assigned);
                case ForLoop forLoop:
                    return VisitFor(forLoop, assigned);
                case ForEachLoop forEach:
                    return VisitForEach(forEach, assigned);
                case SwitchStatement switchStatement:
                    return VisitSwitch(switchStatement, assigned);
                case TryCatchFinally tryStatement:
                    return VisitTry(tryStatement, assigned);
                case UsingStatement usingStatement: {
                        var resource = VisitExpression(usingStatement.Resource, assigned);
                        if (resource.After is not { } state)
                            return new Flow();
                        return Visit(usingStatement.Body, state);
                    }
                case LabelDeclaration label:
                    return Visit(label.Statement, assigned);
                case BreakStatement breakStatement: {
                        var flow = new Flow();
                        if (assigned is not null)
                            flow.Breaks.Add((breakStatement.Label, Copy(assigned)));
                        return flow;
                    }
                case ContinueStatement continueStatement: {
                        var flow = new Flow();
                        if (assigned is not null)
                            flow.Continues.Add((continueStatement.Label, Copy(assigned)));
                        return flow;
                    }
                case GotoStatement gotoStatement: {
                        var flow = new Flow();
                        if (assigned is not null)
                            flow.Gotos.Add((gotoStatement.Target, Copy(assigned)));
                        return flow;
                    }
                default:
                    return ExpressionFlow(VisitExpression(node, assigned));
            }
        }

        private Flow VisitBlock(Block block, HashSet<Parameter>? assigned) {
            var localLabels = new HashSet<string>(StringComparer.Ordinal);
            foreach (var statement in block.Nodes)
                if (statement is LabelDeclaration label)
                    localLabels.Add(label.Name);
            if (localLabels.Count == 0)
                return VisitBlockPass(block, assigned, new Dictionary<string, HashSet<Parameter>>(StringComparer.Ordinal));
            var persistentGotos = new Dictionary<string, HashSet<Parameter>>(StringComparer.Ordinal);
            Flow result = new();
            for (var iteration = 0; iteration < 256; iteration++) {
                var pass = VisitBlockPass(block, assigned, persistentGotos);
                result = pass;
                var changed = false;
                foreach (var (target, state) in pass.Gotos) {
                    if (!localLabels.Contains(target))
                        continue;
                    if (!persistentGotos.TryGetValue(target, out var existing)) {
                        persistentGotos[target] = Copy(state);
                        changed = true;
                    }
                    else {
                        var joined = Intersect(existing, state);
                        if (joined is not null && !existing.SetEquals(joined)) {
                            persistentGotos[target] = joined;
                            changed = true;
                        }
                    }
                }
                if (!changed)
                    break;
            }
            result.Gotos.RemoveAll(entry => localLabels.Contains(entry.Target));
            return result;
        }

        private Flow VisitBlockPass(
            Block block, HashSet<Parameter>? assigned, Dictionary<string, HashSet<Parameter>> persistentGotos) {
            var accumulated = new Flow();
            var current = assigned is null ? null : Copy(assigned);
            foreach (var statement in block.Nodes) {
                if (statement is LabelDeclaration label) {
                    var incoming = current;
                    foreach (var gotoState in accumulated.Gotos.Where(entry => entry.Target == label.Name))
                        incoming = Intersect(incoming, gotoState.State);
                    if (persistentGotos.TryGetValue(label.Name, out var backward))
                        incoming = Intersect(incoming, backward);
                    accumulated.Gotos.RemoveAll(entry => entry.Target == label.Name);
                    if (incoming is null)
                        continue;
                    var labeled = Visit(label.Statement, incoming);
                    accumulated.AbsorbNonNormal(labeled);
                    current = labeled.Normal;
                    continue;
                }
                if (current is null)
                    continue;
                var flow = Visit(statement, current);
                accumulated.AbsorbNonNormal(flow);
                current = flow.Normal;
            }
            accumulated.Normal = current;
            return accumulated;
        }

        private Flow VisitIf(IfStatement ifStatement, HashSet<Parameter>? assigned) {
            var condition = VisitExpression(ifStatement.Condition, assigned);
            var result = new Flow();
            HashSet<Parameter>? normal = null;
            if (condition.WhenTrue is { } trueState) {
                var thenFlow = Visit(ifStatement.ThenBranch, trueState);
                result.AbsorbNonNormal(thenFlow);
                normal = Intersect(normal, thenFlow.Normal);
            }
            if (ifStatement.ElseBranch is { } elseBranch) {
                if (condition.WhenFalse is { } falseState) {
                    var elseFlow = Visit(elseBranch, falseState);
                    result.AbsorbNonNormal(elseFlow);
                    normal = Intersect(normal, elseFlow.Normal);
                }
            }
            else {
                normal = Intersect(normal, condition.WhenFalse);
            }
            result.Normal = normal;
            return result;
        }

        private Flow VisitWhile(WhileLoop loop, HashSet<Parameter>? assigned) {
            var condition = VisitExpression(loop.Condition, assigned);
            var result = new Flow();
            HashSet<Parameter>? exit = condition.WhenFalse;
            if (condition.WhenTrue is { } trueState) {
                var body = Visit(loop.Body, trueState);
                result.AbsorbNonNormal(body, includeBreaks: false, includeContinues: false);
                foreach (var (label, state) in body.Breaks) {
                    if (label is null)
                        exit = Intersect(exit, state);
                    else
                        result.Breaks.Add((label, Copy(state)));
                }
                foreach (var (label, state) in body.Continues)
                    if (label is not null)
                        result.Continues.Add((label, Copy(state)));
                // A continue transfers to the next condition test; body assignments are not
                // guaranteed on the next test without re-evaluating the fixed point, so they
                // do not contribute to the exit states.
            }
            result.Normal = exit;
            return result;
        }

        private Flow VisitDoWhile(DoWhileLoop loop, HashSet<Parameter>? assigned) {
            var result = new Flow();
            HashSet<Parameter>? exit = null;
            if (assigned is not null) {
                var body = Visit(loop.Body, assigned);
                result.AbsorbNonNormal(body, includeBreaks: false, includeContinues: false);
                var toCondition = body.Normal;
                foreach (var (label, state) in body.Breaks) {
                    if (label is null)
                        exit = Intersect(exit, state);
                    else
                        result.Breaks.Add((label, Copy(state)));
                }
                foreach (var (label, state) in body.Continues) {
                    if (label is null)
                        toCondition = Intersect(toCondition, state);
                    else
                        result.Continues.Add((label, Copy(state)));
                }
                if (toCondition is not null) {
                    var condition = VisitExpression(loop.Condition, toCondition);
                    exit = Intersect(exit, condition.WhenFalse);
                }
            }
            result.Normal = exit;
            return result;
        }

        private Flow VisitFor(ForLoop loop, HashSet<Parameter>? assigned) {
            var result = new Flow();
            HashSet<Parameter>? entry = assigned;
            if (loop.Initializer is not null) {
                var init = VisitExpression(loop.Initializer, entry);
                entry = init.After;
            }
            if (entry is null)
                return result;
            ExprFlow condition = loop.Condition is null
                ? new ExprFlow(Copy(entry), null)
                : VisitExpression(loop.Condition, entry);
            HashSet<Parameter>? exit = condition.WhenFalse;
            if (condition.WhenTrue is { } trueState) {
                var body = Visit(loop.Body, trueState);
                result.AbsorbNonNormal(body, includeBreaks: false, includeContinues: false);
                var iterationEnd = body.Normal;
                foreach (var (label, state) in body.Continues) {
                    if (label is null)
                        iterationEnd = Intersect(iterationEnd, state);
                    else
                        result.Continues.Add((label, Copy(state)));
                }
                foreach (var (label, state) in body.Breaks) {
                    if (label is null)
                        exit = Intersect(exit, state);
                    else
                        result.Breaks.Add((label, Copy(state)));
                }
                if (loop.Increment is not null && iterationEnd is not null)
                    _ = VisitExpression(loop.Increment, iterationEnd);
            }
            result.Normal = exit;
            return result;
        }

        private Flow VisitForEach(ForEachLoop loop, HashSet<Parameter>? assigned) {
            var result = new Flow();
            var collection = VisitExpression(loop.Collection, assigned);
            if (collection.After is not { } state)
                return result;
            // The body may run zero times; its assignments are never definite after the loop.
            var body = Visit(loop.Body, state);
            result.AbsorbNonNormal(body, includeBreaks: false, includeContinues: false);
            foreach (var (label, breakState) in body.Breaks)
                if (label is not null)
                    result.Breaks.Add((label, Copy(breakState)));
            foreach (var (label, continueState) in body.Continues)
                if (label is not null)
                    result.Continues.Add((label, Copy(continueState)));
            result.Normal = state;
            return result;
        }

        private Flow VisitSwitch(SwitchStatement switchStatement, HashSet<Parameter>? assigned) {
            var value = VisitExpression(switchStatement.Value, assigned);
            if (value.After is not { } state)
                return new Flow();
            var result = new Flow();
            HashSet<Parameter>? exit = switchStatement.DefaultCase is null ? Copy(state) : null;
            void Branch(Node body) {
                var flow = Visit(body, state);
                result.AbsorbNonNormal(flow, includeBreaks: false);
                var branchExit = flow.Normal;
                foreach (var (label, breakState) in flow.Breaks) {
                    if (label is null)
                        branchExit = Intersect(branchExit, breakState);
                    else
                        result.Breaks.Add((label, Copy(breakState)));
                }
                exit = Intersect(exit, branchExit);
            }
            foreach (var switchCase in switchStatement.Cases)
                Branch(switchCase.Body);
            if (switchStatement.DefaultCase is not null)
                Branch(switchStatement.DefaultCase);
            result.Normal = exit;
            return result;
        }

        private Flow VisitTry(TryCatchFinally statement, HashSet<Parameter>? assigned) {
            var pre = new Flow();
            var tryFlow = Visit(statement.TryBlock, assigned);
            pre.AbsorbNonNormal(tryFlow);
            var normal = tryFlow.Normal;
            if (statement.CatchClauses is { } clauses) {
                foreach (var clause in clauses) {
                    var catchInput = assigned;
                    if (clause.Filter is not null) {
                        var filterFlow = VisitExpression(clause.Filter, assigned);
                        if (filterFlow.After is not { } filtered)
                            continue;
                        catchInput = filtered;
                    }
                    var catchFlow = Visit(clause.Body, catchInput);
                    pre.AbsorbNonNormal(catchFlow);
                    normal = Intersect(normal, catchFlow.Normal);
                }
            }
            pre.Normal = normal;
            if (statement.FinallyBlock is null)
                return pre;
            return ApplyFinally(statement.FinallyBlock, pre);
        }

        private Flow ApplyFinally(Node finallyBlock, Flow pre) {
            var post = new Flow();
            if (pre.Normal is { } normal)
                post.Normal = Visit(finallyBlock, normal).Normal;
            void TransformList(List<HashSet<Parameter>> states, List<HashSet<Parameter>> target) {
                foreach (var state in states) {
                    var finallyFlow = Visit(finallyBlock, state);
                    if (finallyFlow.Normal is { } result)
                        target.Add(result);
                    post.AbsorbNonNormal(finallyFlow);
                }
            }
            void TransformLabeled(List<(string? Label, HashSet<Parameter> State)> states,
                List<(string? Label, HashSet<Parameter> State)> target) {
                foreach (var (label, state) in states) {
                    var finallyFlow = Visit(finallyBlock, state);
                    if (finallyFlow.Normal is { } result)
                        target.Add((label, result));
                    post.AbsorbNonNormal(finallyFlow);
                }
            }
            void TransformGotos(List<(string Target, HashSet<Parameter> State)> states,
                List<(string Target, HashSet<Parameter> State)> target) {
                foreach (var (gotoTarget, state) in states) {
                    var finallyFlow = Visit(finallyBlock, state);
                    if (finallyFlow.Normal is { } result)
                        target.Add((gotoTarget, result));
                    post.AbsorbNonNormal(finallyFlow);
                }
            }
            TransformList(pre.Returns, post.Returns);
            TransformLabeled(pre.Breaks, post.Breaks);
            TransformLabeled(pre.Continues, post.Continues);
            TransformGotos(pre.Gotos, post.Gotos);
            return post;
        }

        private ExprFlow VisitExpression(Node? node, HashSet<Parameter>? assigned) {
            if (assigned is null)
                return ExprFlow.Unreachable;
            if (node is null)
                return ExprFlow.Both(assigned);
            switch (node) {
                case ThrowExpression thrown:
                    _ = VisitExpression(thrown.Value, assigned);
                    return ExprFlow.Unreachable;
                case Constant { Value: true }:
                    return new ExprFlow(Copy(assigned), null);
                case Constant { Value: false }:
                    return new ExprFlow(null, Copy(assigned));
                case Not not: {
                        var inner = VisitExpression(not.Value, assigned);
                        return new ExprFlow(inner.WhenFalse, inner.WhenTrue);
                    }
                case And and: {
                        var left = VisitExpression(and.LeftHandValue, assigned);
                        var right = left.WhenTrue is { } trueState
                            ? VisitExpression(and.RightHandValue, trueState)
                            : ExprFlow.Unreachable;
                        var falseState = Intersect(left.WhenFalse, right.WhenFalse);
                        return new ExprFlow(right.WhenTrue, falseState);
                    }
                case Or or: {
                        var left = VisitExpression(or.LeftHandValue, assigned);
                        var right = left.WhenFalse is { } falseState
                            ? VisitExpression(or.RightHandValue, falseState)
                            : ExprFlow.Unreachable;
                        var trueState = Intersect(left.WhenTrue, right.WhenTrue);
                        return new ExprFlow(trueState, right.WhenFalse);
                    }
                case Conditional conditional: {
                        var condition = VisitExpression(conditional.Condition, assigned);
                        var whenTrue = condition.WhenTrue is { } trueState
                            ? VisitExpression(conditional.IfTrue, trueState)
                            : ExprFlow.Unreachable;
                        var whenFalse = condition.WhenFalse is { } falseState
                            ? VisitExpression(conditional.IfFalse, falseState)
                            : ExprFlow.Unreachable;
                        var after = Intersect(whenTrue.After, whenFalse.After);
                        return ExprFlow.Both(after);
                    }
                case Coalesce coalesce: {
                        var left = VisitExpression(coalesce.LeftHandValue, assigned);
                        if (left.After is not { } leftState)
                            return ExprFlow.Unreachable;
                        var right = VisitExpression(coalesce.RightHandValue, leftState);
                        return ExprFlow.Both(Intersect(leftState, right.After));
                    }
                case Assignment assignment:
                    return VisitAssignment(assignment, assigned);
                case Invoke invoke:
                    return VisitInvoke(invoke, assigned);
                case New created:
                    return VisitNew(created, assigned);
                case TargetTypedNew targetTypedNew:
                    return VisitTargetTypedNew(targetTypedNew, assigned);
                case Variable variable:
                    CheckRead(variable, assigned);
                    return ExprFlow.Both(assigned);
                case Parameter parameter:
                    CheckRead(parameter, assigned);
                    return ExprFlow.Both(assigned);
                case Lambda:
                    return ExprFlow.Both(assigned);
                case Member member: {
                        var receiver = VisitExpression(member.Value, assigned);
                        return ExprFlow.Both(receiver.After);
                    }
                case IndexAccess index: {
                        var current = assigned;
                        var receiver = VisitExpression(index.Value, current);
                        if (receiver.After is not { } afterReceiver)
                            return ExprFlow.Unreachable;
                        current = afterReceiver;
                        foreach (var argument in index.Arguments) {
                            var evaluated = VisitExpression(argument, current);
                            if (evaluated.After is not { } next)
                                return ExprFlow.Unreachable;
                            current = next;
                        }
                        return ExprFlow.Both(current);
                    }
                default: {
                        var current = assigned;
                        foreach (var child in node.Children) {
                            if (child is null)
                                continue;
                            var evaluated = VisitExpression(child, current);
                            if (evaluated.After is not { } next)
                                return ExprFlow.Unreachable;
                            current = next;
                        }
                        return ExprFlow.Both(current);
                    }
            }
        }

        private ExprFlow VisitAssignment(Assignment assignment, HashSet<Parameter> assigned) {
            var value = VisitExpression(assignment.Value, assigned);
            if (value.After is not { } state)
                return ExprFlow.Unreachable;
            if (ResolveOutParameter(assignment.Destination) is { } assignedParameter)
                state = Add(state, assignedParameter);
            else if (assignment.Destination is Member or IndexAccess) {
                var destination = VisitExpression(assignment.Destination, state);
                if (destination.After is not { } afterDestination)
                    return ExprFlow.Unreachable;
                state = afterDestination;
            }
            return ExprFlow.Both(state);
        }

        private ExprFlow VisitInvoke(Invoke invoke, HashSet<Parameter> assigned) {
            var current = VisitExpression(invoke.Delegate, assigned).After;
            if (current is null)
                return ExprFlow.Unreachable;
            var method = context.GetResolvedMember(invoke) as ITypeMethod;
            for (var i = 0; i < invoke.Arguments.Length; i++) {
                var argument = invoke.Arguments[i];
                if (argument is Variable { IsOut: true }) {
                    if (method is not null && MethodInvocationSemanticResolver.IsOutParameter(method, i)
                        && ResolveOutParameter(argument) is { } outParameter)
                        current = Add(current, outParameter);
                    continue;
                }
                if (VisitExpression(argument, current).After is not { } next)
                    return ExprFlow.Unreachable;
                current = next;
            }
            return ExprFlow.Both(current);
        }

        private ExprFlow VisitTargetTypedNew(TargetTypedNew created, HashSet<Parameter> assigned) =>
            VisitConstructorArguments(created, created.Arguments, assigned);

        private ExprFlow VisitNew(New created, HashSet<Parameter> assigned) =>
            VisitConstructorArguments(created, created.Arguments, assigned);

        private ExprFlow VisitConstructorArguments(Node created, IReadOnlyList<Node> arguments, HashSet<Parameter> assigned) {
            var current = assigned;
            var constructor = context.GetResolvedMember(created) as ITypeConstructor;
            for (var i = 0; i < arguments.Count; i++) {
                var argument = arguments[i];
                if (argument is Variable { IsOut: true }) {
                    if (constructor is not null && ConstructorIsOutParameter(constructor, i)
                        && ResolveOutParameter(argument) is { } outParameter)
                        current = Add(current, outParameter);
                    continue;
                }
                if (VisitExpression(argument, current).After is not { } next)
                    return ExprFlow.Unreachable;
                current = next;
            }
            return ExprFlow.Both(current);
        }

        private bool ConstructorIsOutParameter(ITypeConstructor constructor, int index) =>
            constructor is AstConstructorDefinition ast
            && ast.Definition.Parameters is { } syntaxParameters
            && index < syntaxParameters.Count
            && syntaxParameters[index].Modifier == ParameterModifier.Out;

        private void CheckRead(Node node, HashSet<Parameter> assigned) {
            if (ResolveOutParameter(node) is { } parameter
                && !assigned.Contains(parameter)
                && _reportedReads.Add(node)) {
                context.ReportError(node,
                    $"Use of unassigned out parameter '{parameter.Name}' (CS0269).", UnassignedReadCode);
            }
        }

        private Parameter? ResolveOutParameter(Node node) {
            Parameter? parameter = node switch {
                Parameter direct => context.GetMetadata<ParameterBindingMetadata>(direct)?.Declaration ?? direct,
                Variable variable => context.GetMetadata<VariableAnalysisMetadata>(variable)?.ParameterReferences.GetValueOrDefault(variable),
                _ => null,
            };
            return parameter is not null
                && parameter.Modifier == ParameterModifier.Out
                && outParameters.Any(candidate => ReferenceEquals(candidate, parameter))
                ? parameter
                : null;
        }
    }
}

internal static class ParameterModifierAnalyzerExtensions {
    extension(AnalyzerBuilder builder) {
        public AnalyzerBuilder UseParameterModifiers() {
            builder.AddAnalyzer(new ParameterModifierAnalyzer());
            return builder;
        }
    }
}
