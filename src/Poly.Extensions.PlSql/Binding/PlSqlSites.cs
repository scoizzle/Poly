using Poly.Extensions.PlSql.Syntax;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>The sites PL/SQL adds to <see cref="Poly.Extensions.Ingestion.ConversionSites"/>.</summary>
internal static class PlSqlSites {
    /// <summary>The copy of an OUT or IN OUT parameter back into its argument: from the parameter's type to the argument's.</summary>
    public const string OutArgument = "out-argument";
    /// <summary>A selected, fetched or returned value to the variable after INTO, or to the row that a cursor's RETURN states.</summary>
    public const string SqlInto = "sql-into";
    /// <summary>A value to the column UPDATE sets.</summary>
    public const string SqlSet = "sql-set";
    /// <summary>A value to the column INSERT fills.</summary>
    public const string SqlInsertValue = "sql-insert-value";
    /// <summary>A column of the statement's tables that itself converts in WHERE, ON or HAVING, so that an index on it is of no use.</summary>
    public const string SqlPredicateColumn = "sql-predicate-column";
    /// <summary>Any other operand that converts there, an expression over a column too.</summary>
    public const string SqlPredicateValue = "sql-predicate-value";
}

/// <summary>Where a node's conversion happens, which the shared pass does not record.</summary>
internal sealed record PlSqlSite(string Name, PlSqlDocument Document, TokenRange Range, string? Member);
