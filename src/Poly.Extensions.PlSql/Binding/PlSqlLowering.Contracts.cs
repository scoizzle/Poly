using Poly.Interpretation.Contracts;

using Poly.Extensions.PlSql.Syntax;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>Records the <c>%TYPE</c> declarations the shared contract-field pass reports.</summary>
internal sealed partial class PlSqlLowering {
    private void EmitVariableContract(PlSqlVariableSymbol variable) {
        if (variable.TypeReference is not PlSqlAnchoredType { IsRowType: false } anchored)
            return;
        AddContractField(variable.Scope, ContractFieldRole.Variable, variable.Name, variable.Scope.Member,
            variable.DeclarationRange ?? anchored.Range, anchored, explicitNotNull: variable.IsNotNull);
    }

    private void EmitRecordFieldContract(PlSqlTypeSymbol symbol, PlSqlField field) {
        if (field.Type is not PlSqlAnchoredType { IsRowType: false } anchored)
            return;
        var prefix = string.IsNullOrEmpty(symbol.Scope.Member) ? symbol.Name : $"{symbol.Scope.Member}.{symbol.Name}";
        AddContractField(symbol.Scope, ContractFieldRole.RecordField, field.Name.Folded, prefix,
            field.Range, anchored, explicitNotNull: field.IsNotNull);
    }

    private void EmitParameterContract(PlSqlScope scope, string? prefix, PlSqlVariableSymbol variable) {
        if (variable.TypeReference is not PlSqlAnchoredType { IsRowType: false } anchored)
            return;
        AddContractField(scope, ContractFieldRole.Parameter, variable.Name, prefix,
            variable.DeclarationRange ?? anchored.Range, anchored);
    }

    private void EmitReturnContract(PlSqlScope scope, string? prefix, PlSqlAnchoredType anchored) =>
        AddContractField(scope, ContractFieldRole.Return, "RETURN", prefix, anchored.Range, anchored);

    private void AddContractField(
        PlSqlScope scope, ContractFieldRole role, string name, string? prefix, TokenRange range,
        PlSqlAnchoredType anchored, bool explicitNotNull = false) {
        var resolved = Resolve(anchored, scope);
        if (resolved is PlSqlUnresolved)
            return;
        var identity = string.IsNullOrEmpty(prefix) ? name : $"{prefix}.{name}";
        var container = string.IsNullOrEmpty(prefix) ? null : prefix;
        var column = ColumnOfAnchor(anchored, scope);
        var stamped = resolved is OracleType oracle ? OracleContractFieldMapping.Normalize(oracle, _session) : resolved;
        var node = new PlSqlContractFieldNode(
            scope.Document.Path, role, name, identity, container, identity, column, anchored.Anchor.Folded, explicitNotNull) {
            Location = LocationOf(scope.Document, range),
        };
        _contractNodes.Add(node);
        _types.Add((node, stamped));
    }

    private ContractColumnRef? ColumnOfAnchor(PlSqlAnchoredType anchored, PlSqlScope scope) {
        if (anchored.IsRowType)
            return null;
        var parts = anchored.Anchor.Parts;
        var reference = FindInScopes(parts, scope);
        if (reference is { Symbols: [], IsHidden: false })
            reference = FindOutside(parts, scope);
        if (reference is not { Symbols: [], IsHidden: false })
            return null;
        var count = parts.Length - 1;
        if (count is not (1 or 2))
            return null;
        if (_packages.Exists(package => package.Name == parts[0].Folded
            || (count == 2 && package.Name == parts[1].Folded && (package.Schema is null || package.Schema == parts[0].Folded))))
            return null;
        if (_schema.Find(count == 2 ? parts[0].Folded : null, parts[count - 1].Folded) is not { } table)
            return null;
        if (table.Find(parts[^1].Folded) is not { } column)
            return null;
        return new ContractColumnRef(table.Owner, table.Name, column.Name);
    }
}
