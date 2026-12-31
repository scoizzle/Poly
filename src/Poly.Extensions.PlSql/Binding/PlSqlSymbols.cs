using Poly.AbstractSyntax;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>Something a scope declares. <paramref name="VisibleFrom"/> is the first token that can mean it: before a
/// declaration ends, its name still means an outer one.</summary>
internal closed class PlSqlSymbol(string name, PlSqlScope scope, int visibleFrom) {
    public string Name { get; } = name;
    public PlSqlScope Scope { get; } = scope;
    public int VisibleFrom { get; } = visibleFrom;
}

/// <summary>A type found at most once. Resolving it can lead back to itself (<c>a b%TYPE; b a%TYPE</c>).</summary>
internal sealed class PlSqlLazyType {
    public bool IsResolving { get; private set; }
    public ITypeDefinition? Value { get; init; }

    private ITypeDefinition? _resolved;

    /// <summary>Resolves it, or returns null when that is what is happening already.</summary>
    public ITypeDefinition? Resolve(Func<ITypeDefinition> resolve) {
        if ((Value ?? _resolved) is { } known)
            return known;
        if (IsResolving)
            return null;
        IsResolving = true;
        _resolved = resolve();
        IsResolving = false;
        return _resolved;
    }
}

/// <summary>A variable, constant, parameter or loop index. <c>Scope</c> is where its type is resolved: for a parameter, outside its
/// subprogram.</summary>
internal sealed class PlSqlVariableSymbol(string name, PlSqlScope scope, int visibleFrom, PlSqlTypeReference? type) : PlSqlSymbol(name, scope, visibleFrom) {
    /// <summary>Null when a statement declares it and <see cref="LazyType"/> is given.</summary>
    public PlSqlTypeReference? TypeReference { get; } = type;
    /// <summary>The declaration's own token range, for a contract fact anchored by it.</summary>
    public TokenRange? DeclarationRange { get; init; }
    public PlSqlLazyType LazyType { get; init; } = new();
    public bool IsNotNull { get; init; }
    public bool IsConstant { get; init; }
    /// <summary>A parameter: it takes no length, precision or scale from its type.</summary>
    public bool IsFormal { get; init; }
    /// <summary>It never holds NULL although its type does not say so: a loop's index.</summary>
    public bool IsNeverNull { get; init; }
    /// <summary>Nullability learned from a schema column anchor or a fetch, when known.</summary>
    public ValueNullability? Nullability { get; set; }
    public ValueNullabilityOrigin NullabilityOrigin { get; set; } = ValueNullabilityOrigin.Value;
    public PlSqlExpression? Initializer { get; init; }
}

/// <summary>A SUBTYPE or TYPE declaration.</summary>
internal sealed class PlSqlTypeSymbol(string name, PlSqlScope scope, PlSqlDeclaration declaration)
    : PlSqlSymbol(name, scope, declaration.Range.End) {
    public PlSqlDeclaration Declaration { get; } = declaration;
    public PlSqlLazyType LazyType { get; } = new();
}

internal sealed record PlSqlFormal(PlSqlParameterMode Mode, PlSqlVariableSymbol Variable);

/// <summary>One declaration of a procedure or function; overloads are several. It is visible from its header on, so in its
/// own body too; a forward declaration or the specification makes it visible earlier.</summary>
internal sealed class PlSqlRoutineSymbol(string name, PlSqlScope scope, PlSqlSubprogram subprogram, IReadOnlyList<PlSqlFormal> formals)
    : PlSqlSymbol(name, scope, subprogram.Header.Range.End) {
    public PlSqlSubprogram Subprogram { get; } = subprogram;
    public IReadOnlyList<PlSqlFormal> Formals { get; } = formals;
    public PlSqlLazyType ReturnType { get; } = new();
}

internal sealed class PlSqlCursorSymbol(string name, PlSqlScope scope, PlSqlCursor cursor, IReadOnlyList<PlSqlFormal> formals)
    : PlSqlSymbol(name, scope, cursor.Range.End) {
    public PlSqlCursor Cursor { get; } = cursor;
    public IReadOnlyList<PlSqlFormal> Formals { get; } = formals;
    public PlSqlLazyType RowType { get; } = new();
    /// <summary>The declaration without a query that this one defines.</summary>
    public PlSqlCursorSymbol? Forward { get; set; }
    /// <summary>The one that defines this one when it is only declared.</summary>
    public PlSqlCursorSymbol? Definition { get; set; }
    /// <summary>Its lowered query, once something needed it.</summary>
    public PlSqlLoweredQuery? Query { get; set; }
    public bool IsDefined { get; set; } = cursor.Query is not null;
}

/// <summary>A cursor's query: its nodes, the row it selects, and which columns of it are never NULL.</summary>
internal sealed record PlSqlLoweredQuery(
    IReadOnlyList<Node> Nodes,
    ITypeDefinition Row,
    IReadOnlyList<bool> NeverNull,
    IReadOnlyList<ValueNullability> Nullabilities,
    IReadOnlyList<ValueNullabilityOrigin> Origins);

internal sealed class PlSqlExceptionSymbol(string name, PlSqlScope scope, int visibleFrom) : PlSqlSymbol(name, scope, visibleFrom);

/// <summary>A name whose declaration is in the ledger.</summary>
internal sealed class PlSqlUnreadSymbol(string name, PlSqlScope scope, int visibleFrom) : PlSqlSymbol(name, scope, visibleFrom);
