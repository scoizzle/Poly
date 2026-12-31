using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

internal sealed partial class FailurePathAnalyzer {
    private const string ExceptionOriginLostCode = "FLP0002";
    private const string UnobservedTaskCode = "FLP0003";
    private const string AsyncVoidCode = "FLP0004";

    private const string ExceptionOriginLostMessage =
        "Throwing the caught exception variable resets its stack trace; use a bare throw to rethrow the original exception.";

    private const string UnobservedTaskMessage =
        "The task returned by this expression is never observed; await it, return it, or store it so its failure is not lost.";

    private const string UnobservedTaskDiscardMessage =
        "The explicitly discarded task is never observed; an explicit discard hides a failure that cannot be awaited or inspected.";

    private const string AsyncVoidMessage =
        "An async void callable cannot be awaited and exceptions escape as unhandled failures; return Task or ValueTask instead.";

    partial void OnThrowStatement(AnalysisContext context, ThrowStatement node, FailurePathWalk walk) =>
        AnalyzeThrowOrigin(context, node, node.Operand ?? node.Exception, node.IsRethrow, walk);

    partial void OnThrowExpression(AnalysisContext context, ThrowExpression node, FailurePathWalk walk) =>
        AnalyzeThrowOrigin(context, node, node.Operand ?? node.Value, false, walk);

    private static void AnalyzeThrowOrigin(
        AnalysisContext context, Node siteNode, Node operand, bool isRethrow, FailurePathWalk walk) {
        if (isRethrow)
            return;
        var rules = context.TypeSystem.Rule<IFailurePathRules>();
        if (rules is null || !rules.Supports(FailurePathKind.ExceptionOriginLost))
            return;
        if (ResolveThrownVariable(context, operand) is not { } variable)
            return;
        var catchScope = walk.ResolveCatchBinding(variable.Name);
        if (catchScope is null)
            return;
        var handler = DescribeHandler(context, catchScope.Clause, rules, catchScope.ExceptionType,
            catchScope.Clause.Filter is not null, FailurePathFlow.Replacement);
        var metadata = new FailurePathMetadata(
            siteNode, FailurePathKind.ExceptionOriginLost, "csharp.throw.caught-variable",
            "csharp.exception-origin-lost", FailurePathSeverity.Warning, ExceptionOriginLostCode,
            ExceptionOriginLostMessage, handler, FailurePropagation.Escapes, new FailureCrossing(false),
            FailurePathTraits.None);
        RecordFinding(context, siteNode, walk, metadata);
    }

    private static Variable? ResolveThrownVariable(AnalysisContext context, Node operand) {
        while (true) {
            if (operand is NullForgiving forgiving) {
                operand = forgiving.Operand;
                continue;
            }
            if (operand is not TypeCast cast)
                break;
            var target = ResolvedType(context, cast) ?? ResolvedType(context, cast.TargetTypeReference);
            var source = ResolvedType(context, cast.Operand);
            if (target is null || source is null
                || !context.TypeSystem.IsAssignableWithoutConversion(target, source))
                return null;
            operand = cast.Operand;
        }
        return operand as Variable;
    }

    partial void OnAsyncNode(AnalysisContext context, Node node, FailurePathWalk walk) {
        var rules = context.TypeSystem.Rule<IFailurePathRules>();
        if (rules is null)
            return;
        if (rules.Supports(FailurePathKind.AsyncVoid))
            AnalyzeAsyncVoid(context, node, walk, rules);
        if (rules.Supports(FailurePathKind.UnobservedTask))
            AnalyzeUnobservedTask(context, node, walk, rules);
    }

    private static void AnalyzeAsyncVoid(
        AnalysisContext context, Node node, FailurePathWalk walk, IFailurePathRules rules) {
        string? site = null;
        switch (node) {
            case MethodDefinitionNode method when method.IsAsync:
                var returnType = ResolvedType(context, method.ReturnType) ?? ResolvedType(context, method);
                if (returnType is not null && rules.IsVoid(returnType))
                    site = "csharp.method.async-void";
                break;
            case Lambda lambda when lambda.IsAsync:
                if (IsAsyncVoidCallable(context, lambda, rules))
                    site = lambda.IsLocalFunction ? "csharp.local-function.async-void" : "csharp.lambda.async-void";
                break;
            default:
                break;
        }
        if (site is null)
            return;
        var metadata = new FailurePathMetadata(
            node, FailurePathKind.AsyncVoid, site, "csharp.async-failure", FailurePathSeverity.Hint,
            AsyncVoidCode, AsyncVoidMessage, Handler: null, FailurePropagation.Unobserved,
            new FailureCrossing(false), FailurePathTraits.None);
        RecordFinding(context, node, walk, metadata);
    }

    private static bool IsAsyncVoidCallable(AnalysisContext context, Lambda lambda, IFailurePathRules rules) {
        var resolved = ResolvedType(context, lambda);
        if (resolved is null)
            return false;
        if (lambda.IsLocalFunction)
            return rules.IsVoid(resolved);
        var invoke = resolved.Methods.FirstOrDefault(static method => method.Name == "Invoke" && !method.IsStatic);
        return invoke?.MemberTypeDefinition is { } returnType && rules.IsVoid(returnType);
    }

    private static void AnalyzeUnobservedTask(
        AnalysisContext context, Node node, FailurePathWalk walk, IFailurePathRules rules) {
        if (walk.Position is not (FailurePathExpressionPosition.Statement or FailurePathExpressionPosition.Discard))
            return;
        if (node is not (Poly.AbstractSyntax.Nodes.Expression or ExtensionNode))
            return;
        if (node is Assignment or Await or Lambda or Variable or Parameter)
            return;
        var type = ResolvedType(context, node) ?? context.GetResolvedMember(node)?.MemberTypeDefinition;
        if (type is null || rules.TaskLikeOf(type) == FailureTaskKind.None)
            return;
        var discard = walk.Position == FailurePathExpressionPosition.Discard;
        var metadata = new FailurePathMetadata(
            node, FailurePathKind.UnobservedTask,
            discard ? "csharp.task.explicit-discard" : "csharp.task.result-discarded",
            "csharp.async-failure", discard ? FailurePathSeverity.Hint : FailurePathSeverity.Warning,
            UnobservedTaskCode, discard ? UnobservedTaskDiscardMessage : UnobservedTaskMessage,
            Handler: null, FailurePropagation.Unobserved, new FailureCrossing(false), FailurePathTraits.None);
        RecordFinding(context, node, walk, metadata);
    }

    private static void RecordFinding(
        AnalysisContext context, Node node, FailurePathWalk walk, FailurePathMetadata metadata) {
        if (metadata.Caller is null)
            metadata = metadata with { Caller = walk.CurrentCallableId };
        if (!walk.TryAddCandidate(metadata))
            return;
        if (context.GetMetadata<FailurePathMetadata>(node) is null)
            context.SetMetadata(node, metadata);
        var severity = metadata.Severity switch {
            FailurePathSeverity.Information => DiagnosticSeverity.Information,
            FailurePathSeverity.Warning => DiagnosticSeverity.Warning,
            FailurePathSeverity.Hint => DiagnosticSeverity.Hint,
            _ => throw new InvalidOperationException("A failure-path severity is not mapped."),
        };
        if (walk.ReportedDiagnostics.Add((node.Id, metadata.Code)))
            context.ReportDiagnostic(node, severity, metadata.Message, metadata.Code);
    }
}
