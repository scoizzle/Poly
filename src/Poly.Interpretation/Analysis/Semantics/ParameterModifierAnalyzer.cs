using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>
/// Validates the parameter and argument modifiers the C# surface reads, and proves an
/// <c>out</c> parameter is assigned on every normal exit (CS0177).
/// </summary>
internal sealed class ParameterModifierAnalyzer : INodeAnalyzer {
    public const string Id = "ParameterModifiers";
    public const string DiagnosticCode = "ParameterModifier";
    public const string OutAssignmentCode = "CS0177";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        switch (node) {
            case Parameter parameter:
                ValidateParameterModifier(context, parameter);
                break;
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
        }
        this.AnalyzeChildren(context, node);
    }

    internal static ParameterModifier EffectiveModifier(Parameter parameter) => parameter.Modifier switch {
        ParameterModifier.None when parameter.IsOut => ParameterModifier.Out,
        ParameterModifier.None when parameter.IsParams => ParameterModifier.Params,
        var modifier => modifier,
    };

    internal static ParameterModifier EffectiveModifier(Variable variable) => variable.Modifier switch {
        ParameterModifier.None when variable.IsOut => ParameterModifier.Out,
        var modifier => modifier,
    };

    private static bool IsRefused(ParameterModifier modifier) => modifier is
        ParameterModifier.Ref or ParameterModifier.In or ParameterModifier.RefReadonly
        or ParameterModifier.Scoped or ParameterModifier.This;

    private static string ModifierText(ParameterModifier modifier) => modifier switch {
        ParameterModifier.Ref => "ref",
        ParameterModifier.In => "in",
        ParameterModifier.RefReadonly => "ref readonly",
        ParameterModifier.Scoped => "scoped",
        ParameterModifier.This => "this",
        _ => modifier.ToString().ToLowerInvariant(),
    };

    private static void ValidateParameterModifier(AnalysisContext context, Parameter parameter) {
        if (parameter.IsOut && parameter.IsParams)
            context.ReportError(parameter,
                $"parameter '{parameter.Name}' cannot be both out and params.", DiagnosticCode);
        var modifier = EffectiveModifier(parameter);
        if (IsRefused(modifier))
            context.ReportError(parameter,
                $"'{ModifierText(modifier)}' parameters are not supported by the exported C# subset.", DiagnosticCode);
    }

    private static void ValidateParameterList(
        AnalysisContext context, IReadOnlyList<Parameter>? parameters, string owner,
        bool allowOut, bool allowParams) {
        if (parameters is null)
            return;
        for (var i = 0; i < parameters.Count; i++) {
            var parameter = parameters[i];
            var modifier = EffectiveModifier(parameter);
            if (modifier == ParameterModifier.Out && !allowOut)
                context.ReportError(parameter,
                    $"out parameters are not supported on a {owner}.", DiagnosticCode);
            if (modifier == ParameterModifier.Params)
                ValidateParamsParameter(context, parameters, i, owner, allowParams);
            if (modifier == ParameterModifier.Out && parameter.DefaultValue is not null)
                context.ReportError(parameter,
                    $"out parameter '{parameter.Name}' cannot have a default value.", DiagnosticCode);
            if (parameter.DefaultValue is not null && parameter.IsParams)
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
        if (EffectiveModifier(parameter) is ParameterModifier.Out)
            context.ReportError(parameter,
                $"params parameter '{parameter.Name}' cannot also be out.", DiagnosticCode);
    }

    private static void ValidateArguments(AnalysisContext context, IReadOnlyList<Node> arguments) {
        for (var i = 0; i < arguments.Count; i++) {
            var argument = arguments[i];
            if (argument is Variable variable) {
                var modifier = EffectiveModifier(variable);
                if (IsRefused(modifier)) {
                    context.ReportError(variable,
                        $"'{ModifierText(modifier)}' arguments are not supported by the exported C# subset.", DiagnosticCode);
                    continue;
                }
                if (modifier == ParameterModifier.Params) {
                    context.ReportError(variable,
                        "params is a parameter modifier, not an argument modifier.", DiagnosticCode);
                    continue;
                }
            }
            else if (ContainsNestedOut(argument, out var outVariable)) {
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
            case Variable { Modifier: ParameterModifier.Out } variable:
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

    private static void ValidateOutAssignments(
        AnalysisContext context, IReadOnlyList<Parameter>? parameters, Node? body) {
        if (parameters is null || body is null)
            return;
        var outParameters = parameters.Where(parameter => EffectiveModifier(parameter) == ParameterModifier.Out).ToArray();
        if (outParameters.Length == 0)
            return;
        var reported = new HashSet<Parameter>(ReferenceEqualityComparer.Instance);
        var assigned = new HashSet<Parameter>(ReferenceEqualityComparer.Instance);
        var end = VisitStatement(context, body, assigned, outParameters, reported);
        if (end is not null)
            ReportMissing(context, outParameters, end, reported);
    }

    private static void ReportMissing(
        AnalysisContext context, IReadOnlyList<Parameter> outParameters,
        IReadOnlySet<Parameter> assigned, HashSet<Parameter> reported) {
        foreach (var parameter in outParameters) {
            if (!assigned.Contains(parameter) && reported.Add(parameter))
                context.ReportError(parameter,
                    $"The out parameter '{parameter.Name}' must be assigned to before control leaves the current method.",
                    OutAssignmentCode);
        }
    }

    private static HashSet<Parameter> Clone(HashSet<Parameter> state) =>
        new(state, ReferenceEqualityComparer.Instance);

    private static HashSet<Parameter>? Intersect(HashSet<Parameter>? left, HashSet<Parameter>? right) {
        if (left is null)
            return right is null ? null : Clone(right);
        if (right is null)
            return Clone(left);
        left.IntersectWith(right);
        return left;
    }

    private static HashSet<Parameter>? VisitStatement(
        AnalysisContext context, Node? node, HashSet<Parameter> assigned,
        IReadOnlyList<Parameter> outParameters, HashSet<Parameter> reported) {
        if (node is null)
            return assigned;
        switch (node) {
            case Block block: {
                    var state = assigned;
                    foreach (var statement in block.Nodes) {
                        var next = VisitStatement(context, statement, state, outParameters, reported);
                        if (next is null)
                            return null;
                        state = next;
                    }
                    return state;
                }
            case Return ret:
                VisitExpression(context, ret.Value, assigned);
                ReportMissing(context, outParameters, assigned, reported);
                return null;
            case ThrowStatement throwStatement:
                VisitExpression(context, throwStatement.Exception, assigned);
                return null;
            case IfStatement ifStatement: {
                    VisitExpression(context, ifStatement.Condition, assigned);
                    var thenState = VisitStatement(context, ifStatement.ThenBranch, Clone(assigned), outParameters, reported);
                    var elseState = ifStatement.ElseBranch is null
                        ? Clone(assigned)
                        : VisitStatement(context, ifStatement.ElseBranch, Clone(assigned), outParameters, reported);
                    return Intersect(thenState, elseState);
                }
            case WhileLoop whileLoop: {
                    VisitExpression(context, whileLoop.Condition, assigned);
                    var afterCondition = Clone(assigned);
                    _ = VisitStatement(context, whileLoop.Body, Clone(afterCondition), outParameters, reported);
                    return afterCondition;
                }
            case DoWhileLoop doWhile: {
                    var bodyState = VisitStatement(context, doWhile.Body, Clone(assigned), outParameters, reported);
                    if (bodyState is null)
                        return null;
                    VisitExpression(context, doWhile.Condition, bodyState);
                    return bodyState;
                }
            case ForLoop forLoop: {
                    VisitExpression(context, forLoop.Initializer, assigned);
                    var afterInit = Clone(assigned);
                    VisitExpression(context, forLoop.Condition, assigned);
                    var bodyState = VisitStatement(context, forLoop.Body, Clone(afterInit), outParameters, reported);
                    if (bodyState is not null)
                        VisitExpression(context, forLoop.Increment, bodyState);
                    return afterInit;
                }
            case ForEachLoop forEachLoop:
                VisitExpression(context, forEachLoop.Collection, assigned);
                _ = VisitStatement(context, forEachLoop.Body, Clone(assigned), outParameters, reported);
                return assigned;
            case SwitchStatement switchStatement: {
                    VisitExpression(context, switchStatement.Value, assigned);
                    HashSet<Parameter>? merged = null;
                    foreach (var switchCase in switchStatement.Cases) {
                        var exit = VisitStatement(context, switchCase.Body, Clone(assigned), outParameters, reported);
                        merged = Intersect(merged, exit);
                    }
                    if (switchStatement.DefaultCase is not null) {
                        var defaultExit = VisitStatement(context, switchStatement.DefaultCase, Clone(assigned), outParameters, reported);
                        merged = Intersect(merged, defaultExit);
                    }
                    else {
                        merged = Intersect(merged, Clone(assigned));
                    }
                    return merged;
                }
            case TryCatchFinally tryCatch: {
                    var tryExit = VisitStatement(context, tryCatch.TryBlock, Clone(assigned), outParameters, reported);
                    HashSet<Parameter>? merged = tryExit;
                    if (tryCatch.CatchClauses is not null) {
                        foreach (var clause in tryCatch.CatchClauses) {
                            var catchExit = VisitStatement(context, clause.Body, Clone(assigned), outParameters, reported);
                            merged = Intersect(merged, catchExit);
                        }
                    }
                    if (tryCatch.FinallyBlock is not null) {
                        if (merged is null)
                            return null;
                        return VisitStatement(context, tryCatch.FinallyBlock, merged, outParameters, reported);
                    }
                    return merged;
                }
            case UsingStatement usingStatement:
                VisitExpression(context, usingStatement.Resource, assigned);
                return VisitStatement(context, usingStatement.Body, assigned, outParameters, reported);
            case LabelDeclaration label:
                return VisitStatement(context, label.Statement, assigned, outParameters, reported);
            case BreakStatement or ContinueStatement or GotoStatement or YieldStatement or SuspendNode:
                return null;
            case Assignment or Invoke or New or NewArray or Await or ThrowExpression or Conditional or Coalesce
                or BinaryOperation or UnaryMinus or BitwiseNot or Not or NullForgiving or TypeCast or TypeAs
                or TypeIs or TypeOf or Constant or Variable or Parameter or Member or IndexAccess or ThisReference
                or InterpolatedString or Default:
                VisitExpression(context, node, assigned);
                return assigned;
            case Lambda or MethodDefinitionNode or ConstructorDefinitionNode:
                return assigned;
            default:
                foreach (var child in node.Children)
                    if (child is not null)
                        VisitExpression(context, child, assigned);
                return assigned;
        }
    }

    private static void VisitExpression(AnalysisContext context, Node? node, HashSet<Parameter> assigned) {
        if (node is null)
            return;
        switch (node) {
            case Assignment assignment:
                VisitExpression(context, assignment.Value, assigned);
                if (ResolveOutParameter(context, assignment.Destination) is { } assignedParameter)
                    assigned.Add(assignedParameter);
                else if (assignment.Destination is Member or IndexAccess)
                    VisitExpression(context, assignment.Destination, assigned);
                return;
            case Invoke invoke:
                VisitExpression(context, invoke.Delegate, assigned);
                var method = context.GetResolvedMember(invoke) as ITypeMethod;
                for (var i = 0; i < invoke.Arguments.Length; i++) {
                    var argument = invoke.Arguments[i];
                    bool isOutArgument = EffectiveModifierOfArgument(argument) == ParameterModifier.Out;
                    if (!isOutArgument) {
                        VisitExpression(context, argument, assigned);
                        continue;
                    }
                    if (method is not null && MethodInvocationSemanticResolver.IsOutParameter(method, i)
                        && ResolveOutParameter(context, argument) is { } outParameter)
                        assigned.Add(outParameter);
                }
                return;
            case Lambda:
                return;
            default:
                foreach (var child in node.Children)
                    if (child is not null)
                        VisitExpression(context, child, assigned);
                return;
        }
    }

    private static ParameterModifier EffectiveModifierOfArgument(Node argument) => argument switch {
        Variable variable => EffectiveModifier(variable),
        _ => ParameterModifier.None,
    };

    private static Parameter? ResolveOutParameter(AnalysisContext context, Node node) {
        Parameter? parameter = node switch {
            Parameter direct => direct,
            Variable variable => context.GetMetadata<VariableAnalysisMetadata>(variable)?.ParameterReferences.GetValueOrDefault(variable),
            _ => null,
        };
        return parameter is not null && EffectiveModifier(parameter) == ParameterModifier.Out ? parameter : null;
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
