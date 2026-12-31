using Poly.Extensions.PlSql.Schema;
using Poly.Extensions.PlSql.Syntax;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>A table a SQL statement names. <paramref name="definition"/> is null when no schema file says what its columns are,
/// which is in the ledger once for the statement.</summary>
internal sealed class PlSqlStatementTable(PlSqlQualifiedName written, PlSqlName? alias, SchemaTable? definition) {
    private readonly string _name = written.Parts[^1].Folded;
    private readonly string? _owner = written.Parts.Length > 1 ? written.Parts[^2].Folded : definition?.Owner;

    public SchemaTable? Definition { get; } = definition;
    /// <summary>What qualifies its columns: its alias, or its name when it has none.</summary>
    public string Qualifier => alias?.Folded ?? _name;
    /// <summary>An outer join may leave it without a row, and then every column is NULL.</summary>
    public bool IsOuter { get; set; }

    /// <summary>How many leading parts name this table, or 0. The rest start with a column.</summary>
    public int Qualifies(IReadOnlyList<PlSqlName> parts) =>
        parts.Count > 1 && parts[0].Folded == Qualifier ? 1
        : parts.Count > 2 && alias is null && parts[1].Folded == _name && (_owner is null || parts[0].Folded == _owner) ? 2 : 0;
}

/// <summary>The one column that JOIN … USING makes of a column of each table.</summary>
internal sealed record PlSqlMergedColumn(string Name, ITypeDefinition Type, bool IsNeverNull, IReadOnlyList<PlSqlStatementTable> Tables) {
    /// <summary>The USING has the entry that says why it has no type.</summary>
    public bool IsReported { get; init; }
}

/// <summary>What the names in a SQL statement or one of its queries can mean before PL/SQL's declarations. Without tables, as in VALUES, it only says that
/// the expression is SQL.</summary>
internal sealed class PlSqlStatementScope(IReadOnlyList<PlSqlStatementTable> tables) {
    /// <summary>The query around this one, whose tables a name can mean when this one's do not have it.</summary>
    public PlSqlStatementScope? Outer { get; init; }
    public static PlSqlStatementScope WithoutTables => new([]);

    public IReadOnlyList<PlSqlStatementTable> Tables { get; } = tables;
    public bool HasUnresolvedTable => Tables.Any(static table => table.Definition is null);
    /// <summary>All of them, but in an ON only the ones that are joined there.</summary>
    public IReadOnlyList<PlSqlStatementTable> Visible { get; set; } = tables;
    public List<PlSqlMergedColumn> Merged { get; } = [];
    /// <summary>The names the select list gives its expressions, where they can be used.</summary>
    public IReadOnlyList<(string Name, PlSqlOperand Value)> Aliases { get; set; } = [];
    /// <summary>In WHERE, ON and HAVING, where a conversion can keep an index from being used.</summary>
    public bool IsPredicate { get; set; }
    /// <summary>While lowering a JOIN ON / USING condition, outer-join null extension does not apply to its columns.</summary>
    public bool InJoinOn { get; set; }
}
