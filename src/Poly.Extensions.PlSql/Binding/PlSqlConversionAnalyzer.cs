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
/// metadata of its own beyond its ledger entries: the shared conversion pass records what converts and this pass only
/// completes the ledger where it records nothing. It runs after the shared conversion pass, so it consumes that pass's
/// metadata instead of re-asking the type system.
/// </summary>
internal sealed class PlSqlConversionAnalyzer(
    IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> sites,
    IReadOnlySet<(SourceSpan Span, string Code)> reported,
    IReadOnlyList<PlSqlDeferredReport> deferred) : IPostConversionAnalyzer {
    public const string Id = "PlSqlConversion";
    internal const string ConditionSite = "condition";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        var run = new Run(context, sites, reported, deferred);
        run.Walk(node);
        var reachable = Reachable(node);
        var missing = sites.FirstOrDefault(key => reachable.Contains(key.Key.Node) && !run.Consumed.Contains(key.Key));
        if (missing.Key != default) {
            throw new InvalidOperationException(
                $"The PL/SQL conversion site '{missing.Value.Name}' on node '{missing.Key.Node}' (implicit: {missing.Key.IsImplicit}) was not checked.");
        }
        run.PublishDeferred();
        CoverageLedgerMetadata.Append(context, run.Entries);
    }

    private static HashSet<NodeId> Reachable(Node root) {
        var reachable = new HashSet<NodeId>();
        Visit(root);
        return reachable;

        void Visit(Node node) {
            ExecutionStack.Ensure();
            if (!reachable.Add(node.Id))
                return;
            foreach (var child in node.Children)
                Visit(child);
        }
    }

    private sealed class Run(
        AnalysisContext context,
        IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> sites,
        IReadOnlySet<(SourceSpan Span, string Code)> reported,
        IReadOnlyList<PlSqlDeferredReport> deferred) {
        private readonly HashSet<(SourceSpan Span, string Code)> _seen = [.. reported];
        private readonly Dictionary<NodeId, List<ConversionMetadata>> _conversions = RecordedConversions(context);

        public List<CoverageLedgerEntry> Entries { get; } = [];
        public HashSet<(NodeId Node, bool IsImplicit)> Consumed { get; } = [];

        public void PublishDeferred() {
            // A lowering report that followed a conversion site on the value (an OUT argument that is not a variable) is
            // added after the conversion check, so the same ordering as lowering reports it only when no conversion entry
            // at that span already states the reason.
            foreach (var pending in deferred) {
                if (!_seen.Add((pending.Span, pending.Reason.Code)))
                    continue;
                Entries.Add(new(pending.Reason.Kind, pending.Reason.Construct, pending.Reason.Code, pending.Span.Document, pending.Span, pending.Member));
            }
        }

        public void Walk(Node node) => Walk(node, returnTarget: null);

        private void Walk(Node node, ITypeDefinition? returnTarget) {
            ExecutionStack.Ensure();
            CheckCondition(node);
            switch (node) {
                case MethodDefinitionNode method:
                    var methodReturn = ResolvedType(context, method.ReturnType);
                    foreach (var parameter in method.Parameters ?? [])
                        Walk(parameter, methodReturn);
                    if (method.Body is not null)
                        Walk(method.Body, methodReturn);
                    return;
                case Parameter parameter:
                    if (parameter.DefaultValue is { } defaultValue) {
                        Check(parameter, true, defaultValue, ResolvedType(context, parameter));
                        Walk(defaultValue, returnTarget);
                    }
                    return;
                case FieldDefinitionNode field:
                    if (field.DefaultValue is { } fieldDefault) {
                        Check(field, true, fieldDefault, ResolvedType(context, field.FieldType));
                        Walk(fieldDefault, returnTarget);
                    }
                    return;
                case Return returned:
                    if (returned.Value is { } value) {
                        Check(returned, true, value, returnTarget);
                        Walk(value, returnTarget);
                    }
                    return;
                case TypeCast cast:
                    Check(cast, false, cast.Operand,
                        ResolvedType(context, cast.TargetTypeReference) ?? ResolvedType(context, cast));
                    Walk(cast.Operand, returnTarget);
                    return;
                case Assignment assignment:
                    Check(assignment, true, assignment.Value, ResolvedType(context, assignment.Destination));
                    Walk(assignment.Destination, returnTarget);
                    Walk(assignment.Value, returnTarget);
                    return;
                case Invoke invoke:
                    if (context.GetResolvedMember(invoke) is ITypeMethod methodMember)
                        CheckArguments(invoke.Arguments, methodMember.Parameters);
                    Walk(invoke.Delegate, returnTarget);
                    foreach (var argument in invoke.Arguments)
                        Walk(argument, returnTarget);
                    return;
                case IndexAccess index:
                    if (context.GetResolvedMember(index) is ITypeProperty property)
                        CheckArguments(index.Arguments, property.Parameters);
                    Walk(index.Value, returnTarget);
                    foreach (var argument in index.Arguments)
                        Walk(argument, returnTarget);
                    return;
                case Conditional conditional:
                    var conditionalType = ResolvedType(context, conditional);
                    Check(conditional.IfTrue, true, conditional.IfTrue, conditionalType);
                    Check(conditional.IfFalse, true, conditional.IfFalse, conditionalType);
                    Walk(conditional.Condition, returnTarget);
                    Walk(conditional.IfTrue, returnTarget);
                    Walk(conditional.IfFalse, returnTarget);
                    return;
                case UnaryMinus unary:
                    if (OperandType(context, unary.Operand) is { } operandType
                        && context.TypeSystem.Operator(OperatorKind.UnaryMinus, operandType, null) is { } unaryOperator
                        && unaryOperator.Parameters.FirstOrDefault()?.ParameterTypeDefinition is { } unaryParameter)
                        Check(unary.Operand, true, unary.Operand, unaryParameter);
                    Walk(unary.Operand, returnTarget);
                    return;
                case BinaryOperation binary when KindOf(binary) is { } kind:
                    var leftType = OperandType(context, binary.LeftHandValue);
                    var rightType = OperandType(context, binary.RightHandValue);
                    if (leftType is not null && rightType is not null
                        && context.TypeSystem.Operator(kind, leftType, rightType) is { } binaryOperator
                        && binaryOperator.Parameters.ToArray() is var parameters
                        && parameters.Length >= 2) {
                        Check(binary.LeftHandValue, true, binary.LeftHandValue, parameters[0].ParameterTypeDefinition);
                        Check(binary.RightHandValue, true, binary.RightHandValue, parameters[1].ParameterTypeDefinition);
                    }
                    Walk(binary.LeftHandValue, returnTarget);
                    Walk(binary.RightHandValue, returnTarget);
                    return;
                default:
                    foreach (var child in node.Children)
                        Walk(child, returnTarget);
                    return;
            }
        }

        private void CheckArguments(IReadOnlyList<Node> arguments, IEnumerable<IParameter> parameters) {
            var parameterList = parameters.ToList();
            for (var i = 0; i < arguments.Count && i < parameterList.Count; i++)
                Check(arguments[i], true, arguments[i], parameterList[i].ParameterTypeDefinition);
        }

        private void CheckCondition(Node node) {
            if (!sites.TryGetValue((node.Id, true), out var site) || site.Name != ConditionSite)
                return;
            Consumed.Add((node.Id, true));
            if (context.TypeSystem.Bind("BOOLEAN") is { } boolean)
                CheckPair(node, boolean, node, true, site);
        }

        private void Check(Node siteNode, bool isImplicit, Node source, ITypeDefinition? target) {
            if (!sites.TryGetValue((siteNode.Id, isImplicit), out var site))
                return;
            Consumed.Add((siteNode.Id, isImplicit));
            if (target is null)
                return;
            CheckPair(source, target, siteNode, isImplicit, site);
        }

        private void CheckPair(
            Node sourceNode, ITypeDefinition target, Node siteNode, bool isImplicit, ConversionSite site) {
            var source = ResolvedType(context, sourceNode);
            if (source is null || source is PlSqlUnresolved || target is PlSqlUnresolved)
                return;
            if (context.TypeSystem.IsSame(source, target)
                || HasRecordedConversion(siteNode, isImplicit, source, target)
                // Any cursor variable can hold what a weak one does, and the other way round.
                || (source is PlSqlCursorType from && target is PlSqlCursorType to
                    && (from.Row is null || to.Row is null || ReferenceEquals(from.Row, to.Row))))
                return;
            var construct = site.Name == ConversionSites.Cast ? "CAST" : site.Name;
            var reason = source is OracleType one && target is OracleType other && OracleContested.Conversion(one, other)
                ? PlSqlReason.ContestedConversion(construct)
                : PlSqlReason.NoConversion(construct);
            if (!_seen.Add((site.Span, reason.Code)))
                return;
            Entries.Add(new(reason.Kind, reason.Construct, reason.Code, site.Span.Document, site.Span, site.Member));
        }

        private bool HasRecordedConversion(Node siteNode, bool isImplicit, ITypeDefinition source, ITypeDefinition target) =>
            _conversions.TryGetValue(siteNode.Id, out var recorded)
            && recorded.Any(conversion =>
                conversion.IsImplicit == isImplicit
                && context.TypeSystem.IsSame(conversion.SourceType, source)
                && context.TypeSystem.IsSame(conversion.TargetType, target));

        private static Dictionary<NodeId, List<ConversionMetadata>> RecordedConversions(AnalysisContext context) {
            var byNode = new Dictionary<NodeId, List<ConversionMetadata>>();
            foreach (var conversion in context.GetConversions()) {
                Add(conversion.Node.Id, conversion);
                var effective = context.GetEffectiveNode(conversion.Node);
                if (effective.Id != conversion.Node.Id)
                    Add(effective.Id, conversion);
            }
            return byNode;

            void Add(NodeId id, ConversionMetadata conversion) {
                if (!byNode.TryGetValue(id, out var list))
                    byNode[id] = list = [];
                if (!list.Contains(conversion))
                    list.Add(conversion);
            }
        }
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
