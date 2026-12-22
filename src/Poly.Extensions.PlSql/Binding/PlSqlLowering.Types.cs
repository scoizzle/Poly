using System.Collections.Immutable;

using Poly.Extensions.PlSql.Syntax;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>What declared types are.</summary>
internal sealed partial class PlSqlLowering {
    private const int MaxFraction = 9;

    private PlSqlUnresolved Refuse(PlSqlScope scope, TokenRange range, string construct) {
        Report(scope, range, PlSqlReason.Unresolved(construct));
        return PlSqlUnresolved.Type;
    }

    /// <summary>A variable's type with its NOT NULL. A parameter takes no length, precision or scale from its type, but it
    /// takes a range and NOT NULL.</summary>
    private ITypeDefinition TypeOf(PlSqlVariableSymbol variable) => variable.LazyType.Resolve(() => {
        var type = Resolve(variable.TypeReference ?? throw new InvalidOperationException($"'{variable.Name}' has neither a type nor a reference to one."), variable.Scope);
        type = variable.IsFormal ? Unsized(type) : type;
        return variable.IsNotNull ? NotNull(type) : type;
    }) ?? Refuse(variable.Scope, variable.TypeReference!.Range, "type that depends on itself");

    private ITypeDefinition TypeOf(PlSqlTypeSymbol symbol) => symbol.LazyType.Resolve(() => symbol.Declaration switch {
        PlSqlSubtype subtype => Resolve(subtype.Type, symbol.Scope) is var type && subtype.IsNotNull ? NotNull(type) : type,
        PlSqlRecordType record => new PlSqlRecord(symbol.Name, [.. record.Fields.Select(field => new PlSqlRecordField(
            field.Name.Folded, Resolve(field.Type, symbol.Scope) is var type && field.IsNotNull ? NotNull(type) : type))]),
        PlSqlCollectionType collection => new PlSqlCollection(symbol.Name,
            Resolve(collection.Element, symbol.Scope) is var type && collection.IsNotNull ? NotNull(type) : type,
            collection.IndexType is { } index ? IndexOf(index, symbol.Scope) : Integer) { IsAssociative = collection.IndexType is not null },
        PlSqlRefCursorType cursor => new PlSqlCursorType(symbol.Name, cursor.ReturnType is { } row ? Resolve(row, symbol.Scope) : null),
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

    /// <summary>A cursor's %ROWTYPE. Without a RETURN only its query says it, and the query is not read.</summary>
    private ITypeDefinition RowTypeOf(PlSqlCursorSymbol cursor) => cursor.RowType.Resolve(() =>
        cursor.Cursor.ReturnType is not { } type ? PlSqlUnresolved.Type : AsRow(Resolve(type, cursor.Scope), cursor.Name))
        ?? Refuse(cursor.Scope, cursor.Cursor.Range, "type that depends on itself");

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
            PlSqlZonedTimestampType zoned => Precision(zoned.Precision, 6, scope) is { } fraction
                ? new OracleTimestampType(zoned.IsLocal ? OracleTimeZone.WithLocalTimeZone : OracleTimeZone.WithTimeZone, fraction)
                : Refuse(scope, reference.Range, "type constraint"),
            PlSqlIntervalType interval => ResolveInterval(interval, scope),
            PlSqlAnchoredType anchored => ResolveAnchor(anchored, scope),
        };
    }

    private ITypeDefinition ResolveNamed(PlSqlNamedType named, PlSqlScope scope) {
        var parts = named.Name.Parts;
        var reference = FindInScopes(parts, scope);
        if (reference is { Symbols: [], IsHidden: false }) {
            if (WithoutStandard(parts) is [{ Folded: var word }] && Predefined(word) is { } predefined)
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

    private static ITypeDefinition? Predefined(string word) => word switch {
        "SYS_REFCURSOR" => PlSqlCursorType.SysRefCursor,
        "TIMESTAMP_UNCONSTRAINED" => new OracleTimestampType(OracleTimeZone.None, MaxFraction),
        "TIMESTAMP_TZ_UNCONSTRAINED" => new OracleTimestampType(OracleTimeZone.WithTimeZone, MaxFraction),
        "TIMESTAMP_LTZ_UNCONSTRAINED" => new OracleTimestampType(OracleTimeZone.WithLocalTimeZone, MaxFraction),
        "YMINTERVAL_UNCONSTRAINED" => new OracleYearToMonthType(MaxFraction),
        "DSINTERVAL_UNCONSTRAINED" => new OracleDayToSecondType(MaxFraction, MaxFraction),
        // The system's own names are more than words of the language, such as NUMBER NOT NULL; a name has no blank.
        _ => OracleTypeSystem.Shared.Bind(word) is { } type && !word.Contains(' ') ? type : null,
    };

    /// <summary>The type with a written constraint. <paramref name="word"/> is the predefined name it constrains, or null for
    /// a user's subtype.</summary>
    private ITypeDefinition Constrained(ITypeDefinition type, string? word, PlSqlTypeConstraint? constraint, PlSqlScope scope) {
        if (constraint is null)
            return word is "CHAR" or "CHARACTER" or "NCHAR" && type is OracleCharacterType text ? new OracleCharacterType(text.Kind, 1) : type;
        var constrained = constraint switch {
            PlSqlSizeConstraint size => Sized(type, word, size, scope),
            PlSqlRangeConstraint range => type is OracleType oracle && OracleNumerics.IntegerRange(oracle) is var (low, high)
                && StaticInteger(range.Low, scope) is { } from && StaticInteger(range.High, scope) is { } to && from >= low && to <= high && from <= to
                    ? new OracleIntegerRangeType((int)from, (int)to) : null,
        };
        if (constrained is null)
            return Refuse(scope, constraint.Range, "type constraint");
        return type is OracleType { NotNull: true } ? constrained with { NotNull = true } : constrained;
    }

    private OracleType? Sized(ITypeDefinition type, string? word, PlSqlSizeConstraint size, PlSqlScope scope) {
        var value = size.Size is null ? null : StaticInteger(size.Size, scope);
        var scale = size.Scale is null ? null : StaticInteger(size.Scale, scope);
        // A size that is not known here is not the same as none.
        if ((size.Size is not null && value is null) || (size.Scale is not null && scale is null) || (size.Unit is not PlSqlLengthUnit.Unstated && type is not OracleCharacterType))
            return null;
        switch (type) {
            case OracleCharacterType { Length: null } text when value is >= 1 and <= OracleType.MaxLength && scale is null
                && !(text.IsNational && size.Unit is not PlSqlLengthUnit.Unstated):
                return new OracleCharacterType(text.Kind, (int)value, SemanticsOf(size.Unit));
            case OracleRawType { Length: null } when value is >= 1 and <= OracleType.MaxLength && scale is null:
                return new OracleRawType((int)value);
            // FLOAT's size counts binary digits.
            case OracleNumberType { Precision: null } when word is "FLOAT":
                return value is >= 1 and <= 126 && scale is null ? OracleNumerics.Number : null;
            case OracleNumberType when word is "NUMBER" or "DECIMAL" or "DEC" or "NUMERIC" || (word is null && type is OracleNumberType { Precision: null }):
                if (size.Size is null && scale is null)
                    return OracleNumerics.Number;
                return (value ?? OracleNumberType.MaxPrecision) is >= 1 and <= OracleNumberType.MaxPrecision and var precision && (scale ?? 0) is >= -84 and <= 127 and var digits
                    ? new OracleNumberType((int)precision, (int)digits) : null;
            case OracleTimestampType { TimeZone: var zone } when value is >= 0 and <= MaxFraction && scale is null:
                return new OracleTimestampType(zone, (int)value);
            case OracleSimpleType { Kind: OracleSimpleKind.URowId } urowid when value is >= 1 and <= 4000 && scale is null:
                return urowid;
            default:
                return null;
        }
    }

    /// <summary>A length in the session's own unit is the same type as one without a unit.</summary>
    private OracleLengthSemantics SemanticsOf(PlSqlLengthUnit unit) => unit switch {
        PlSqlLengthUnit.Unstated => OracleLengthSemantics.Session,
        PlSqlLengthUnit.Byte => SessionSpelling(OracleLengthSemantics.Byte),
        PlSqlLengthUnit.Char => SessionSpelling(OracleLengthSemantics.Char),
    };

    private OracleLengthSemantics SessionSpelling(OracleLengthSemantics semantics) => semantics == _session ? OracleLengthSemantics.Session : semantics;

    private ITypeDefinition SessionSpelling(ITypeDefinition type) =>
        type is OracleCharacterType { IsNational: false, Length: not null } text && text.Semantics == _session
            ? new OracleCharacterType(text.Kind, text.Length) { NotNull = text.NotNull } : type;

    private int? Precision(PlSqlExpression? stated, int unstated, PlSqlScope scope) =>
        stated is null ? unstated : StaticInteger(stated, scope) is { } value and >= 0 and <= MaxFraction ? (int)value : null;

    private ITypeDefinition ResolveInterval(PlSqlIntervalType interval, PlSqlScope scope) {
        switch (interval) {
            case { From: { Name.Folded: "YEAR", Precisions: [] or [_] }, To: { Name.Folded: "MONTH", Precisions: [] } }
                when Precision(interval.From.Precisions.FirstOrDefault(), 2, scope) is { } years:
                return new OracleYearToMonthType(years);
            case { From: { Name.Folded: "DAY", Precisions: [] or [_] }, To: { Name.Folded: "SECOND", Precisions: [] or [_] } }
                when Precision(interval.From.Precisions.FirstOrDefault(), 2, scope) is { } days
                    && Precision(interval.To.Precisions.FirstOrDefault(), 6, scope) is { } fraction:
                return new OracleDayToSecondType(days, fraction);
            default:
                return Refuse(scope, interval.Range, "type constraint");
        }
    }

    private ITypeDefinition ResolveAnchor(PlSqlAnchoredType anchored, PlSqlScope scope) {
        var parts = anchored.Anchor.Parts;
        var reference = FindInScopes(parts, scope);
        if (reference is { Symbols: [], IsHidden: false })
            reference = FindOutside(parts, scope);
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
