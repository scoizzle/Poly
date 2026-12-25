using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>
/// The contributed PL/SQL pass over the shared tree. It reads the shared metadata the binder stamped (resolved types and
/// members) and the shared conversion-site map, and states each pair that neither converts nor is assignable. It adds no
/// metadata of its own: the shared conversion pass records what converts and this pass only completes the ledger where it
/// records nothing.
/// </summary>
internal sealed class PlSqlConversionAnalyzer(
    IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> sites,
    IReadOnlySet<(SourceSpan Span, string Code)> reported,
    IReadOnlyList<PlSqlDeferredReport> deferred,
    List<CoverageLedgerEntry> ledger) : INodeAnalyzer {
    public const string Id = "PlSqlConversion";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        var seen = new HashSet<(SourceSpan Span, string Code)>(reported);
        Walk(context, node, returnTarget: null, seen);
        // A lowering report that followed a conversion site on the value (an OUT argument that is not a variable) is
        // added after the conversion check, so the same ordering as lowering reports it only when no conversion entry
        // at that span already states the reason.
        var covered = ledger.Where(static entry => entry.Span is not null)
            .Select(static entry => (entry.Span!, entry.Code)).ToHashSet();
        foreach (var pending in deferred) {
            if (!covered.Add((pending.Span, pending.Reason.Code)))
                continue;
            ledger.Add(new(pending.Reason.Kind, pending.Reason.Construct, pending.Reason.Code, pending.Span.Document, pending.Span, pending.Member));
        }
    }

    private void Walk(AnalysisContext context, Node node, ITypeDefinition? returnTarget, HashSet<(SourceSpan Span, string Code)> seen) {
        ExecutionStack.Ensure();
        CheckCondition(context, node, seen);
        switch (node) {
            case MethodDefinitionNode method:
                var methodReturn = ResolvedType(context, method.ReturnType);
                foreach (var parameter in method.Parameters ?? [])
                    Walk(context, parameter, methodReturn, seen);
                if (method.Body is not null)
                    Walk(context, method.Body, methodReturn, seen);
                return;
            case Parameter parameter:
                if (parameter.DefaultValue is { } defaultValue) {
                    Check(context, parameter.Id, true, defaultValue, ResolvedType(context, parameter), seen);
                    Walk(context, defaultValue, returnTarget, seen);
                }
                return;
            case FieldDefinitionNode field:
                if (field.DefaultValue is { } fieldDefault) {
                    Check(context, field.Id, true, fieldDefault, ResolvedType(context, field.FieldType), seen);
                    Walk(context, fieldDefault, returnTarget, seen);
                }
                return;
            case Return returned:
                if (returned.Value is { } value) {
                    Check(context, returned.Id, true, value, returnTarget, seen);
                    Walk(context, value, returnTarget, seen);
                }
                return;
            case TypeCast cast:
                Check(context, cast.Id, false, cast.Operand,
                    ResolvedType(context, cast.TargetTypeReference) ?? ResolvedType(context, cast), seen);
                Walk(context, cast.Operand, returnTarget, seen);
                return;
            case Assignment assignment:
                Check(context, assignment.Id, true, assignment.Value, ResolvedType(context, assignment.Destination), seen);
                Walk(context, assignment.Destination, returnTarget, seen);
                Walk(context, assignment.Value, returnTarget, seen);
                return;
            case Invoke invoke:
                if (context.GetResolvedMember(invoke) is ITypeMethod methodMember)
                    CheckArguments(context, invoke.Arguments, methodMember.Parameters, seen);
                Walk(context, invoke.Delegate, returnTarget, seen);
                foreach (var argument in invoke.Arguments)
                    Walk(context, argument, returnTarget, seen);
                return;
            case IndexAccess index:
                if (context.GetResolvedMember(index) is ITypeProperty property)
                    CheckArguments(context, index.Arguments, property.Parameters, seen);
                Walk(context, index.Value, returnTarget, seen);
                foreach (var argument in index.Arguments)
                    Walk(context, argument, returnTarget, seen);
                return;
            case Conditional conditional:
                var conditionalType = ResolvedType(context, conditional);
                Check(context, conditional.IfTrue.Id, true, conditional.IfTrue, conditionalType, seen);
                Check(context, conditional.IfFalse.Id, true, conditional.IfFalse, conditionalType, seen);
                Walk(context, conditional.Condition, returnTarget, seen);
                Walk(context, conditional.IfTrue, returnTarget, seen);
                Walk(context, conditional.IfFalse, returnTarget, seen);
                return;
            case UnaryMinus unary:
                if (OperandType(context, unary.Operand) is { } operandType
                    && context.TypeSystem.Operator(OperatorKind.UnaryMinus, operandType, null) is { } unaryOperator
                    && unaryOperator.Parameters.FirstOrDefault()?.ParameterTypeDefinition is { } unaryParameter)
                    Check(context, unary.Operand.Id, true, unary.Operand, unaryParameter, seen);
                Walk(context, unary.Operand, returnTarget, seen);
                return;
            case BinaryOperation binary when KindOf(binary) is { } kind:
                var leftType = OperandType(context, binary.LeftHandValue);
                var rightType = OperandType(context, binary.RightHandValue);
                if (leftType is not null && rightType is not null
                    && context.TypeSystem.Operator(kind, leftType, rightType) is { } binaryOperator
                    && binaryOperator.Parameters.ToArray() is var parameters
                    && parameters.Length >= 2) {
                    Check(context, binary.LeftHandValue.Id, true, binary.LeftHandValue, parameters[0].ParameterTypeDefinition, seen);
                    Check(context, binary.RightHandValue.Id, true, binary.RightHandValue, parameters[1].ParameterTypeDefinition, seen);
                }
                Walk(context, binary.LeftHandValue, returnTarget, seen);
                Walk(context, binary.RightHandValue, returnTarget, seen);
                return;
            default:
                foreach (var child in node.Children)
                    Walk(context, child, returnTarget, seen);
                return;
        }
    }

    private void CheckArguments(
        AnalysisContext context, IReadOnlyList<Node> arguments, IEnumerable<IParameter> parameters,
        HashSet<(SourceSpan Span, string Code)> seen) {
        var parameterList = parameters.ToList();
        for (var i = 0; i < arguments.Count && i < parameterList.Count; i++)
            Check(context, arguments[i].Id, true, arguments[i], parameterList[i].ParameterTypeDefinition, seen);
    }

    internal const string ConditionSite = "condition";

    private void CheckCondition(AnalysisContext context, Node node, HashSet<(SourceSpan Span, string Code)> seen) {
        if (!sites.TryGetValue((node.Id, true), out var site) || site.Name != ConditionSite)
            return;
        if (context.TypeSystem.Bind("BOOLEAN") is { } boolean)
            CheckPair(context, node, boolean, site, seen);
    }

    private void Check(
        AnalysisContext context, NodeId key, bool isImplicit, Node source, ITypeDefinition? target,
        HashSet<(SourceSpan Span, string Code)> seen) {
        if (target is null)
            return;
        if (!sites.TryGetValue((key, isImplicit), out var site))
            return;
        CheckPair(context, source, target, site, seen);
    }

    private void CheckPair(
        AnalysisContext context, Node sourceNode, ITypeDefinition target, ConversionSite site,
        HashSet<(SourceSpan Span, string Code)> seen) {
        var source = ResolvedType(context, sourceNode);
        if (source is null || source is PlSqlUnresolved || target is PlSqlUnresolved)
            return;
        if (context.TypeSystem.IsAssignableWithoutConversion(target, source)
            || context.TypeSystem.Conversion(source, target) is not null
            // Any cursor variable can hold what a weak one does, and the other way round.
            || (source is PlSqlCursorType from && target is PlSqlCursorType to
                && (from.Row is null || to.Row is null || ReferenceEquals(from.Row, to.Row))))
            return;
        var construct = site.Name == ConversionSites.Cast ? "CAST" : site.Name;
        var reason = source is OracleType one && target is OracleType other && OracleContested.Conversion(one, other)
            ? PlSqlReason.ContestedConversion(construct)
            : PlSqlReason.NoConversion(construct);
        if (!seen.Add((site.Span, reason.Code)))
            return;
        ledger.Add(new(reason.Kind, reason.Construct, reason.Code, site.Span.Document, site.Span, site.Member));
    }

    private static ITypeDefinition? ResolvedType(AnalysisContext context, Node? node) {
        if (node is null)
            return null;
        return context.GetResolvedType(node)
            ?? context.GetResolvedType(context.GetEffectiveNode(node));
    }

    private static ITypeDefinition? OperandType(AnalysisContext context, Node node) {
        if (ResolvedType(context, node) is not { } type)
            return null;
        return context.TypeSystem.NullableOf(type) ?? type;
    }

    private static OperatorKind? KindOf(BinaryOperation binary) => binary switch {
        Add => OperatorKind.Add,
        Subtract => OperatorKind.Subtract,
        Multiply => OperatorKind.Multiply,
        Divide => OperatorKind.Divide,
        Modulo => OperatorKind.Modulo,
        BitwiseAnd => OperatorKind.BitwiseAnd,
        BitwiseOr => OperatorKind.BitwiseOr,
        BitwiseXor => OperatorKind.BitwiseXor,
        ShiftLeft => OperatorKind.ShiftLeft,
        ShiftRight => OperatorKind.ShiftRight,
        Equal => OperatorKind.Equal,
        NotEqual => OperatorKind.NotEqual,
        LessThan => OperatorKind.LessThan,
        LessThanOrEqual => OperatorKind.LessThanOrEqual,
        GreaterThan => OperatorKind.GreaterThan,
        GreaterThanOrEqual => OperatorKind.GreaterThanOrEqual,
        _ => null,
    };
}
