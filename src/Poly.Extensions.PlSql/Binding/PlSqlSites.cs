using Poly.Extensions.PlSql.Syntax;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>The sites PL/SQL adds to <see cref="Poly.Extensions.Ingestion.ConversionSites"/>.</summary>
internal static class PlSqlSites {
    /// <summary>The copy of an OUT or IN OUT parameter back into its argument: from the parameter's type to the argument's.</summary>
    public const string OutArgument = "out-argument";
}

/// <summary>Where a node's conversion happens, which the shared pass does not record.</summary>
internal sealed record PlSqlSite(string Name, PlSqlDocument Document, TokenRange Range, string? Member);
