using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.PlSql.Schema;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>Publishes neutral nullability and predicate-context facts for the shared post-lowering analysis.</summary>
internal sealed partial class PlSqlLowering {
    private readonly List<(Node Node, IAnalysisMetadata Metadata)> _facts = [];

    private Node MarkPredicate(Node node, PredicateContextKind kind) {
        _facts.Add((node, new PredicateContextMetadata(kind)));
        return node;
    }

    private void MarkFailureSite(Node node, TokenRange range, PlSqlScope scope, string kind = "comparison") =>
        _failureSites[node.Id] = new(kind, scope.Document.SpanOf(range), scope.Member);

    private static ValueNullability NullabilityOfOperand(PlSqlOperand operand) =>
        operand.Nullability ?? (operand.IsNull ? ValueNullability.Nullable : operand.IsNeverNull ? ValueNullability.NotNull : ValueNullability.Unknown);

    private void PublishNullabilityFacts() {
        var operandByNode = new Dictionary<NodeId, PlSqlOperand>();
        foreach (var operand in _operands)
            operandByNode[operand.Node.Id] = operand;
        var memberByNode = new Dictionary<NodeId, ITypeMember>();
        foreach (var (node, member) in _members)
            memberByNode[node.Id] = member;
        var memo = new Dictionary<NodeId, ValueNullabilityMetadata>();
        foreach (var operand in _operands) {
            if (For(operand.Node) is { } fact)
                _facts.Add((operand.Node, fact));
        }

        ValueNullabilityMetadata? For(Node node) {
            if (memo.TryGetValue(node.Id, out var cached))
                return cached;
            operandByNode.TryGetValue(node.Id, out var operand);
            if (operand?.Nullability is { } explicitNullability)
                return memo[node.Id] = new(explicitNullability, operand.NullabilityOrigin);
            if (node is Constant constant)
                return memo[node.Id] = new(constant.Value is null ? ValueNullability.Nullable : ValueNullability.NotNull, ValueNullabilityOrigin.Value);
            if (operand is { IsNull: true })
                return memo[node.Id] = new(ValueNullability.Nullable, ValueNullabilityOrigin.Value);
            if (node is Invoke invoke && memberByNode.TryGetValue(invoke.Id, out var member)
                && member is OracleRoutine { Name: "NVL" or "COALESCE" or "DECODE" })
                return memo[node.Id] = new(ValueNullability.NotNull, ValueNullabilityOrigin.NullHandled);

            // A conditional's condition does not decide the result's nullability; only its arms do.
            var children = node is Conditional conditional
                ? new[] { conditional.IfTrue, conditional.IfFalse }
                : node.Children.ToArray();
            ValueNullability result;
            if (children.Length == 0)
                result = operand?.IsNeverNull == true ? ValueNullability.NotNull : ValueNullability.Unknown;
            else {
                var facts = children.Select(For).ToList();
                if (facts.Any(static fact => fact?.Nullability == ValueNullability.Nullable))
                    result = ValueNullability.Nullable;
                else if (facts.All(static fact => fact?.Nullability == ValueNullability.NotNull))
                    result = ValueNullability.NotNull;
                else
                    result = ValueNullability.Unknown;
                if (result == ValueNullability.Unknown && operand?.IsNeverNull == true)
                    result = ValueNullability.NotNull;
            }
            return memo[node.Id] = new(result, ValueNullabilityOrigin.Value);
        }
    }

    private void NoteVariableAnchorNullability(PlSqlVariableSymbol variable, PlSqlAnchoredType anchored) {
        if (variable.Nullability is not null)
            return;
        if (SchemaColumnOfAnchor(anchored, variable.Scope) is not { Column: var column })
            return;
        var nullability = variable.IsNotNull
            ? ValueNullability.NotNull
            : column.Nullable switch {
                true => ValueNullability.Nullable,
                false => ValueNullability.NotNull,
                null => ValueNullability.Unknown,
            };
        variable.Nullability = nullability;
        variable.NullabilityOrigin = ValueNullabilityOrigin.ColumnVariable;
    }

    private (SchemaTable Table, SchemaColumn Column)? SchemaColumnOfAnchor(PlSqlAnchoredType anchored, PlSqlScope scope) {
        var parts = anchored.Anchor.Parts;
        var count = parts.Length - 1;
        if (count is not (1 or 2))
            return null;
        if (_packages.Exists(package => package.Name == parts[0].Folded
            || (count == 2 && package.Name == parts[1].Folded && (package.Schema is null || package.Schema == parts[0].Folded))))
            return null;
        if (_schema.Find(count == 2 ? parts[0].Folded : null, parts[count - 1].Folded) is not { } table)
            return null;
        return table.Find(parts[^1].Folded) is { } found ? (table, found) : null;
    }

    private static void TransferNullability(PlSqlOperand target, PlSqlOperand value) {
        if (target.Symbol is not { } symbol)
            return;
        var nullability = NullabilityOfOperand(value);
        if (nullability == ValueNullability.Unknown && value.Nullability is null)
            return;
        symbol.Nullability = nullability;
        symbol.NullabilityOrigin = value.NullabilityOrigin is ValueNullabilityOrigin.Column or ValueNullabilityOrigin.ColumnVariable
            ? ValueNullabilityOrigin.ColumnVariable
            : ValueNullabilityOrigin.Value;
    }
}
