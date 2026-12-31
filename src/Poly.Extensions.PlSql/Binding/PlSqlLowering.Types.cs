using System.Collections.Immutable;

using Poly.Extensions.PlSql.Syntax;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>What declared types are.</summary>
internal sealed partial class PlSqlLowering {
    private PlSqlPredefinedTypes Predefined(PlSqlScope scope) => new(_session, expression => StaticInteger(expression, scope));

    private PlSqlUnresolved Refuse(PlSqlScope scope, TokenRange range, string construct) {
        Report(scope, range, PlSqlReason.Unresolved(construct));
        return PlSqlUnresolved.Type;
    }

    /// <summary>A variable's type with its NOT NULL. A parameter takes no length, precision or scale from its type, but it
    /// takes a range and NOT NULL.</summary>
    private ITypeDefinition TypeOf(PlSqlVariableSymbol variable) => variable.LazyType.Resolve(() => {
        var type = Resolve(variable.TypeReference ?? throw new InvalidOperationException($"'{variable.Name}' has neither a type nor a reference to one."), variable.Scope);
        type = variable.IsFormal ? Unsized(type) : type;
        type = variable.IsNotNull ? NotNull(type) : type;
        if (variable.TypeReference is PlSqlAnchoredType { IsRowType: false } anchored)
            NoteVariableAnchorNullability(variable, anchored);
        return type;
    }) ?? Refuse(variable.Scope, variable.TypeReference!.Range, "type that depends on itself");

    private ITypeDefinition TypeOf(PlSqlTypeSymbol symbol) => symbol.LazyType.Resolve(() => symbol.Declaration switch {
        PlSqlSubtype subtype => Resolve(subtype.Type, symbol.Scope) is var type && subtype.IsNotNull ? NotNull(type) : type,
        PlSqlRecordType record => new PlSqlRecord(symbol.Name, [.. record.Fields.Select(field => new PlSqlRecordField(
            field.Name.Folded, Resolve(field.Type, symbol.Scope) is var type && field.IsNotNull ? NotNull(type) : type))]),
        PlSqlCollectionType collection => new PlSqlCollection(symbol.Name,
            Resolve(collection.Element, symbol.Scope) is var type && collection.IsNotNull ? NotNull(type) : type,
            collection.IndexType is { } index ? IndexOf(index, symbol.Scope) : Integer) { IsAssociative = collection.IndexType is not null },
        PlSqlRefCursorType cursor => new PlSqlCursorType(symbol.Name, cursor.ReturnType is { } row ? ResolveRow(row, symbol.Scope) : null),
        PlSqlVariable or PlSqlException or PlSqlCursor or PlSqlPragma or PlSqlSubprogram or PlSqlUnreadDeclaration =>
            throw new InvalidOperationException($"'{symbol.Name}' is not a type."),
    }) ?? Refuse(symbol.Scope, symbol.Declaration.Range, "type that depends on itself");

    /// <summary>What a function returns; null for a procedure.</summary>
    private ITypeDefinition? ReturnTypeOf(PlSqlRoutineSymbol routine) => routine.Subprogram.Header switch {
        { ReturnType: { } type } => routine.ReturnType.Resolve(() => Unsized(Resolve(type, routine.Scope)))
            ?? Refuse(routine.Scope, type.Range, "type that depends on itself"),
        { IsFunction: true } => PlSqlUnresolved.Type,
        _ => null,
    };

    /// <summary>A cursor's %ROWTYPE, and the one place that decides it: what its RETURN says, or else what its query selects.</summary>
    private ITypeDefinition RowTypeOf(PlSqlCursorSymbol cursor) => cursor.RowType.Resolve(() => cursor switch {
        { Cursor.ReturnType: { } type } => AsRow(ResolveRow(type, cursor.Scope), cursor.Name),
        { Cursor.Query: not null } => QueryOf(cursor).Row,
        { Definition: { } definition } => RowTypeOf(definition),
        _ => Refuse(cursor.Scope, cursor.Cursor.Range, "cursor without a row type"),
    }) ?? Refuse(cursor.Scope, cursor.Cursor.Range, "type that depends on itself");

    /// <summary>What a cursor's RETURN names: a row, or a cursor type that has one.</summary>
    private ITypeDefinition ResolveRow(PlSqlTypeReference reference, PlSqlScope scope) => Resolve(reference, scope) switch {
        PlSqlCursorType { Row: { } row } => row,
        var type and (PlSqlRecord or PlSqlUnresolved) => type,
        _ => Refuse(scope, reference.Range, "row type"),
    };

    private static ITypeDefinition AsRow(ITypeDefinition type, string name) =>
        type is PlSqlRecord { IsRowType: false } record ? new PlSqlRecord($"{name}%ROWTYPE", record.Fields, isRowType: true) : type;

    private static ITypeDefinition NotNull(ITypeDefinition type) => type is OracleType oracle ? oracle with { NotNull = true } : type;

    private static ITypeDefinition Unsized(ITypeDefinition type) => type switch {
        OracleCharacterType text => new OracleCharacterType(text.Kind) { NotNull = text.NotNull },
        OracleRawType => new OracleRawType { NotNull = ((OracleType)type).NotNull },
        OracleNumberType number => new OracleNumberType { NotNull = number.NotNull },
        _ => type,
    };

    private ITypeDefinition Resolve(PlSqlTypeReference reference, PlSqlScope scope) {
        MarkVisited(reference);
        return reference switch {
            PlSqlNamedType named => ResolveNamed(named, scope),
            PlSqlTwoWordType { First.Folded: "DOUBLE" } => Number,
            PlSqlTwoWordType => Refuse(scope, reference.Range, "type"),
            PlSqlZonedTimestampType zoned => (ITypeDefinition?)Predefined(scope).Of(zoned) ?? Refuse(scope, reference.Range, "type constraint"),
            PlSqlIntervalType interval => (ITypeDefinition?)Predefined(scope).Of(interval) ?? Refuse(scope, reference.Range, "type constraint"),
            PlSqlAnchoredType anchored => ResolveAnchor(anchored, scope),
        };
    }

    private ITypeDefinition ResolveNamed(PlSqlNamedType named, PlSqlScope scope) {
        var parts = named.Name.Parts;
        var reference = FindInScopes(parts, scope);
        if (reference is { Symbols: [], IsHidden: false }) {
            if (WithoutStandard(parts) is [{ Folded: var word }] && PlSqlPredefinedTypes.Named(word) is { } predefined)
                return Constrained(predefined, word, named.Constraint, scope);
            reference = FindOutside(parts, scope);
        }
        return reference.Symbols switch {
            [PlSqlTypeSymbol symbol] when reference.Parts == parts.Length => TypeOf(symbol) switch {
                OracleType type => Constrained(type, word: null, named.Constraint, scope),
                { } type when named.Constraint is null || type is PlSqlUnresolved => type,
                _ => Refuse(scope, named.Constraint!.Range, "type constraint"),
            },
            [PlSqlUnreadSymbol] => PlSqlUnresolved.Type,
            _ => Refuse(scope, named.Name.Range, "type"),
        };
    }

    /// <summary>The type with a written constraint. <paramref name="word"/> is the predefined name it constrains, or null for
    /// a user's subtype.</summary>
    private ITypeDefinition Constrained(ITypeDefinition type, string? word, PlSqlTypeConstraint? constraint, PlSqlScope scope) {
        if (constraint is null)
            return PlSqlPredefinedTypes.WithoutConstraint(type, word);
        if (Predefined(scope).Constrained(type, word, constraint) is not { } constrained)
            return Refuse(scope, constraint.Range, "type constraint");
        return type is OracleType { NotNull: true } ? constrained with { NotNull = true } : constrained;
    }

    private ITypeDefinition SessionSpelling(ITypeDefinition type) =>
        type is OracleCharacterType { IsNational: false, Length: not null } text && text.Semantics == _session
            ? new OracleCharacterType(text.Kind, text.Length) { NotNull = text.NotNull } : type;

    private ITypeDefinition ResolveAnchor(PlSqlAnchoredType anchored, PlSqlScope scope) {
        var parts = anchored.Anchor.Parts;
        var reference = FindInScopes(parts, scope);
        if (reference is { Symbols: [], IsHidden: false })
            reference = FindOutside(parts, scope);
        if (reference is { Symbols: [], IsHidden: false } && ResolveTableAnchor(anchored, scope) is { } fromTable)
            return fromTable;
        switch (reference.Symbols) {
            case [PlSqlUnreadSymbol]:
                return PlSqlUnresolved.Type;
            case [PlSqlCursorSymbol cursor] when anchored.IsRowType && reference.Parts == parts.Length:
                return RowTypeOf(cursor);
            case [PlSqlVariableSymbol variable]:
                if (IsResolving(variable))
                    return Refuse(scope, anchored.Range, "type that depends on itself");
                var type = TypeOf(variable);
                foreach (var part in parts.Skip(reference.Parts))
                    type = type is PlSqlRecord record && record.Find(part.Folded) is { } field ? field.Type : type is PlSqlUnresolved ? type : null!;
                if (type is null)
                    break;
                if (!anchored.IsRowType || type is PlSqlUnresolved)
                    return type;
                if (type is PlSqlCursorType { Row: { } row })
                    return AsRow(row, variable.Name);
                break;
        }
        return Refuse(scope, anchored.Range, anchored.IsRowType ? "row type anchor" : "type anchor");
    }

    /// <summary>
    /// What a table of the schema says: <c>[owner.]table.column%TYPE</c> without the column's NOT NULL, which an anchor does
    /// not take, or <c>[owner.]table%ROWTYPE</c>. Null when no table is known to be the one, or its column has no known type.
    /// </summary>
    private ITypeDefinition? ResolveTableAnchor(PlSqlAnchoredType anchored, PlSqlScope scope) {
        var parts = anchored.Anchor.Parts;
        var count = anchored.IsRowType ? parts.Length : parts.Length - 1;
        // A package of the name is what the name means, and it does not declare the rest of it or may in text that was not read.
        if (count is not (1 or 2) || _packages.Exists(package => package.Name == parts[0].Folded
            || (count == 2 && package.Name == parts[1].Folded && (package.Schema is null || package.Schema == parts[0].Folded))))
            return null;
        if (_schema.Find(count == 2 ? parts[0].Folded : null, parts[count - 1].Folded) is not { } table)
            return null;
        if (!anchored.IsRowType)
            return table.Find(parts[^1].Folded)?.Type;
        if (!_rowTypes.TryGetValue(table, out var row)) {
            row = new PlSqlRecord($"{table.Name}%ROWTYPE", [.. table.Row.Select(static column => new PlSqlRecordField(column.Name, column.Type ?? (ITypeDefinition)PlSqlUnresolved.Type))], isRowType: true);
            _rowTypes.Add(table, row);
        }
        if (row.Fields.Count == 0)
            return null;
        // Said here once, so that the uses of the field add nothing.
        if (row.Fields.Any(static field => field.Type is PlSqlUnresolved))
            Report(scope, anchored.Range, PlSqlReason.Unresolved("column type of a row type anchor"));
        return row;
    }

    private static bool IsResolving(PlSqlVariableSymbol variable) => variable.LazyType.IsResolving;

    /// <summary>An associative array's index: an integer or a character type.</summary>
    private ITypeDefinition IndexOf(PlSqlTypeReference reference, PlSqlScope scope) => Resolve(reference, scope) switch {
        PlSqlUnresolved unresolved => unresolved,
        OracleType type when OracleNumerics.IntegerRange(type) is not null || type is OracleCharacterType => type,
        _ => Refuse(scope, reference.Range, "index type"),
    };

    /// <summary>The value of a literal, or of a constant whose initial value is one; null when it is not known.</summary>
    private long? StaticInteger(PlSqlExpression expression, PlSqlScope scope) {
        var sign = 1;
        // A constant can name another, and constants of two packages each other.
        for (var steps = 0; steps < 16; steps++) {
            switch (expression) {
                case PlSqlNumberLiteral literal:
                    return PlSqlLiterals.NumberOf(literal.Text) is { IsInteger: true } value ? sign * (long)value.Whole!.Value : null;
                case PlSqlUnary { Operator: PlSqlUnaryOperator.Minus or PlSqlUnaryOperator.Plus } unary:
                    sign = unary.Operator is PlSqlUnaryOperator.Minus ? -sign : sign;
                    expression = unary.Operand;
                    break;
                case PlSqlNameExpression or PlSqlMemberAccess when NamePartsOf(expression) is { } parts:
                    var reference = FindInScopes(parts, scope);
                    if (reference is { Symbols: [], IsHidden: false })
                        reference = FindOutside(parts, scope);
                    if (reference.Parts != parts.Count || reference.Symbols is not [PlSqlVariableSymbol { IsConstant: true, IsFormal: false, Initializer: { } initial } constant])
                        return null;
                    (expression, scope) = (initial, constant.Scope);
                    break;
                default:
                    return null;
            }
        }
        return null;
    }

    private static List<PlSqlName>? NamePartsOf(PlSqlExpression expression) {
        var parts = new List<PlSqlName>();
        while (expression is PlSqlMemberAccess access) {
            parts.Add(access.Name);
            expression = access.Target;
        }
        if (expression is not PlSqlNameExpression head)
            return null;
        parts.Add(head.Name);
        parts.Reverse();
        return parts;
    }
}
