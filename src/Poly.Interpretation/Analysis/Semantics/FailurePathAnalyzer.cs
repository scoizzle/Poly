using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.ConstantFolding;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>The shared failure-path analysis pass: walks the lowered tree once and records the local failure
/// paths the language's <see cref="IFailurePathRules"/> supports.</summary>
internal sealed partial class FailurePathAnalyzer : INodeAnalyzer {
    public const string Id = "FailurePath";
    private const string SwallowedFailureCode = "FLP0001";
    private const string SwallowedFailureMessage =
        "Failure handler completes normally without rethrowing, so the exception is swallowed; handle the failure, rethrow the exception, or remove the handler.";
    private const string TransactionInHandlerCode = "FLP0005";
    private const string CommitInHandlerMessage =
        "Transaction control inside a failure handler commits partial work before the handler completes; move the commit outside the handler or let the failure roll back.";
    private const string RollbackInHandlerMessage =
        "Transaction control inside a failure handler rolls back inside the handler; move transaction control outside the handler.";
    private const string RollbackToSavepointInHandlerMessage =
        "Transaction control inside a failure handler rolls back to a savepoint inside the handler; move transaction control outside the handler.";
    private const string SavepointInHandlerMessage =
        "Transaction control inside a failure handler creates a savepoint inside the handler; move transaction control outside the handler.";

    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(node);
        var rules = context.TypeSystem.Rule<IFailurePathRules>();
        var candidates = new List<FailurePathMetadata>();
        var boundaryCandidates = new List<BoundaryCandidateMetadata>();
        var walk = new FailurePathWalk { Rules = rules, Candidates = candidates, BoundaryCandidates = boundaryCandidates };
        Visit(context, node, walk, rules, candidates);
        var effects = new List<FailureCallableEffect>();
        if (rules is not null) {
            foreach (var (declaration, callable) in walk.Declarations)
                effects.Add(DescribeCallable(context, declaration, callable, rules, walk));
        }
        var resolution = FailurePathSummarizer.Resolve(
            [new FailurePathCatalogMetadata(candidates, effects, walk.HelperCalls)]);
        foreach (var finding in resolution.Findings) {
            if (context.GetMetadata<FailurePathMetadata>(finding.Node) is not { } existing)
                context.SetMetadata(finding.Node, finding);
            else if (existing.Clearance != FailurePathClearance.None && finding.Clearance == FailurePathClearance.None)
                context.SetMetadata(finding.Node, finding);
            if (walk.ReportedDiagnostics.Add((finding.Node.Id, finding.Code))) {
                var severity = finding.Severity switch {
                    FailurePathSeverity.Information => DiagnosticSeverity.Information,
                    FailurePathSeverity.Warning => DiagnosticSeverity.Warning,
                    FailurePathSeverity.Hint => DiagnosticSeverity.Hint,
                    _ => throw new InvalidOperationException("A failure-path severity is not mapped."),
                };
                context.ReportDiagnostic(finding.Node, severity, finding.Message, finding.Code);
            }
        }
        context.SetModuleMetadata(new FailurePathCatalogMetadata(
            candidates, effects, walk.HelperCalls, resolution.Findings));
        context.SetModuleMetadata(new BoundaryCandidateCatalogMetadata(boundaryCandidates));
        var unknownSites = walk.NullabilityCoverage
            .GroupBy(static site => (site.Node.Id, site.Construct, site.Code))
            .Select(static group => group.First())
            .ToList();
        if (unknownSites.Count > 0)
            context.SetModuleMetadata(new NullabilityCoverageMetadata(unknownSites));
    }

    partial void OnThrowStatement(AnalysisContext context, ThrowStatement node, FailurePathWalk walk);
    partial void OnThrowExpression(AnalysisContext context, ThrowExpression node, FailurePathWalk walk);
    partial void OnAsyncNode(AnalysisContext context, Node node, FailurePathWalk walk);
    partial void OnTransactionCall(AnalysisContext context, Invoke invoke, FailurePathWalk walk);
    partial void OnBoundaryNode(AnalysisContext context, Node node, FailurePathWalk walk);

    private void Visit(
        AnalysisContext context, Node node, FailurePathWalk walk, IFailurePathRules? rules,
        List<FailurePathMetadata> candidates) {
        ArgumentNullException.ThrowIfNull(node);
        ExecutionStack.Ensure();
        var savedCallable = walk.CurrentCallable;
        var savedCallableId = walk.CurrentCallableId;
        var savedMember = walk.Member;
        FailurePathCatchScope[]? savedScopes = null;
        FailurePathCatchFrame[]? savedEnclosingCatches = null;
        if (node is MethodDefinitionNode or ConstructorDefinitionNode or Lambda) {
            // A nested callable has its own handler scopes: a lambda or local function is not protected by the
            // catch blocks that lexically surround its declaration, and a method is a fresh callable context.
            savedScopes = walk.SaveScopes();
            savedEnclosingCatches = walk.SaveEnclosingCatches();
            walk.ClearCatchStacks();
            walk.CurrentCallable = node;
            if (node is MethodDefinitionNode or ConstructorDefinitionNode) {
                var resolved = context.GetResolvedMember(node)
                    ?? context.GetResolvedMember(context.GetEffectiveNode(node));
                walk.CurrentCallableId = rules is null || resolved is null ? null : rules.CallableOf(resolved);
                if (walk.CurrentCallableId is { } callable
                    && !walk.Declarations.Any(entry => ReferenceEquals(entry.Declaration, node)))
                    walk.Declarations.Add((node, callable));
            }
            walk.Member = node switch {
                MethodDefinitionNode method => method.Name,
                _ => savedMember,
            };
        }
        var pushedScope = false;
        switch (node) {
            case MethodDefinitionNode method:
                walk.PushShadowScope((method.Parameters ?? []).Select(static parameter => parameter.Name));
                pushedScope = true;
                break;
            case Lambda lambda: {
                    var names = new HashSet<string>(lambda.Parameters.Select(static parameter => parameter.Name), StringComparer.Ordinal);
                    if (lambda.Body is not Block)
                        CollectDeclarationNames(lambda.Body, names);
                    walk.PushShadowScope(names);
                    pushedScope = true;
                    break;
                }
            case Block block:
                walk.PushShadowScope(BlockShadowNames(block));
                pushedScope = true;
                break;
            case ForEachLoop loop:
                walk.PushShadowScope([loop.LoopVariable.Name]);
                pushedScope = true;
                break;
            case ForLoop loop:
                walk.PushShadowScope((loop.DeclaredVariables ?? []).Select(static variable => variable.Name));
                pushedScope = true;
                break;
            case UsingStatement { Resource: Block resource }:
                walk.PushShadowScope(BlockShadowNames(resource));
                pushedScope = true;
                break;
            default:
                break;
        }
        walk.Ancestors.Push(node);
        OnBoundaryNode(context, node, walk);
        OnAsyncNode(context, node, walk);
        if (rules is not null)
            AnalyzeNullTrapNode(context, node, walk, rules);
        switch (node) {
            case Invoke or New or TargetTypedNew:
                walk.VisitedCalls.Add(node.Id);
                break;
            default:
                break;
        }
        switch (node) {
            case TryCatchFinally tryCatch: {
                    var clauseInfo = new List<(CatchClause Clause, ITypeDefinition? ExceptionType, bool HasFilter, bool Analyzable, FailureHandler? Handler, FailurePathFlow Flow)>();
                    foreach (var clause in tryCatch.CatchClauses ?? []) {
                        var exceptionType = clause.ExceptionType is { } exceptionNode
                            ? ResolvedType(context, exceptionNode)
                            : null;
                        var hasFilter = clause.Filter is not null;
                        var analyzable = rules is null || IsHandlerAnalyzable(clause, rules, exceptionType);
                        FailureHandler? handler = null;
                        FailurePathFlow? flow = null;
                        if (rules is not null) {
                            flow = Evaluate(context, clause.Body, rules);
                            if (analyzable)
                                handler = DescribeHandler(context, clause, rules, exceptionType, hasFilter, flow.Value);
                        }
                        clauseInfo.Add((clause, exceptionType, hasFilter, analyzable, handler, flow ?? FailurePathFlow.None));
                    }
                    if (rules is not null)
                        walk.PushEnclosingCatch(BoundaryCatchFrameOf(clauseInfo));
                    VisitChild(context, node, tryCatch.TryBlock, walk, rules, candidates,
                        FailurePathExpressionPosition.None);
                    if (rules is not null)
                        walk.PopEnclosingCatch();
                    foreach (var (clause, exceptionType, hasFilter, analyzable, handler, flow) in clauseInfo) {
                        if (rules is not null && analyzable && rules.Supports(FailurePathKind.SwallowedFailure))
                            AnalyzeCatchClause(context, clause, rules, handler!, flow, walk, tryCatch);
                        if (clause.ExceptionType is { } typeNode)
                            VisitChild(context, node, typeNode, walk, rules, candidates, FailurePathExpressionPosition.None);
                        if (clause.Filter is { } filter)
                            VisitChild(context, node, filter, walk, rules, candidates, FailurePathExpressionPosition.None);
                        foreach (var other in clause.AlsoCatches ?? [])
                            VisitChild(context, node, other, walk, rules, candidates, FailurePathExpressionPosition.None);
                        var catchScope = new FailurePathCatchScope(clause, exceptionType, handler, flow);
                        walk.PushScope(catchScope);
                        walk.PushCatchBinding(catchScope);
                        VisitChild(context, node, clause.Body, walk, rules, candidates, FailurePathExpressionPosition.None);
                        walk.PopShadowScope();
                        walk.PopScope();
                    }
                    if (tryCatch.FinallyBlock is { } finallyBlock)
                        VisitChild(context, node, finallyBlock, walk, rules, candidates, FailurePathExpressionPosition.None);
                    break;
                }
            case ThrowStatement throwStatement:
                OnThrowStatement(context, throwStatement, walk);
                VisitChildren(context, node, walk, rules, candidates);
                break;
            case ThrowExpression throwExpression:
                OnThrowExpression(context, throwExpression, walk);
                VisitChildren(context, node, walk, rules, candidates);
                break;
            case Invoke invoke:
                OnTransactionCall(context, invoke, walk);
                RecordHelperCall(context, invoke, walk, rules);
                VisitChildren(context, node, walk, rules, candidates);
                break;
            default:
                VisitChildren(context, node, walk, rules, candidates);
                break;
        }
        if (pushedScope)
            walk.PopShadowScope();
        walk.Ancestors.Pop();
        walk.CurrentCallable = savedCallable;
        walk.CurrentCallableId = savedCallableId;
        walk.Member = savedMember;
        if (savedScopes is not null && savedEnclosingCatches is not null)
            walk.RestoreCatchStacks(savedScopes, savedEnclosingCatches);
    }

    private static FailurePathCatchFrame BoundaryCatchFrameOf(
        IReadOnlyList<(CatchClause Clause, ITypeDefinition? ExceptionType, bool HasFilter, bool Analyzable, FailureHandler? Handler, FailurePathFlow Flow)> clauses) =>
        new([.. clauses.Select(static clause => new FailurePathCatchClause(
            clause.Handler, clause.Flow, clause.Analyzable))]);

    private readonly record struct BoundaryCatchStep(
        bool Stops, bool HasContext, BoundaryCatchContext Context, FailureHandler? Handler);

    private static (BoundaryCatchContext Context, FailureHandler? Handler) ResolveEnclosingCatch(FailurePathWalk walk) {
        BoundaryCatchStep? fallback = null;
        foreach (var frame in walk.EnclosingCatchFrames) {
            var step = ResolveCatchFrame(frame);
            if (step.Stops) {
                // An inner specific handler may let the failure escape while an outer specific handler swallows a
                // different type: which one handles it is ambiguous without exception-type flow, so fail closed.
                if (fallback is not null && step.Context == BoundaryCatchContext.Swallows
                    && step.Handler?.CatchesAll != true)
                    return (BoundaryCatchContext.Unknown, null);
                return (step.Context, step.Handler);
            }
            if (step.HasContext && fallback is null)
                fallback = step;
        }
        return fallback is { } found ? (found.Context, found.Handler) : (BoundaryCatchContext.None, null);
    }

    private static BoundaryCatchStep ResolveCatchFrame(FailurePathCatchFrame frame) {
        if (frame.Clauses.Count == 0)
            return new BoundaryCatchStep(false, false, BoundaryCatchContext.None, null);
        // A handler the shared pass could not analyze may catch any part of the failure: fail closed here.
        if (frame.Clauses.Any(static clause => clause.Handler is null || !clause.Analyzable))
            return new BoundaryCatchStep(true, true, BoundaryCatchContext.Unknown, null);
        var catchAll = frame.Clauses.Where(static clause => clause.Handler is { CatchesAll: true }).ToList();
        if (catchAll.Count > 1)
            return new BoundaryCatchStep(true, true, BoundaryCatchContext.Unknown, null);
        if (catchAll.Count == 1) {
            var handler = catchAll[0].Handler!;
            var context = ContextOf(handler);
            return context switch {
                BoundaryCatchContext.Swallows or BoundaryCatchContext.Unknown =>
                    new BoundaryCatchStep(true, true, context, handler),
                _ => new BoundaryCatchStep(false, true, context, handler),
            };
        }
        (BoundaryCatchContext Context, FailureHandler Handler)? swallow = null;
        (BoundaryCatchContext Context, FailureHandler Handler)? escape = null;
        foreach (var clause in frame.Clauses) {
            var handler = clause.Handler!;
            var context = ContextOf(handler);
            if (context == BoundaryCatchContext.Unknown)
                return new BoundaryCatchStep(true, true, context, handler);
            if (context == BoundaryCatchContext.Swallows)
                swallow ??= (context, handler);
            else
                escape ??= (context, handler);
        }
        if (swallow is { } swallowed) {
            if (escape is not null)
                return new BoundaryCatchStep(true, true, BoundaryCatchContext.Unknown, null);
            return new BoundaryCatchStep(true, true, swallowed.Context, swallowed.Handler);
        }
        if (escape is { } escaped)
            return new BoundaryCatchStep(false, true, escaped.Context, escaped.Handler);
        return new BoundaryCatchStep(false, false, BoundaryCatchContext.None, null);
    }

    private static BoundaryCatchContext ContextOf(FailureHandler handler) => handler.Outcome switch {
        FailureHandlerOutcome.ReturnsNormally or FailureHandlerOutcome.ReturnsValue => BoundaryCatchContext.Swallows,
        FailureHandlerOutcome.ReRaises => BoundaryCatchContext.Rethrows,
        FailureHandlerOutcome.ThrowsReplacement => BoundaryCatchContext.ThrowsReplacement,
        _ => BoundaryCatchContext.Unknown,
    };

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

    private static FailurePathExpressionPosition PositionOf(Node parent, Node child) {
        if (parent is Block block)
            return block.Variables.Any(variable => ReferenceEquals(variable, child))
                ? FailurePathExpressionPosition.None
                : FailurePathExpressionPosition.Statement;
        if (parent is Assignment { Destination: Variable { Name: "_" } } assignment
            && ReferenceEquals(assignment.Value, child))
            return FailurePathExpressionPosition.Discard;
        return IsStatementPosition(parent, child)
            ? FailurePathExpressionPosition.Statement
            : FailurePathExpressionPosition.None;
    }

    private static bool IsStatementPosition(Node parent, Node child) => parent switch {
        IfStatement conditional => ReferenceEquals(conditional.ThenBranch, child)
            || ReferenceEquals(conditional.ElseBranch, child),
        WhileLoop loop => ReferenceEquals(loop.Body, child),
        DoWhileLoop loop => ReferenceEquals(loop.Body, child),
        ForLoop loop => ReferenceEquals(loop.Body, child)
            || ReferenceEquals(loop.Initializer, child)
            || ReferenceEquals(loop.Increment, child),
        ForEachLoop loop => ReferenceEquals(loop.Body, child),
        UsingStatement usingStatement => ReferenceEquals(usingStatement.Body, child),
        LabelDeclaration labeled => ReferenceEquals(labeled.Statement, child),
        SwitchStatement switchStatement => IsSwitchStatementBody(switchStatement, child),
        _ => false,
    };

    private static bool IsSwitchStatementBody(SwitchStatement switchStatement, Node child) {
        if (ReferenceEquals(switchStatement.Value, child))
            return false;
        if (ReferenceEquals(switchStatement.DefaultCase, child))
            return true;
        return switchStatement.Cases.Any(item => ReferenceEquals(item.Body, child));
    }

    private static IEnumerable<string> BlockShadowNames(Block block) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variable in block.Variables) {
            if (variable is Variable named)
                names.Add(named.Name);
            else if (variable is Parameter parameter)
                names.Add(parameter.Name);
        }
        foreach (var node in block.Nodes)
            CollectDeclarationNames(node, names);
        return names;
    }

    private static void CollectDeclarationNames(Node node, HashSet<string> names) {
        switch (node) {
            case Block or Lambda:
                return;
            case Variable { OutVar: true } variable:
                names.Add(variable.Name);
                break;
            case TypePattern { VariableName: { Length: > 0 } name }:
                names.Add(name);
                break;
            case VarPattern variablePattern:
                names.Add(variablePattern.VariableName);
                break;
            case PropertyPattern { VariableName: { Length: > 0 } name }:
                names.Add(name);
                break;
            case SlicePattern { VariableName: { Length: > 0 } name }:
                names.Add(name);
                break;
            case TypeIs { VariableName: { Length: > 0 } name }:
                names.Add(name);
                break;
        }
        foreach (var child in node.Children)
            CollectDeclarationNames(child, names);
    }

    private static ITypeDefinition? ResolvedType(AnalysisContext context, Node node) =>
        context.GetResolvedType(node) ?? context.GetResolvedType(context.GetEffectiveNode(node));

    private static bool IsHandlerAnalyzable(CatchClause clause, IFailurePathRules rules, ITypeDefinition? resolvedType) =>
        clause.ExceptionType is null
        || resolvedType is null
        || !string.IsNullOrWhiteSpace(rules.ExceptionName(resolvedType));

    private static FailurePathSeverity HandlerSeverity(IFailurePathRules rules, FailureHandler handler) =>
        rules.Language == "plsql"
            ? (handler.CatchesAll ? FailurePathSeverity.Warning : FailurePathSeverity.Hint)
            : (handler.Outcome == FailureHandlerOutcome.ReturnsValue
                ? FailurePathSeverity.Hint
                : (handler.CatchesAll || handler.BodyEmpty ? FailurePathSeverity.Warning : FailurePathSeverity.Hint));

    private static FailureHandler DescribeHandler(
        AnalysisContext context, CatchClause clause, IFailurePathRules rules, ITypeDefinition? resolvedType,
        bool hasFilter, FailurePathFlow flow) =>
        DescribeHandler(context, clause, rules, resolvedType, hasFilter, IsEmptyBody(clause.Body), OutcomeOf(flow));

    internal static FailureHandler DescribeHandler(
        AnalysisContext context, CatchClause clause, IFailurePathRules rules, ITypeDefinition? resolvedType,
        bool hasFilter, bool bodyEmpty, FailureHandlerOutcome outcome) {
        // A bare catch catches everything (unless filtered). A typed catch only catches everything when the
        // resolved type is Exception; an unresolved type is still a specific, named handler, not a catch-all.
        var catchesAll = !hasFilter && (clause.ExceptionType is null
            || (resolvedType is not null && rules.IsCatchAll(resolvedType, false)));
        var names = new List<string>();
        if (clause.ExceptionType is { } exceptionNode)
            AddExceptionName(names, rules, resolvedType, exceptionNode, context);
        foreach (var other in clause.AlsoCatches ?? [])
            AddExceptionName(names, rules, ResolvedType(context, other), other, context);
        return new FailureHandler(names, catchesAll, hasFilter, bodyEmpty, outcome);
    }

    private static FailureHandlerOutcome OutcomeOf(FailurePathFlow flow) {
        if (flow.ReturnValue)
            return FailureHandlerOutcome.ReturnsValue;
        if (flow.ReturnVoid || flow.Fallthrough || flow.Break || flow.Continue)
            return FailureHandlerOutcome.ReturnsNormally;
        if (flow.ThrowRethrow && !flow.ThrowReplacement)
            return FailureHandlerOutcome.ReRaises;
        if (flow.ThrowReplacement && !flow.ThrowRethrow)
            return FailureHandlerOutcome.ThrowsReplacement;
        return FailureHandlerOutcome.Unknown;
    }

    private static void AnalyzeCatchClause(
        AnalysisContext context, CatchClause clause, IFailurePathRules rules, FailureHandler handler,
        FailurePathFlow flow, FailurePathWalk walk, TryCatchFinally tryCatch) {
        // In C#, a handler that only continues transfers control back to the loop rather than returning to the
        // caller. Other languages keep their existing continue classification.
        var canCompleteNormally = flow.Fallthrough || flow.ReturnVoid || flow.ReturnValue || flow.Break
            || (rules.Language != "csharp" && flow.Continue);
        if (!canCompleteNormally)
            return;
        if (rules.Language == "csharp" && HandlesCSharpFailure(context, clause))
            return;
        if (flow.Fallthrough && ContinuationAlwaysThrows(context, tryCatch, clause, flow, rules, walk))
            return;
        var observation = NormalObservation(flow);
        var site = rules.HandlerSite(handler.BodyEmpty, handler.CatchesAll, handler.HasFilter);
        var category = rules.Language switch {
            "csharp" => "csharp.swallowed-failure",
            "plsql" => "plsql.handler",
            var language => $"{language}.swallowed-failure",
        };
        var severity = HandlerSeverity(rules, handler);
        var cleared = observation.Clears;
        var clearance = cleared
            ? (observation.UnknownCallee || observation.Opaque
                ? FailurePathClearance.UnknownCallee : FailurePathClearance.ProvenRaises)
            : FailurePathClearance.None;
        var propagation = cleared ? FailurePropagation.Unknown : FailurePropagation.Swallowed;
        var metadata = new FailurePathMetadata(
            clause.Body, FailurePathKind.SwallowedFailure, site, category, severity, SwallowedFailureCode,
            SwallowedFailureMessage, handler, propagation, new FailureCrossing(false), FailurePathTraits.None,
            clearance) {
            Caller = walk.CurrentCallableId,
            ClearingPaths = cleared ? observation.Paths : null,
        };
        if (!walk.TryAddCandidate(metadata))
            return;
        // A clause body belongs to one handler; keep the first clause's metadata when two clauses share a node.
        if (context.GetMetadata<FailurePathMetadata>(clause.Body) is null)
            context.SetMetadata(clause.Body, metadata);
        if (cleared)
            return;
        var diagnosticSeverity = severity switch {
            FailurePathSeverity.Information => DiagnosticSeverity.Information,
            FailurePathSeverity.Warning => DiagnosticSeverity.Warning,
            FailurePathSeverity.Hint => DiagnosticSeverity.Hint,
            _ => throw new InvalidOperationException("A failure-path severity is not mapped."),
        };
        if (walk.ReportedDiagnostics.Add((clause.Body.Id, metadata.Code)))
            context.ReportDiagnostic(clause.Body, diagnosticSeverity, metadata.Message, metadata.Code);
    }

    private static bool ContinuationAlwaysThrows(
        AnalysisContext context, TryCatchFinally tryCatch, CatchClause clause, FailurePathFlow handlerFlow,
        IFailurePathRules rules, FailurePathWalk walk) {
        var ranges = ContinuationRanges(context, clause, tryCatch, rules, walk);
        var continuation = ContinuationAfter(context, tryCatch, rules, walk, ranges);
        continuation = TreatProvenRaisesAsThrow(continuation);
        if (continuation.Fallthrough || continuation.ReturnVoid || continuation.ReturnValue
            || continuation.Break || continuation.Continue
            || !(continuation.ThrowRethrow || continuation.ThrowReplacement))
            return false;
        var joined = FailurePathFlow.Then(handlerFlow, continuation);
        return !joined.Fallthrough && !joined.ReturnVoid && !joined.ReturnValue
            && !joined.Break && !joined.Continue
            && (joined.ThrowRethrow || joined.ThrowReplacement);
    }

    private static RangeEnvironment? ContinuationRanges(
        AnalysisContext context, CatchClause clause, TryCatchFinally tryCatch,
        IFailurePathRules rules, FailurePathWalk walk) {
        if (context.TypeSystem.Rule<ITypeShapeRules>() is null)
            return null;
        var ranges = new RangeEnvironment();
        var chain = walk.Ancestors.Reverse().ToArray();
        var index = Array.FindIndex(chain, node => ReferenceEquals(node, tryCatch));
        if (index > 0 && chain[index - 1] is Block parent) {
            var tryIndex = parent.Nodes.ToList().FindIndex(node => ReferenceEquals(node, tryCatch));
            if (tryIndex >= 0) {
                for (var i = 0; i < tryIndex; i++)
                    _ = Evaluate(context, parent.Nodes[i], rules, ranges);
            }
        }
        // The try may have written locals before throwing (or not thrown at all); the handler and the
        // continuation see an unknown value for each such write until the handler assigns one.
        ForgetWritten(context, tryCatch.TryBlock, ranges);
        _ = Evaluate(context, clause.Body, rules, ranges);
        ForgetWritten(context, tryCatch.FinallyBlock, ranges);
        return ranges;
    }

    private static FailurePathFlow TreatProvenRaisesAsThrow(FailurePathFlow flow) {
        static bool IsProvenRaises(FailurePathObservation observation) =>
            observation is { Clears: true, AlwaysRaises: true };
        var fallthrough = flow.Fallthrough && !IsProvenRaises(flow.FallthroughObs);
        var returnVoid = flow.ReturnVoid && !IsProvenRaises(flow.ReturnObs);
        var returnValue = flow.ReturnValue && !IsProvenRaises(flow.ReturnObs);
        var breaks = flow.Break && !IsProvenRaises(flow.BreakObs);
        var continues = flow.Continue && !IsProvenRaises(flow.ContinueObs);
        var replaced = flow.ThrowReplacement
            || (flow.Fallthrough && fallthrough == false)
            || ((flow.ReturnVoid || flow.ReturnValue) && returnVoid == false && returnValue == false)
            || (flow.Break && !breaks)
            || (flow.Continue && !continues);
        if (!replaced)
            return flow;
        return new FailurePathFlow(
            fallthrough, fallthrough ? flow.FallthroughObs : FailurePathObservation.None,
            returnVoid, returnValue, returnVoid || returnValue ? flow.ReturnObs : FailurePathObservation.None,
            flow.ThrowRethrow, true,
            breaks, breaks ? flow.BreakObs : FailurePathObservation.None,
            continues, continues ? flow.ContinueObs : FailurePathObservation.None);
    }

    private static void ForgetWritten(AnalysisContext context, Node? node, RangeEnvironment? ranges) {
        if (ranges is null || node is null)
            return;
        foreach (var name in ConversionMetadataAnalyzer.CollectWrittenNames(context, node))
            ranges.Forget(name);
    }

    private static void ForgetWrittenVariables(AnalysisContext context, Node node, RangeEnvironment? ranges) {
        if (ranges is null)
            return;
        var names = new HashSet<string>(StringComparer.Ordinal);
        CollectVariableNames(node, names);
        foreach (var name in names)
            ranges.Forget(name);
    }

    private static void CollectVariableNames(Node node, HashSet<string> names) {
        if (node is Variable variable)
            names.Add(variable.Name);
        foreach (var child in node.Children)
            CollectVariableNames(child, names);
    }

    private static FailurePathFlow ContinuationAfter(
        AnalysisContext context, TryCatchFinally tryCatch, IFailurePathRules rules, FailurePathWalk walk,
        RangeEnvironment? ranges = null) {
        var chain = walk.Ancestors.Reverse().ToArray();
        if (chain.Length == 0 || !ReferenceEquals(chain[^1], tryCatch))
            return FailurePathFlow.Normal;
        var after = FailurePathFlow.Normal;
        for (var i = chain.Length - 1; i > 0; i--) {
            var parent = chain[i - 1];
            var child = chain[i];
            // A nested callable owns its own completion: its statements after a catch never continue into the
            // enclosing callable's following statements.
            if (parent is MethodDefinitionNode or ConstructorDefinitionNode or Lambda)
                return after;
            // Normal completion inside a loop body returns to the loop instead of falling through to the code
            // after the loop, so an enclosing throw cannot be assumed for a swallowed failure in an iteration.
            if (parent is WhileLoop or DoWhileLoop or ForLoop or ForEachLoop)
                return UncertainControlBoundary(after);
            if (TailWithinParent(context, parent, child, rules, ranges) is not { } tail)
                return UncertainControlBoundary(after);
            after = FailurePathFlow.Then(after, tail);
        }
        return after;
    }

    private static FailurePathFlow UncertainControlBoundary(FailurePathFlow after) =>
        !after.Fallthrough && !after.ReturnVoid && !after.ReturnValue
        && !after.Break && !after.Continue && (after.ThrowRethrow || after.ThrowReplacement)
            ? after
            : FailurePathFlow.Normal;

    private static FailurePathFlow? TailWithinParent(
        AnalysisContext context, Node parent, Node child, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        switch (parent) {
            case Block block: {
                    for (var i = 0; i < block.Nodes.Count; i++) {
                        if (!ReferenceEquals(block.Nodes[i], child))
                            continue;
                        return i + 1 < block.Nodes.Count
                            ? EvaluateSequence(context, block.Nodes.Skip(i + 1), rules, ranges)
                            : FailurePathFlow.Normal;
                    }
                    return block.Variables.Any(variable => ReferenceEquals(variable, child))
                        ? EvaluateSequence(context, block.Nodes, rules, ranges)
                        : FailurePathFlow.Normal;
                }
            case UsingStatement usingStatement:
                return ReferenceEquals(usingStatement.Resource, child)
                    ? Evaluate(context, usingStatement.Body, rules, ranges)
                    : FailurePathFlow.Normal;
            case TryCatchFinally tryCatch:
                return ReferenceEquals(tryCatch.FinallyBlock, child) || tryCatch.FinallyBlock is not { } finallyBlock
                    ? FailurePathFlow.Normal
                    : Evaluate(context, finallyBlock, rules, ranges);
            // A branch completing normally continues after the statement that owns it; the enclosing chain adds
            // the continuation after that statement.
            case IfStatement or SwitchStatement or LabelDeclaration:
                return FailurePathFlow.Normal;
            default:
                return null;
        }
    }

    /// <summary>
    /// A C# handler that passes the caught exception to a call, stores it, returns it, or rethrows it is handling the
    /// failure, not silently swallowing it. A conditional or read-only use (for example a message inside an
    /// <c>if (verbose)</c> log, or <c>e.Message</c> discarded into a local) does not handle every path. A conditional
    /// or switch expression handles the failure only when every arm uses the exception or a pattern variable bound
    /// from it; a use in its condition alone does not.
    /// </summary>
    private static bool HandlesCSharpFailure(AnalysisContext context, CatchClause clause) {
        if (clause.Body is not { } body || string.IsNullOrEmpty(clause.VariableName))
            return false;
        return Visit(body, conditional: false, argument: false, returned: false, assignedValue: false, underMember: false,
            allowMemberUse: false, new HashSet<string>(StringComparer.Ordinal) { clause.VariableName });

        bool Visit(
            Node node, bool conditional, bool argument, bool returned, bool assignedValue, bool underMember,
            bool allowMemberUse, HashSet<string> aliases) {
            if (node is Variable named && aliases.Contains(named.Name))
                return !conditional && (argument || returned
                    || (assignedValue && (!underMember || allowMemberUse)));
            var nextConditional = conditional || node is IfStatement or SwitchStatement
                or WhileLoop or DoWhileLoop or ForLoop or ForEachLoop or Lambda;
            var nextReturned = returned || node is Return or ThrowStatement or ThrowExpression;
            switch (node) {
                case Conditional conditionalExpression: {
                        var armAliases = new HashSet<string>(aliases, StringComparer.Ordinal);
                        CollectIsPatternAliases(conditionalExpression.Condition, armAliases);
                        if (Visit(conditionalExpression.Condition, nextConditional, false, false, false, underMember,
                            allowMemberUse: false, armAliases))
                            return true;
                        // Every arm of a conditional expression must use the exception; a message read in every arm
                        // (for example a parse error assigned on both paths) counts as handling the value.
                        return Visit(conditionalExpression.IfTrue, nextConditional, argument, nextReturned, assignedValue,
                                underMember, allowMemberUse: true, armAliases)
                            && Visit(conditionalExpression.IfFalse, nextConditional, argument, nextReturned, assignedValue,
                                underMember, allowMemberUse: true, armAliases);
                    }
                case SwitchExpression switchExpression: {
                        var subjectAliases = new HashSet<string>(aliases, StringComparer.Ordinal);
                        CollectIsPatternAliases(switchExpression.Subject, subjectAliases);
                        if (Visit(switchExpression.Subject, nextConditional, false, false, false, underMember,
                            allowMemberUse: false, subjectAliases))
                            return true;
                        if (switchExpression.Arms.Count == 0)
                            return false;
                        foreach (var arm in switchExpression.Arms) {
                            var armAliases = new HashSet<string>(subjectAliases, StringComparer.Ordinal);
                            if (IsExceptionReference(switchExpression.Subject, subjectAliases))
                                CollectDeclarationNames(arm.Pattern, armAliases);
                            if (arm.Guard is { } guard)
                                _ = Visit(guard, conditional: true, argument, nextReturned, assignedValue, underMember,
                                    allowMemberUse: false, armAliases);
                            if (!Visit(arm.Value, nextConditional, argument, nextReturned, assignedValue, underMember,
                                allowMemberUse: true, armAliases))
                                return false;
                        }
                        return true;
                    }
                case Invoke invoke:
                    if (Visit(invoke.Delegate, nextConditional, argument, nextReturned, assignedValue, underMember, allowMemberUse, aliases))
                        return true;
                    foreach (var typeArgument in invoke.TypeArguments)
                        if (Visit(typeArgument, nextConditional, argument, nextReturned, assignedValue, underMember, allowMemberUse, aliases))
                            return true;
                    foreach (var item in invoke.Arguments)
                        if (Visit(item, nextConditional, true, nextReturned, assignedValue, underMember, allowMemberUse, aliases))
                            return true;
                    return false;
                case New created:
                    if (Visit(created.Type, nextConditional, argument, nextReturned, assignedValue, underMember, allowMemberUse, aliases))
                        return true;
                    foreach (var item in created.Arguments)
                        if (Visit(item, nextConditional, true, nextReturned, assignedValue, underMember, allowMemberUse, aliases))
                            return true;
                    return false;
                case TargetTypedNew target:
                    foreach (var item in target.Arguments)
                        if (Visit(item, nextConditional, true, nextReturned, assignedValue, underMember, allowMemberUse, aliases))
                            return true;
                    return false;
                case Assignment assignment:
                    if (Visit(assignment.Destination, nextConditional, argument, nextReturned, false, underMember, false, aliases))
                        return true;
                    return Visit(assignment.Value, nextConditional, argument, nextReturned, true, false, allowMemberUse, aliases);
                case Member member:
                    return Visit(member.Value, nextConditional, argument, nextReturned, assignedValue, true, allowMemberUse, aliases);
                default:
                    foreach (var child in node.Children)
                        if (Visit(child, nextConditional, argument, nextReturned, assignedValue, underMember, allowMemberUse, aliases))
                            return true;
                    return false;
            }
        }
    }

    private static bool IsExceptionReference(Node node, HashSet<string> aliases) =>
        node is Variable variable && aliases.Contains(variable.Name);

    private static void CollectIsPatternAliases(Node node, HashSet<string> aliases) {
        if (node is IsPattern isPattern && IsExceptionReference(isPattern.Operand, aliases))
            CollectDeclarationNames(isPattern.Pattern, aliases);
        foreach (var child in node.Children)
            CollectIsPatternAliases(child, aliases);
    }

    private static FailurePathObservation NormalObservation(FailurePathFlow flow) {
        var observation = FailurePathObservation.None;
        var present = false;
        void Include(bool available, FailurePathObservation next) {
            if (!available)
                return;
            observation = present ? FailurePathObservation.Intersect(observation, next) : next;
            present = true;
        }
        Include(flow.Fallthrough, flow.FallthroughObs);
        Include(flow.ReturnVoid || flow.ReturnValue, flow.ReturnObs);
        Include(flow.Break, flow.BreakObs);
        Include(flow.Continue, flow.ContinueObs);
        return observation;
    }

    partial void OnTransactionCall(AnalysisContext context, Invoke invoke, FailurePathWalk walk) {
        var rules = walk.Rules;
        if (rules is null || !rules.Supports(FailurePathKind.TransactionInHandler) || walk.CurrentCatch is not { } scope)
            return;
        var member = context.GetResolvedMember(invoke)
            ?? context.GetResolvedMember(context.GetEffectiveNode(invoke));
        if (member is null)
            return;
        var action = rules.TransactionActionOf(member);
        if (action is FailureTransactionAction.None)
            return;
        string? savepoint = null;
        if (action is (FailureTransactionAction.RollbackToSavepoint or FailureTransactionAction.Savepoint)
            && invoke.Arguments.Length > 0) {
            var argument = invoke.Arguments[0];
            var effective = context.GetEffectiveNode(argument);
            if ((effective as Constant ?? argument as Constant) is { Value: string name } && !string.IsNullOrWhiteSpace(name))
                savepoint = name;
        }
        var transaction = new FailureTransaction(action, savepoint);
        var (site, severity, message) = action switch {
            FailureTransactionAction.Commit => ("plsql.handler.commit", FailurePathSeverity.Warning, CommitInHandlerMessage),
            FailureTransactionAction.Rollback => ("plsql.handler.rollback", FailurePathSeverity.Hint, RollbackInHandlerMessage),
            FailureTransactionAction.RollbackToSavepoint => ("plsql.handler.rollback-to-savepoint", FailurePathSeverity.Hint, RollbackToSavepointInHandlerMessage),
            FailureTransactionAction.Savepoint => ("plsql.handler.savepoint", FailurePathSeverity.Hint, SavepointInHandlerMessage),
            FailureTransactionAction.None => throw new InvalidOperationException("A transaction action cannot be None."),
        };
        var propagation = scope.Flow is { } flow
            ? flow.Fallthrough || flow.ReturnVoid || flow.ReturnValue || flow.Break || flow.Continue
                ? FailurePropagation.Swallowed
                : flow.ThrowRethrow
                    ? FailurePropagation.Escapes
                    : flow.ThrowReplacement ? FailurePropagation.Replaced : FailurePropagation.Unknown
            : FailurePropagation.Unknown;
        var metadata = new FailurePathMetadata(
            invoke, FailurePathKind.TransactionInHandler, site, $"{rules.Language}.transaction", severity,
            TransactionInHandlerCode, message, scope.Handler, propagation, new FailureCrossing(false),
            FailurePathTraits.None, FailurePathClearance.None, transaction) {
            Caller = walk.CurrentCallableId,
        };
        if (!walk.TryAddCandidate(metadata))
            return;
        if (context.GetMetadata<FailurePathMetadata>(invoke) is null)
            context.SetMetadata(invoke, metadata);
        var diagnosticSeverity = severity switch {
            FailurePathSeverity.Information => DiagnosticSeverity.Information,
            FailurePathSeverity.Warning => DiagnosticSeverity.Warning,
            FailurePathSeverity.Hint => DiagnosticSeverity.Hint,
            _ => throw new InvalidOperationException("A failure-path severity is not mapped."),
        };
        if (walk.ReportedDiagnostics.Add((invoke.Id, metadata.Code)))
            context.ReportDiagnostic(invoke, diagnosticSeverity, metadata.Message, metadata.Code);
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
        AnalysisContext context, Node node, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        ExecutionStack.Ensure();
        if (ranges is not null && context.GetMetadata<WrittenVariableMetadata>(node) is not null)
            ForgetWrittenVariables(context, node, ranges);
        switch (node) {
            case Block block:
                return EvaluateSequence(context, block.Nodes, rules, ranges);
            case Assignment assignment:
                return EvaluateAssignment(context, assignment, rules, ranges);
            case ThrowStatement throwStatement:
                return throwStatement.IsRethrow ? FailurePathFlow.Rethrow : FailurePathFlow.Replacement;
            case ThrowExpression:
                return FailurePathFlow.Replacement;
            case Return ret:
                return EvaluateReturn(context, ret, rules, ranges);
            case IfStatement conditional:
                return EvaluateIf(context, conditional, rules, ranges);
            case WhileLoop loop:
                return EvaluateLoop(context, loop.Condition, loop.Body, rules, ranges);
            case DoWhileLoop loop:
                return EvaluateDoWhile(context, loop, rules, ranges);
            case ForLoop loop:
                return EvaluateFor(context, loop, rules, ranges);
            case ForEachLoop loop:
                return EvaluateForEach(context, loop, rules, ranges);
            case SwitchStatement switchStatement:
                return EvaluateSwitch(context, switchStatement, rules, ranges);
            case SwitchExpression switchExpression:
                return EvaluateSwitchExpression(context, switchExpression, rules, ranges);
            case TryCatchFinally tryCatch:
                return EvaluateTry(context, tryCatch, rules, ranges);
            case UsingStatement usingStatement:
                return FailurePathFlow.Then(
                    Evaluate(context, usingStatement.Resource, rules, ranges),
                    Evaluate(context, usingStatement.Body, rules, ranges));
            case LabelDeclaration labeled:
                return Evaluate(context, labeled.Statement, rules, ranges);
            case And and: {
                    var left = Evaluate(context, and.LeftHandValue, rules, ranges);
                    var right = Evaluate(context, and.RightHandValue, rules, ranges);
                    return FailurePathFlow.Union(left, FailurePathFlow.Then(left, right));
                }
            case Or or: {
                    var left = Evaluate(context, or.LeftHandValue, rules, ranges);
                    var right = Evaluate(context, or.RightHandValue, rules, ranges);
                    return FailurePathFlow.Union(left, FailurePathFlow.Then(left, right));
                }
            case IOptionalEvaluationNode optional: {
                    var required = Evaluate(context, optional.Required, rules, ranges);
                    var whenPresent = Evaluate(context, optional.Optional, rules, ranges);
                    return FailurePathFlow.Union(required, FailurePathFlow.Then(required, whenPresent));
                }
            case BreakStatement:
                return FailurePathFlow.BreakOnly;
            case ContinueStatement:
                return FailurePathFlow.ContinueOnly;
            case Comment:
                return FailurePathFlow.Normal;
            case GotoStatement:
                return FailurePathFlow.Normal.WithNormalObservation(FailurePathObservation.OpaqueOnly);
            case YieldStatement:
                return FailurePathFlow.Normal.WithNormalObservation(FailurePathObservation.OpaqueOnly);
            case Lambda:
                return FailurePathFlow.Normal;
            case ExtensionNode or Statement:
                return EvaluateOpaqueOrChildren(context, node, rules, ranges);
            case Conditional conditional:
                return EvaluateConditional(context, conditional, rules, ranges);
            case Coalesce coalesce: {
                    var left = Evaluate(context, coalesce.LeftHandValue, rules, ranges);
                    var right = FailurePathFlow.Then(left, Evaluate(context, coalesce.RightHandValue, rules, ranges));
                    return FailurePathFlow.Union(left, right);
                }
            case Invoke or New or TargetTypedNew:
                return EvaluateCall(context, node, rules, ranges);
            case Poly.AbstractSyntax.Nodes.Expression expression:
                return EvaluateChildren(context, expression.Children, rules, ranges);
            default:
                return EvaluateChildren(context, node.Children, rules, ranges);
        }
    }

    private static FailurePathFlow EvaluateAssignment(
        AnalysisContext context, Assignment assignment, IFailurePathRules rules, RangeEnvironment? ranges) {
        var value = Evaluate(context, assignment.Value, rules, ranges);
        var destination = Evaluate(context, assignment.Destination, rules, ranges);
        var flow = FailurePathFlow.Then(value, destination);
        if (ranges is not null
            && context.TypeSystem.Rule<ITypeShapeRules>() is { } shapes
            && assignment.Destination is Variable variable) {
            if (assignment.IsCompound) {
                ranges.Forget(variable.Name);
            }
            else {
                ranges.InvalidatePredicatesReading(variable.Name);
                ranges.Set(variable.Name, ExplicitCastAnalysis.RangeOf(context, assignment.Value, ranges, shapes));
            }
        }
        return flow;
    }

    private static FailurePathFlow EvaluateOpaqueOrChildren(
        AnalysisContext context, Node node, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        var flow = FailurePathFlow.Normal;
        var hasChildren = false;
        foreach (var child in node.Children) {
            hasChildren = true;
            flow = FailurePathFlow.Then(flow, Evaluate(context, child, rules, ranges));
        }
        return hasChildren ? flow : flow.WithNormalObservation(FailurePathObservation.OpaqueOnly);
    }

    private static FailurePathFlow EvaluateSequence(
        AnalysisContext context, IEnumerable<Node> nodes, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        var flow = FailurePathFlow.Normal;
        foreach (var node in nodes)
            flow = FailurePathFlow.Then(flow, Evaluate(context, node, rules, ranges));
        return flow;
    }

    private static FailurePathFlow EvaluateChildren(
        AnalysisContext context, IEnumerable<Node> children, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        var flow = FailurePathFlow.Normal;
        foreach (var child in children)
            flow = FailurePathFlow.Then(flow, Evaluate(context, child, rules, ranges));
        return flow;
    }

    private static FailurePathFlow EvaluateReturn(
        AnalysisContext context, Return ret, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        if (ret.Value is null)
            return new FailurePathFlow(false, FailurePathObservation.None, true, false,
                FailurePathObservation.None, false, false);
        var value = Evaluate(context, ret.Value, rules, ranges);
        if (!value.Fallthrough)
            return new FailurePathFlow(false, FailurePathObservation.None, false, false,
                FailurePathObservation.None, value.ThrowRethrow, value.ThrowReplacement);
        return new FailurePathFlow(false, FailurePathObservation.None, false, true, value.FallthroughObs,
            value.ThrowRethrow, value.ThrowReplacement);
    }

    private static FailurePathFlow EvaluateIf(
        AnalysisContext context, IfStatement conditional, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        var condition = Evaluate(context, conditional.Condition, rules, ranges);
        if (TryConstantCondition(context, conditional.Condition, ranges, out var test)) {
            if (test)
                return FailurePathFlow.Then(condition, Evaluate(context, conditional.ThenBranch, rules, ranges));
            return conditional.ElseBranch is null
                ? condition
                : FailurePathFlow.Then(condition, Evaluate(context, conditional.ElseBranch, rules, ranges));
        }
        var shapes = context.TypeSystem.Rule<ITypeShapeRules>();
        RangeEnvironment? thenRanges = null;
        RangeEnvironment? elseRanges = null;
        if (ranges is not null && shapes is not null) {
            thenRanges = ranges.Clone();
            elseRanges = ranges.Clone();
            ExplicitCastAnalysis.ApplyAssumptions(context, conditional.Condition, true, thenRanges, shapes);
            ExplicitCastAnalysis.ApplyAssumptions(context, conditional.Condition, false, elseRanges, shapes);
        }
        var thenFlow = FailurePathFlow.Then(condition,
            Evaluate(context, conditional.ThenBranch, rules, thenRanges ?? ranges));
        var elseFlow = conditional.ElseBranch is null
            ? condition
            : FailurePathFlow.Then(condition,
                Evaluate(context, conditional.ElseBranch, rules, elseRanges ?? ranges));
        if (ranges is not null) {
            RangeEnvironment? merged = null;
            if (thenFlow.Fallthrough && thenRanges is not null)
                merged = thenRanges;
            if (elseFlow.Fallthrough && elseRanges is not null) {
                if (merged is null)
                    merged = elseRanges;
                else
                    merged.UnionWith(elseRanges);
            }
            if (merged is not null)
                ranges.Apply(merged);
        }
        return FailurePathFlow.Union(thenFlow, elseFlow);
    }

    private static FailurePathFlow EvaluateConditional(
        AnalysisContext context, Conditional conditional, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        var condition = Evaluate(context, conditional.Condition, rules, ranges);
        if (TryConstantCondition(context, conditional.Condition, ranges, out var test)) {
            return FailurePathFlow.Then(condition,
                Evaluate(context, test ? conditional.IfTrue : conditional.IfFalse, rules, ranges));
        }
        var shapes = context.TypeSystem.Rule<ITypeShapeRules>();
        RangeEnvironment? trueRanges = null;
        RangeEnvironment? falseRanges = null;
        if (ranges is not null && shapes is not null) {
            trueRanges = ranges.Clone();
            falseRanges = ranges.Clone();
            ExplicitCastAnalysis.ApplyAssumptions(context, conditional.Condition, true, trueRanges, shapes);
            ExplicitCastAnalysis.ApplyAssumptions(context, conditional.Condition, false, falseRanges, shapes);
        }
        var ifTrue = FailurePathFlow.Then(condition,
            Evaluate(context, conditional.IfTrue, rules, trueRanges ?? ranges));
        var ifFalse = FailurePathFlow.Then(condition,
            Evaluate(context, conditional.IfFalse, rules, falseRanges ?? ranges));
        if (ranges is not null && trueRanges is not null && falseRanges is not null) {
            trueRanges.UnionWith(falseRanges);
            ranges.Apply(trueRanges);
        }
        return FailurePathFlow.Union(ifTrue, ifFalse);
    }

    private static FailurePathFlow EvaluateLoop(
        AnalysisContext context, Node? conditionNode, Node? bodyNode, IFailurePathRules rules,
        RangeEnvironment? ranges = null) {
        var localRanges = ranges?.Clone();
        var condition = conditionNode is null ? FailurePathFlow.Normal
            : Evaluate(context, conditionNode, rules, localRanges);
        var body = bodyNode is null
            ? FailurePathFlow.Normal
            : PromoteContinueToFallthrough(Evaluate(context, bodyNode, rules, localRanges?.Clone()));
        var constant = conditionNode is null
            || (TryConstantCondition(context, conditionNode, localRanges, out var value) && value);
        var result = conditionNode is null || constant
            ? LoopExitFromBreak(FailurePathFlow.Then(condition, body))
            : TryConstantCondition(context, conditionNode, localRanges, out var falseValue) && !falseValue
                ? condition
                : DropContinue(FailurePathFlow.Union(condition, ConvertBreakToFallthrough(FailurePathFlow.Then(condition, body))));
        ForgetWritten(context, conditionNode, ranges);
        ForgetWritten(context, bodyNode, ranges);
        return result;
    }

    private static FailurePathFlow EvaluateDoWhile(
        AnalysisContext context, DoWhileLoop loop, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        var localRanges = ranges?.Clone();
        var body = PromoteContinueToFallthrough(Evaluate(context, loop.Body, rules, localRanges));
        var condition = Evaluate(context, loop.Condition, rules, localRanges?.Clone());
        var result = TryConstantCondition(context, loop.Condition, localRanges, out var constant) && constant
            ? LoopExitFromBreak(body)
            : ConvertBreakToFallthrough(FailurePathFlow.Then(body, condition));
        ForgetWritten(context, loop, ranges);
        return result;
    }

    private static FailurePathFlow EvaluateFor(
        AnalysisContext context, ForLoop loop, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        var localRanges = ranges?.Clone();
        var initializer = loop.Initializer is null
            ? FailurePathFlow.Normal
            : Evaluate(context, loop.Initializer, rules, localRanges);
        var condition = loop.Condition is null
            ? FailurePathFlow.Normal
            : Evaluate(context, loop.Condition, rules, localRanges);
        var body = PromoteContinueToFallthrough(Evaluate(context, loop.Body, rules, localRanges?.Clone()));
        var increment = loop.Increment is null
            ? FailurePathFlow.Normal
            : Evaluate(context, loop.Increment, rules, localRanges?.Clone());
        var iteration = FailurePathFlow.Then(body, increment);
        FailurePathFlow result;
        if (loop.Condition is null
            || (TryConstantCondition(context, loop.Condition, localRanges, out var constant) && constant)) {
            var enter = FailurePathFlow.Then(condition, iteration);
            result = FailurePathFlow.Then(initializer, LoopExitFromBreak(enter));
        }
        else if (TryConstantCondition(context, loop.Condition, localRanges, out var falseValue) && !falseValue) {
            result = FailurePathFlow.Then(initializer, condition);
        }
        else {
            var entered = FailurePathFlow.Then(condition, iteration);
            var afterBreak = ConvertBreakToFallthrough(entered);
            var loopFlow = DropContinue(FailurePathFlow.Union(condition, afterBreak));
            result = FailurePathFlow.Then(initializer, loopFlow);
        }
        ForgetWritten(context, loop, ranges);
        return result;
    }

    private static FailurePathFlow EvaluateForEach(
        AnalysisContext context, ForEachLoop loop, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        var collection = Evaluate(context, loop.Collection, rules, ranges);
        var body = PromoteContinueToFallthrough(Evaluate(context, loop.Body, rules, ranges?.Clone()));
        var enter = FailurePathFlow.Then(collection, body);
        var afterBreak = ConvertBreakToFallthrough(enter);
        var result = FailurePathFlow.Union(collection, afterBreak);
        ForgetWritten(context, loop, ranges);
        return result;
    }

    private static FailurePathFlow EvaluateSwitch(
        AnalysisContext context, SwitchStatement switchStatement, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        var value = Evaluate(context, switchStatement.Value, rules, ranges);
        var arms = FailurePathFlow.None;
        RangeEnvironment? merged = null;
        foreach (var item in switchStatement.Cases) {
            var armRanges = ranges?.Clone();
            var body = ConvertBreakToFallthrough(Evaluate(context, item.Body, rules, armRanges));
            if (item.Guard is { } guard)
                body = FailurePathFlow.Then(Evaluate(context, guard, rules, armRanges), body);
            body = FailurePathFlow.Then(Evaluate(context, item.Pattern, rules, armRanges), body);
            arms = FailurePathFlow.Union(arms, body);
            if (armRanges is not null)
                MergeRanges(ref merged, armRanges);
        }
        if (switchStatement.DefaultCase is { } defaultCase) {
            var armRanges = ranges?.Clone();
            arms = FailurePathFlow.Union(arms,
                ConvertBreakToFallthrough(Evaluate(context, defaultCase, rules, armRanges)));
            if (armRanges is not null)
                MergeRanges(ref merged, armRanges);
        }
        else {
            arms = FailurePathFlow.Union(arms, FailurePathFlow.Normal);
        }
        if (ranges is not null && merged is not null)
            ranges.Apply(merged);
        return FailurePathFlow.Then(value, arms);
    }

    private static FailurePathFlow EvaluateSwitchExpression(
        AnalysisContext context, SwitchExpression switchExpression, IFailurePathRules rules,
        RangeEnvironment? ranges = null) {
        var subject = Evaluate(context, switchExpression.Subject, rules, ranges);
        if (switchExpression.Arms.Count == 0)
            return subject;
        var arms = FailurePathFlow.None;
        RangeEnvironment? merged = null;
        foreach (var arm in switchExpression.Arms) {
            var armRanges = ranges?.Clone();
            var value = Evaluate(context, arm.Value, rules, armRanges);
            if (arm.Guard is { } guard)
                value = FailurePathFlow.Then(Evaluate(context, guard, rules, armRanges), value);
            value = FailurePathFlow.Then(Evaluate(context, arm.Pattern, rules, armRanges), value);
            arms = FailurePathFlow.Union(arms, value);
            if (armRanges is not null)
                MergeRanges(ref merged, armRanges);
        }
        if (ranges is not null && merged is not null)
            ranges.Apply(merged);
        return FailurePathFlow.Then(subject, arms);
    }

    private static void MergeRanges(ref RangeEnvironment? merged, RangeEnvironment next) {
        if (merged is null)
            merged = next;
        else
            merged.UnionWith(next);
    }

    private static FailurePathFlow EvaluateTry(
        AnalysisContext context, TryCatchFinally tryCatch, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        var tryRanges = ranges?.Clone();
        var tryFlow = Evaluate(context, tryCatch.TryBlock, rules, tryRanges);
        var catches = tryCatch.CatchClauses ?? [];
        var result = tryFlow;
        RangeEnvironment? merged = tryFlow.Fallthrough ? tryRanges : null;
        if (catches.Count > 0) {
            var caught = FailurePathFlow.None;
            foreach (var clause in catches) {
                var catchRanges = ranges?.Clone();
                ForgetWritten(context, tryCatch.TryBlock, catchRanges);
                var clauseFlow = Evaluate(context, clause.Body, rules, catchRanges);
                caught = FailurePathFlow.Union(caught, clauseFlow);
                if (clauseFlow.Fallthrough && catchRanges is not null)
                    MergeRanges(ref merged, catchRanges);
            }
            result = FailurePathFlow.Union(tryFlow, caught);
        }
        if (tryCatch.FinallyBlock is { } finallyBlock) {
            var finallyRanges = merged?.Clone();
            result = ApplyFinally(result, Evaluate(context, finallyBlock, rules, finallyRanges));
            if (result.Fallthrough)
                merged = finallyRanges;
        }
        if (ranges is not null && merged is not null)
            ranges.Apply(merged);
        return result;
    }

    private static FailurePathFlow ApplyFinally(FailurePathFlow result, FailurePathFlow fin) {
        var fall = result.Fallthrough && fin.Fallthrough;
        var fallObs = fall
            ? FailurePathObservation.Or(result.FallthroughObs, fin.FallthroughObs)
            : FailurePathObservation.None;

        var resultReturns = result.ReturnVoid || result.ReturnValue;
        var finReturns = fin.ReturnVoid || fin.ReturnValue;
        var returns = (Present: false, Obs: FailurePathObservation.None);
        if (fin.Fallthrough && resultReturns)
            returns = (true, FailurePathObservation.Or(result.ReturnObs, fin.FallthroughObs));
        if (result.Fallthrough && finReturns)
            returns = Alt(returns.Present, returns.Obs, true,
                FailurePathObservation.Or(result.FallthroughObs, fin.ReturnObs));
        if (finReturns)
            returns = Alt(returns.Present, returns.Obs, true, fin.ReturnObs);
        var returnVoid = fin.ReturnVoid || (fin.Fallthrough && result.ReturnVoid);
        var returnValue = fin.ReturnValue || (fin.Fallthrough && result.ReturnValue);

        var breaks = (Present: false, Obs: FailurePathObservation.None);
        if (fin.Fallthrough && result.Break)
            breaks = (true, FailurePathObservation.Or(result.BreakObs, fin.FallthroughObs));
        if (result.Fallthrough && fin.Break)
            breaks = Alt(breaks.Present, breaks.Obs, true,
                FailurePathObservation.Or(result.FallthroughObs, fin.BreakObs));
        if (fin.Break)
            breaks = Alt(breaks.Present, breaks.Obs, true, fin.BreakObs);

        var continues = (Present: false, Obs: FailurePathObservation.None);
        if (fin.Fallthrough && result.Continue)
            continues = (true, FailurePathObservation.Or(result.ContinueObs, fin.FallthroughObs));
        if (result.Fallthrough && fin.Continue)
            continues = Alt(continues.Present, continues.Obs, true,
                FailurePathObservation.Or(result.FallthroughObs, fin.ContinueObs));
        if (fin.Continue)
            continues = Alt(continues.Present, continues.Obs, true, fin.ContinueObs);

        return new FailurePathFlow(
            fall,
            fallObs,
            returnVoid,
            returnValue,
            returns.Present ? returns.Obs : FailurePathObservation.None,
            fin.ThrowRethrow || (fin.Fallthrough && result.ThrowRethrow),
            fin.ThrowReplacement || (fin.Fallthrough && result.ThrowReplacement),
            breaks.Present,
            breaks.Present ? breaks.Obs : FailurePathObservation.None,
            continues.Present,
            continues.Present ? continues.Obs : FailurePathObservation.None);
    }

    private static FailurePathFlow EvaluateCall(
        AnalysisContext context, Node call, IFailurePathRules rules, RangeEnvironment? ranges = null) {
        var flow = EvaluateChildren(context, call.Children, rules, ranges);
        if (ranges is not null)
            ApplyCallRangeFacts(context, call, ranges);
        var member = context.GetResolvedMember(call)
            ?? context.GetResolvedMember(context.GetEffectiveNode(call));
        var kind = rules.ClassifyCall(member);
        var callable = member is null ? null : rules.CallableOf(member);
        FailurePathObservation observation;
        if (kind == FailureCallKind.AlwaysRaises)
            observation = FailurePathObservation.ProvenRaises();
        else if (kind == FailureCallKind.Returns || kind == FailureCallKind.None)
            observation = FailurePathObservation.None;
        else if (callable is not null)
            observation = FailurePathObservation.UnknownEffect(callable.Id);
        else
            observation = FailurePathObservation.UnknownEffect();
        if (!flow.Fallthrough || !observation.Clears)
            return flow;
        return flow.WithNormalObservation(observation);
    }

    private static void ApplyCallRangeFacts(
        AnalysisContext context, Node call, RangeEnvironment ranges) {
        if (call is not Invoke invoke || invoke.Arguments.Length == 0)
            return;
        var member = context.GetResolvedMember(invoke)
            ?? context.GetResolvedMember(context.GetEffectiveNode(invoke));
        if (member is null || member.Name != "Rent")
            return;
        var declaring = member.DeclaringTypeDefinition.FullName;
        if (!declaring.StartsWith("System.Buffers.ArrayPool", StringComparison.Ordinal))
            return;
        if (invoke.Arguments[0] is not Variable variable)
            return;
        ranges.Set(variable.Name, new ValueRange(0, int.MaxValue, false));
    }

    private static bool TryConstantCondition(AnalysisContext context, Node? node, out bool value) =>
        TryConstantCondition(context, node, null, out value);

    private static bool TryConstantCondition(
        AnalysisContext context, Node? node, RangeEnvironment? ranges, out bool value) {
        value = false;
        if (node is null)
            return false;
        var effective = context.GetEffectiveNode(node);
        if (effective is Constant { Value: bool direct }) {
            value = direct;
            return true;
        }
        if (context.GetMetadata<ConstantValueMetadata>(node)?.Value is bool metadata) {
            value = metadata;
            return true;
        }
        if (!ReferenceEquals(effective, node)
            && context.GetMetadata<ConstantValueMetadata>(effective)?.Value is bool effectiveMetadata) {
            value = effectiveMetadata;
            return true;
        }
        return ranges is not null && TryDecideRangeCondition(context, effective, ranges, out value);
    }

    private static bool TryDecideRangeCondition(
        AnalysisContext context, Node node, RangeEnvironment ranges, out bool value) {
        value = false;
        if (context.TypeSystem.Rule<ITypeShapeRules>() is not { } shapes)
            return false;
        switch (node) {
            case Not not:
                if (TryDecideRangeCondition(context, context.GetEffectiveNode(not.Value), ranges, out var inner)) {
                    value = !inner;
                    return true;
                }
                return false;
            case And and:
                if (TryDecideRangeCondition(context, context.GetEffectiveNode(and.LeftHandValue), ranges, out var andLeft)) {
                    if (!andLeft) {
                        value = false;
                        return true;
                    }
                    return TryDecideRangeCondition(context, context.GetEffectiveNode(and.RightHandValue), ranges, out value);
                }
                return false;
            case Or or:
                if (TryDecideRangeCondition(context, context.GetEffectiveNode(or.LeftHandValue), ranges, out var orLeft)) {
                    if (orLeft) {
                        value = true;
                        return true;
                    }
                    return TryDecideRangeCondition(context, context.GetEffectiveNode(or.RightHandValue), ranges, out value);
                }
                return false;
            case Equal or NotEqual or LessThan or LessThanOrEqual or GreaterThan or GreaterThanOrEqual: {
                    var (leftNode, rightNode, comparison, negate) = node switch {
                        Equal equal => (equal.LeftHandValue, equal.RightHandValue, RangeComparison.Equal, false),
                        NotEqual notEqual => (notEqual.LeftHandValue, notEqual.RightHandValue, RangeComparison.Equal, true),
                        LessThan less => (less.LeftHandValue, less.RightHandValue, RangeComparison.LessThan, false),
                        LessThanOrEqual less => (less.LeftHandValue, less.RightHandValue, RangeComparison.LessThanOrEqual, false),
                        GreaterThan greater => (greater.LeftHandValue, greater.RightHandValue, RangeComparison.GreaterThan, false),
                        GreaterThanOrEqual greater => (greater.LeftHandValue, greater.RightHandValue, RangeComparison.GreaterThanOrEqual, false),
                        _ => throw new InvalidOperationException("unreachable"),
                    };
                    var left = ExplicitCastAnalysis.RangeOf(context, leftNode, ranges, shapes);
                    var right = ExplicitCastAnalysis.RangeOf(context, rightNode, ranges, shapes);
                    if (!DecideRangeComparison(left, right, comparison, out var result))
                        return false;
                    value = negate ? !result : result;
                    return true;
                }
            default:
                return false;
        }
    }

    private enum RangeComparison {
        Equal,
        LessThan,
        LessThanOrEqual,
        GreaterThan,
        GreaterThanOrEqual,
    }

    private static bool DecideRangeComparison(
        ValueRange left, ValueRange right, RangeComparison comparison, out bool value) {
        value = false;
        if (left.Fractional || right.Fractional)
            return false;
        switch (comparison) {
            case RangeComparison.Equal:
                if (left.Max < right.Min || right.Max < left.Min) {
                    value = false;
                    return true;
                }
                if (left.Min == left.Max && right.Min == right.Max) {
                    value = left.Min == right.Min;
                    return true;
                }
                return false;
            case RangeComparison.LessThan:
                if (left.Max < right.Min) {
                    value = true;
                    return true;
                }
                if (left.Min >= right.Max) {
                    value = false;
                    return true;
                }
                return false;
            case RangeComparison.LessThanOrEqual:
                if (left.Max <= right.Min) {
                    value = true;
                    return true;
                }
                if (left.Min > right.Max) {
                    value = false;
                    return true;
                }
                return false;
            case RangeComparison.GreaterThan:
                if (left.Min > right.Max) {
                    value = true;
                    return true;
                }
                if (left.Max <= right.Min) {
                    value = false;
                    return true;
                }
                return false;
            case RangeComparison.GreaterThanOrEqual:
                if (left.Min >= right.Max) {
                    value = true;
                    return true;
                }
                if (left.Max < right.Min) {
                    value = false;
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    private static FailurePathFlow ConvertBreakToFallthrough(FailurePathFlow flow) {
        var merged = Alt(flow.Fallthrough, flow.FallthroughObs, flow.Break, flow.BreakObs);
        return new FailurePathFlow(
            merged.Present,
            merged.Present ? merged.Obs : FailurePathObservation.None,
            flow.ReturnVoid,
            flow.ReturnValue,
            flow.ReturnObs,
            flow.ThrowRethrow,
            flow.ThrowReplacement,
            false,
            FailurePathObservation.None,
            flow.Continue,
            flow.ContinueObs);
    }

    private static FailurePathFlow PromoteContinueToFallthrough(FailurePathFlow flow) {
        var merged = Alt(flow.Fallthrough, flow.FallthroughObs, flow.Continue, flow.ContinueObs);
        return new FailurePathFlow(
            merged.Present,
            merged.Present ? merged.Obs : FailurePathObservation.None,
            flow.ReturnVoid,
            flow.ReturnValue,
            flow.ReturnObs,
            flow.ThrowRethrow,
            flow.ThrowReplacement,
            flow.Break,
            flow.BreakObs,
            false,
            FailurePathObservation.None);
    }

    private static FailurePathFlow DropContinue(FailurePathFlow flow) =>
        flow with { Continue = false, ContinueObs = FailurePathObservation.None };

    private static FailurePathFlow LoopExitFromBreak(FailurePathFlow enter) =>
        new(enter.Break, enter.Break ? enter.BreakObs : FailurePathObservation.None,
            enter.ReturnVoid, enter.ReturnValue, enter.ReturnObs,
            enter.ThrowRethrow, enter.ThrowReplacement);

    private static (bool Present, FailurePathObservation Obs) Alt(
        bool leftPresent, FailurePathObservation left, bool rightPresent, FailurePathObservation right) {
        if (!leftPresent)
            return (rightPresent, rightPresent ? right : FailurePathObservation.None);
        if (!rightPresent)
            return (true, left);
        return (true, FailurePathObservation.Intersect(left, right));
    }
}

/// <summary>The state the failure-path walk threads through its hooks: active handler scopes, the parent node
/// and expression position, the current callable/member, and the call sites already visited.</summary>
internal sealed class FailurePathWalk {
    private readonly Stack<FailurePathCatchScope> _scopes = new();
    private readonly Stack<Dictionary<string, FailurePathCatchScope?>> _bindings = new();
    private readonly Stack<FailurePathCatchFrame> _enclosingCatches = new();

    public IReadOnlyCollection<FailurePathCatchScope> Scopes => _scopes;
    public FailurePathCatchScope? CurrentCatch => _scopes.Count == 0 ? null : _scopes.Peek();
    public Stack<Node> Ancestors { get; } = new();
    public Node? Parent { get; set; }
    public FailurePathExpressionPosition Position { get; set; }
    public Node? CurrentCallable { get; set; }
    public FailureCallable? CurrentCallableId { get; set; }
    public List<(Node Declaration, FailureCallable Callable)> Declarations { get; } = [];
    public List<FailurePathHelperCallSite> HelperCalls { get; } = [];
    public HashSet<(NodeId Node, string Code)> ReportedDiagnostics { get; } = [];
    public string? Member { get; set; }
    public IFailurePathRules? Rules { get; init; }
    public List<FailurePathMetadata> Candidates { get; init; } = [];
    public List<BoundaryCandidateMetadata> BoundaryCandidates { get; init; } = [];
    public List<NullabilityCoverageSite> NullabilityCoverage { get; } = [];
    public HashSet<NodeId> VisitedCalls { get; } = [];
    private readonly HashSet<FailurePathCandidateKey> _candidateKeys = [];

    public IEnumerable<FailurePathCatchFrame> EnclosingCatchFrames => _enclosingCatches;

    public FailurePathCatchScope[] SaveScopes() => _scopes.ToArray();
    public FailurePathCatchFrame[] SaveEnclosingCatches() => _enclosingCatches.ToArray();

    public void ClearCatchStacks() {
        _scopes.Clear();
        _enclosingCatches.Clear();
    }

    public void RestoreCatchStacks(FailurePathCatchScope[] scopes, FailurePathCatchFrame[] catches) {
        _scopes.Clear();
        for (var i = scopes.Length - 1; i >= 0; i--)
            _scopes.Push(scopes[i]);
        _enclosingCatches.Clear();
        for (var i = catches.Length - 1; i >= 0; i--)
            _enclosingCatches.Push(catches[i]);
    }

    public void PushEnclosingCatch(FailurePathCatchFrame frame) => _enclosingCatches.Push(frame);
    public void PopEnclosingCatch() => _enclosingCatches.Pop();

    public void PushScope(FailurePathCatchScope scope) => _scopes.Push(scope);
    public void PopScope() => _scopes.Pop();

    public void PushShadowScope(IEnumerable<string> names) {
        var frame = new Dictionary<string, FailurePathCatchScope?>(StringComparer.Ordinal);
        foreach (var name in names)
            frame[name] = null;
        _bindings.Push(frame);
    }

    public void PushCatchBinding(FailurePathCatchScope scope) {
        var frame = new Dictionary<string, FailurePathCatchScope?>(StringComparer.Ordinal);
        if (scope.Clause.VariableName is { Length: > 0 } name)
            frame[name] = scope;
        _bindings.Push(frame);
    }

    public void PopShadowScope() => _bindings.Pop();

    public FailurePathCatchScope? ResolveCatchBinding(string name) {
        foreach (var frame in _bindings) {
            if (frame.TryGetValue(name, out var scope))
                return scope;
        }
        return null;
    }

    public void AddCandidate(FailurePathMetadata metadata) => _ = TryAddCandidate(metadata);

    public bool TryAddCandidate(FailurePathMetadata metadata) {
        var key = new FailurePathCandidateKey(
            metadata.Node.Id, metadata.Kind, metadata.Site, metadata.Handler, metadata.Propagation,
            metadata.Crossing, metadata.Transaction, metadata.Caller?.Id);
        if (!_candidateKeys.Add(key))
            return false;
        (Candidates ?? throw new InvalidOperationException("The failure-path walk has no candidate list.")).Add(metadata);
        return true;
    }
}

internal readonly record struct FailurePathCandidateKey(
    NodeId Node, FailurePathKind Kind, string Site, FailureHandler? Handler, FailurePropagation Propagation,
    FailureCrossing? Crossing, FailureTransaction? Transaction, string? CallerId);

internal sealed record FailurePathCatchScope(
    CatchClause Clause, ITypeDefinition? ExceptionType, FailureHandler? Handler, FailurePathFlow? Flow);

internal sealed record FailurePathCatchClause(FailureHandler? Handler, FailurePathFlow Flow, bool Analyzable);

internal sealed record FailurePathCatchFrame(IReadOnlyList<FailurePathCatchClause> Clauses);

internal enum FailurePathExpressionPosition {
    None,
    Statement,
    Discard,
}

internal readonly record struct FailurePathObservation(
    IReadOnlyList<FailurePathCondition>? Paths,
    bool UnknownCallee,
    bool AlwaysRaises,
    bool Opaque) {
    public static FailurePathObservation None => default;
    public static FailurePathObservation OpaqueOnly { get; } = new([], false, false, true);

    public static FailurePathObservation ProvenRaises() => new([], false, true, false);

    public static FailurePathObservation UnknownEffect(string? callableId = null) =>
        new(callableId is null
                ? []
                : [new FailurePathCondition([new FailurePathConditionAtom(callableId, FailureCallableOutcome.ReturnsNormally)])],
            true, false, false);

    public bool Clears => Paths is not null && (Paths.Count == 0 || !Paths.Any(static condition => condition.Atoms.Count == 0));

    // Sequential composition: every clearing call on the path must hold for the path to complete normally.
    public static FailurePathObservation Or(FailurePathObservation left, FailurePathObservation right) {
        var leftPaths = left.Paths ?? [FailurePathCondition.True];
        var rightPaths = right.Paths ?? [FailurePathCondition.True];
        var paths = new List<FailurePathCondition>();
        foreach (var leftCondition in leftPaths)
            foreach (var rightCondition in rightPaths) {
                var atoms = new List<FailurePathConditionAtom>(leftCondition.Atoms.Count + rightCondition.Atoms.Count);
                atoms.AddRange(leftCondition.Atoms);
                atoms.AddRange(rightCondition.Atoms);
                AddCondition(paths, atoms);
            }
        return new(paths,
            left.UnknownCallee || right.UnknownCallee,
            left.AlwaysRaises || right.AlwaysRaises,
            left.Opaque || right.Opaque);
    }

    // Branching: either branch's normal completion path clears the handler.
    public static FailurePathObservation Intersect(FailurePathObservation left, FailurePathObservation right) {
        if (!left.Clears || !right.Clears)
            return None;
        var paths = new List<FailurePathCondition>(left.Paths!.Count + right.Paths!.Count);
        foreach (var condition in left.Paths)
            AddCondition(paths, condition.Atoms);
        foreach (var condition in right.Paths)
            AddCondition(paths, condition.Atoms);
        return new(paths,
            left.UnknownCallee || right.UnknownCallee,
            left.AlwaysRaises && right.AlwaysRaises,
            left.Opaque || right.Opaque);
    }

    private static void AddCondition(List<FailurePathCondition> conditions, IReadOnlyList<FailurePathConditionAtom> atoms) =>
        FailurePathConditionSet.Add(conditions, atoms);
}

internal readonly record struct FailurePathFlow(
    bool Fallthrough,
    FailurePathObservation FallthroughObs,
    bool ReturnVoid,
    bool ReturnValue,
    FailurePathObservation ReturnObs,
    bool ThrowRethrow,
    bool ThrowReplacement,
    bool Break = false,
    FailurePathObservation BreakObs = default,
    bool Continue = false,
    FailurePathObservation ContinueObs = default) {
    public static FailurePathFlow None => default;
    public static FailurePathFlow Normal => new(true, FailurePathObservation.None, false, false,
        FailurePathObservation.None, false, false);
    public static FailurePathFlow Rethrow => new(false, FailurePathObservation.None, false, false,
        FailurePathObservation.None, true, false);
    public static FailurePathFlow Replacement => new(false, FailurePathObservation.None, false, false,
        FailurePathObservation.None, false, true);
    public static FailurePathFlow BreakOnly => new(false, FailurePathObservation.None, false, false,
        FailurePathObservation.None, false, false, Break: true);
    public static FailurePathFlow ContinueOnly => new(false, FailurePathObservation.None, false, false,
        FailurePathObservation.None, false, false, Continue: true);

    public bool CanCompleteNormally => Fallthrough || ReturnVoid || ReturnValue;

    public FailurePathFlow WithNormalObservation(FailurePathObservation observation) => new(
        Fallthrough,
        Fallthrough ? FailurePathObservation.Or(FallthroughObs, observation) : FallthroughObs,
        ReturnVoid,
        ReturnValue,
        ReturnVoid || ReturnValue ? FailurePathObservation.Or(ReturnObs, observation) : ReturnObs,
        ThrowRethrow,
        ThrowReplacement,
        Break,
        BreakObs,
        Continue,
        ContinueObs);

    public static FailurePathFlow Union(FailurePathFlow left, FailurePathFlow right) {
        var fall = Alt(left.Fallthrough, left.FallthroughObs, right.Fallthrough, right.FallthroughObs);
        var returns = Alt(left.ReturnVoid || left.ReturnValue, left.ReturnObs,
            right.ReturnVoid || right.ReturnValue, right.ReturnObs);
        var breaks = Alt(left.Break, left.BreakObs, right.Break, right.BreakObs);
        var continues = Alt(left.Continue, left.ContinueObs, right.Continue, right.ContinueObs);
        return new FailurePathFlow(
            fall.Present,
            fall.Present ? fall.Obs : FailurePathObservation.None,
            left.ReturnVoid || right.ReturnVoid,
            left.ReturnValue || right.ReturnValue,
            returns.Present ? returns.Obs : FailurePathObservation.None,
            left.ThrowRethrow || right.ThrowRethrow,
            left.ThrowReplacement || right.ThrowReplacement,
            breaks.Present,
            breaks.Present ? breaks.Obs : FailurePathObservation.None,
            continues.Present,
            continues.Present ? continues.Obs : FailurePathObservation.None);
    }

    public static FailurePathFlow Then(FailurePathFlow first, FailurePathFlow second) {
        var fallthrough = first.Fallthrough && second.Fallthrough;
        var fallthroughObs = fallthrough
            ? FailurePathObservation.Or(first.FallthroughObs, second.FallthroughObs)
            : FailurePathObservation.None;
        var returnVoid = first.ReturnVoid || (first.Fallthrough && second.ReturnVoid);
        var returnValue = first.ReturnValue || (first.Fallthrough && second.ReturnValue);
        var firstReturns = first.ReturnVoid || first.ReturnValue;
        var secondReturns = first.Fallthrough && (second.ReturnVoid || second.ReturnValue);
        var returns = Alt(firstReturns, first.ReturnObs, secondReturns,
            secondReturns ? FailurePathObservation.Or(first.FallthroughObs, second.ReturnObs)
                : FailurePathObservation.None);
        var secondBreaks = first.Fallthrough && second.Break;
        var breaks = Alt(first.Break, first.BreakObs, secondBreaks,
            secondBreaks ? FailurePathObservation.Or(first.FallthroughObs, second.BreakObs)
                : FailurePathObservation.None);
        var secondContinues = first.Fallthrough && second.Continue;
        var continues = Alt(first.Continue, first.ContinueObs, secondContinues,
            secondContinues ? FailurePathObservation.Or(first.FallthroughObs, second.ContinueObs)
                : FailurePathObservation.None);
        return new FailurePathFlow(
            fallthrough,
            fallthroughObs,
            returnVoid,
            returnValue,
            returns.Present ? returns.Obs : FailurePathObservation.None,
            first.ThrowRethrow || (first.Fallthrough && second.ThrowRethrow),
            first.ThrowReplacement || (first.Fallthrough && second.ThrowReplacement),
            breaks.Present,
            breaks.Present ? breaks.Obs : FailurePathObservation.None,
            continues.Present,
            continues.Present ? continues.Obs : FailurePathObservation.None);
    }

    private static (bool Present, FailurePathObservation Obs) Alt(
        bool leftPresent, FailurePathObservation left, bool rightPresent, FailurePathObservation right) {
        if (!leftPresent)
            return (rightPresent, rightPresent ? right : FailurePathObservation.None);
        if (!rightPresent)
            return (true, left);
        return (true, FailurePathObservation.Intersect(left, right));
    }
}
