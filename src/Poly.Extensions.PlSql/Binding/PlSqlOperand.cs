using System.Collections.Immutable;

using Poly.AbstractSyntax;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>
/// A lowered expression: its node, the source it stands for and its Oracle type. The type can still change when the
/// expression meets its target, because a literal is judged by its value.
/// </summary>
internal sealed class PlSqlOperand(Node node, ITypeDefinition? type, PlSqlScope scope, TokenRange range) {
    public Node Node { get; } = node;

    /// <summary>Null for a NULL literal; <see cref="PlSqlUnresolved"/> when a ledger entry says why it is not known.</summary>
    public ITypeDefinition? Type { get; set; } = type;
    public PlSqlScope Scope { get; } = scope;
    public TokenRange Range { get; } = range;

    public bool IsNull { get; init; }
    /// <summary>The value of a number (<see cref="PlSqlNumber"/>) or text (string) literal whose type its target can still decide.</summary>
    public object? Literal { get; init; }
    /// <summary>Its value or its type says that it is never NULL.</summary>
    public bool IsNeverNull { get => field || Type is OracleType { NotNull: true }; init; }
    /// <summary>What the front end knows of its nullability, when that is more than its type says.</summary>
    public ValueNullability? Nullability { get; init; }
    /// <summary>Where the nullability fact comes from.</summary>
    public ValueNullabilityOrigin NullabilityOrigin { get; init; } = ValueNullabilityOrigin.Value;
    /// <summary>The variable this operand names, when it is one.</summary>
    public PlSqlVariableSymbol? Symbol { get; init; }
    /// <summary>The entry that explains an unresolved type is at a declaration, not at or inside this expression.</summary>
    public bool IsExplainedElsewhere { get; init; }
    /// <summary>Something an OUT argument can be copied to.</summary>
    public bool IsTarget { get; init; }
    /// <summary>It is a column of a SQL statement's tables and nothing more.</summary>
    public bool IsColumn { get; init; }
    /// <summary>What a cursor's row calls it when it is selected without an alias: a column's or pseudo-column's name.</summary>
    public string? ColumnName { get; init; }
    /// <summary>It is an operand of several comparisons, so none of them decides its type.</summary>
    public bool IsShared { get; set; }
    /// <summary>The values a CASE expression chooses from.</summary>
    public ImmutableArray<PlSqlOperand> Results { get; init; } = [];
    /// <summary>Other nodes of this same expression; they have its type.</summary>
    public ImmutableArray<PlSqlOperand> Joins { get; init; } = [];
    public int Depth { get; init; }

    public bool IsUnresolved => Type is PlSqlUnresolved;
}
