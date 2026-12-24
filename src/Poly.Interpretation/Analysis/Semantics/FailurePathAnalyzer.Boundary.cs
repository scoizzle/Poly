using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.ConstantFolding;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

internal sealed partial class FailurePathAnalyzer {
    partial void OnBoundaryNode(AnalysisContext context, Node node, FailurePathWalk walk) {
        var rules = walk.Rules;
        if (rules is null)
            return;
        switch (node) {
            case Assignment { IsCompound: false } assignment:
                AnalyzeBoundaryAssignment(context, assignment, walk, rules);
                break;
            case Invoke invoke:
                AnalyzeBoundaryCall(context, invoke, invoke.Arguments, walk, rules);
                break;
            case New creation:
                AnalyzeBoundaryCall(context, creation, creation.Arguments, walk, rules);
                break;
            case TargetTypedNew creation:
                AnalyzeBoundaryCall(context, creation, creation.Arguments, walk, rules);
                break;
            default:
                break;
        }
    }

    private static void AnalyzeBoundaryAssignment(
        AnalysisContext context, Assignment assignment, FailurePathWalk walk, IFailurePathRules rules) {
        var member = context.GetResolvedMember(assignment.Destination)
            ?? context.GetResolvedMember(context.GetEffectiveNode(assignment.Destination));
        if (member is null)
            return;
        var sink = rules.BoundarySinkKindOf(member, null);
        if (sink == BoundarySinkKind.None)
            return;
        var (text, kind) = BoundaryText(context, assignment.Value, rules, sink);
        PublishBoundaryCandidate(context, assignment, member, null, sink, kind, text, argumentCount: 0, walk, rules);
    }

    private static void AnalyzeBoundaryCall(
        AnalysisContext context, Node call, IReadOnlyList<Node> arguments, FailurePathWalk walk, IFailurePathRules rules) {
        var effective = context.GetEffectiveNode(call);
        var member = context.GetResolvedMember(call) ?? context.GetResolvedMember(effective);
        if (member is null)
            return;
        for (var index = 0; index < arguments.Count; index++) {
            var sink = rules.BoundarySinkKindOf(member, index);
            if (sink == BoundarySinkKind.None)
                continue;
            var (text, kind) = BoundaryText(context, arguments[index], rules, sink);
            PublishBoundaryCandidate(context, call, member, index, sink, kind, text, arguments.Count, walk, rules);
            return;
        }
    }

    private static (string? Text, BoundaryCommandKind Kind) BoundaryText(
        AnalysisContext context, Node argument, IFailurePathRules rules, BoundarySinkKind sink) {
        var effective = context.GetEffectiveNode(argument);
        var found = false;
        object? value = null;
        if (effective is Constant constant) {
            found = true;
            value = constant.Value;
        }
        else if (argument is Constant direct) {
            found = true;
            value = direct.Value;
        }
        else if (context.GetMetadata<ConstantValueMetadata>(argument) is { } metadata) {
            found = true;
            value = metadata.Value;
        }
        else if (!ReferenceEquals(effective, argument)
            && context.GetMetadata<ConstantValueMetadata>(effective) is { } effectiveMetadata) {
            found = true;
            value = effectiveMetadata.Value;
        }
        if (found && value is string text) {
            var kind = sink == BoundarySinkKind.StoredProcedureName
                ? BoundaryCommandKind.ProcedureName : BoundaryCommandKind.SqlText;
            return (text, kind);
        }
        // A missing compiler constant (a local, a call or an interpolated argument) is dynamic: never guessed.
        return (null, BoundaryCommandKind.Dynamic);
    }

    private static void PublishBoundaryCandidate(
        AnalysisContext context, Node node, ITypeMember member, int? argumentIndex, BoundarySinkKind sink,
        BoundaryCommandKind commandKind, string? commandText, int argumentCount, FailurePathWalk walk,
        IFailurePathRules rules) {
        var awaited = false;
        var returned = false;
        MethodDefinitionNode? enclosingMethod = null;
        Lambda? enclosingLambda = null;
        foreach (var ancestor in walk.Ancestors) {
            switch (ancestor) {
                case Await:
                    awaited = true;
                    break;
                case Return:
                    returned = true;
                    break;
                case MethodDefinitionNode method when enclosingMethod is null:
                    enclosingMethod = method;
                    break;
                case Lambda lambda when enclosingLambda is null && enclosingMethod is null:
                    enclosingLambda = lambda;
                    break;
            }
        }
        var asyncVoid = enclosingMethod is not null
            ? enclosingMethod.IsAsync && RulesVoid(context, enclosingMethod, rules)
            : enclosingLambda is not null && enclosingLambda.IsAsync && IsAsyncVoidCallable(context, enclosingLambda, rules);
        var type = ResolvedType(context, node) ?? member.MemberTypeDefinition;
        var discarded = !awaited && !returned
            && (walk.Position is FailurePathExpressionPosition.Statement or FailurePathExpressionPosition.Discard)
            && type is not null && rules.TaskLikeOf(type) != FailureTaskKind.None;
        var catchContext = walk.CurrentCatch is { } scope
            ? (CatchContextOf(scope), scope.Handler)
            : walk.EnclosingCatch;
        var caller = walk.CurrentCallableId;
        var memberName = caller?.QualifiedName ?? walk.Member ?? "global";
        var metadata = new BoundaryCandidateMetadata(
            node, BoundarySite(rules.Language, sink), memberName, sink, commandKind, commandText, argumentCount,
            awaited, returned, discarded, asyncVoid, catchContext.Item1, catchContext.Item2) {
            Caller = caller,
        };
        walk.BoundaryCandidates.Add(metadata);
        if (context.GetMetadata<BoundaryCandidateMetadata>(node) is null)
            context.SetMetadata(node, metadata);
    }

    private static bool RulesVoid(AnalysisContext context, MethodDefinitionNode method, IFailurePathRules rules) {
        var returnType = ResolvedType(context, method.ReturnType) ?? ResolvedType(context, method);
        return returnType is not null && rules.IsVoid(returnType);
    }

    private static BoundaryCatchContext CatchContextOf(FailurePathCatchScope scope) {
        if (scope.Handler is not { } handler)
            return BoundaryCatchContext.None;
        return handler.Outcome switch {
            FailureHandlerOutcome.ReturnsNormally or FailureHandlerOutcome.ReturnsValue => BoundaryCatchContext.Swallows,
            FailureHandlerOutcome.ReRaises => BoundaryCatchContext.Rethrows,
            FailureHandlerOutcome.ThrowsReplacement => BoundaryCatchContext.ThrowsReplacement,
            _ => BoundaryCatchContext.Unknown,
        };
    }

    private static string BoundarySite(string language, BoundarySinkKind sink) => sink switch {
        BoundarySinkKind.DbCommandText => $"{language}.boundary.dbcommand-text",
        BoundarySinkKind.StoredProcedureName => $"{language}.boundary.stored-procedure",
        BoundarySinkKind.OracleCommandConstructor => $"{language}.boundary.oracle-command",
        BoundarySinkKind.DapperSql => $"{language}.boundary.dapper",
        BoundarySinkKind.EntityFrameworkSql => $"{language}.boundary.entity-framework",
        BoundarySinkKind.None => $"{language}.boundary.none",
        _ => $"{language}.boundary.other",
    };
}
