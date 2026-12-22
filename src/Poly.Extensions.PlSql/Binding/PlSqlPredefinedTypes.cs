using Poly.Extensions.PlSql.Syntax;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>
/// What the predefined type names and a written constraint are, for a declaration and for a table's column alike. It
/// answers null for a constraint the type does not take.
/// </summary>
/// <param name="Session">The unit whose lengths are spelled without one.</param>
/// <param name="Integer">The value of a constraint's expression, or null when it is not known.</param>
/// <param name="Unstated">What a length without a unit counts.</param>
internal readonly record struct PlSqlPredefinedTypes(
    OracleLengthSemantics Session, Func<PlSqlExpression, long?> Integer, OracleLengthSemantics Unstated = OracleLengthSemantics.Session) {
    private const int MaxFraction = 9;

    public static ITypeDefinition? Named(string word) => word switch {
        "SYS_REFCURSOR" => PlSqlCursorType.SysRefCursor,
        "TIMESTAMP_UNCONSTRAINED" => new OracleTimestampType(OracleTimeZone.None, MaxFraction),
        "TIMESTAMP_TZ_UNCONSTRAINED" => new OracleTimestampType(OracleTimeZone.WithTimeZone, MaxFraction),
        "TIMESTAMP_LTZ_UNCONSTRAINED" => new OracleTimestampType(OracleTimeZone.WithLocalTimeZone, MaxFraction),
        "YMINTERVAL_UNCONSTRAINED" => new OracleYearToMonthType(MaxFraction),
        "DSINTERVAL_UNCONSTRAINED" => new OracleDayToSecondType(MaxFraction, MaxFraction),
        // The system's own names are more than words of the language, such as NUMBER NOT NULL; a name has no blank.
        _ => OracleTypeSystem.Shared.Bind(word) is { } type && !word.Contains(' ') ? type : null,
    };

    /// <summary>The type a predefined name is without a constraint: a CHAR then has length 1.</summary>
    public static ITypeDefinition WithoutConstraint(ITypeDefinition type, string? word) =>
        word is "CHAR" or "CHARACTER" or "NCHAR" && type is OracleCharacterType text ? new OracleCharacterType(text.Kind, 1) : type;

    /// <param name="word">The predefined name the constraint follows, or null for a user's subtype.</param>
    public OracleType? Constrained(ITypeDefinition type, string? word, PlSqlTypeConstraint constraint) => constraint switch {
        PlSqlSizeConstraint size => Sized(type, word, size),
        PlSqlRangeConstraint range => type is OracleType oracle && OracleNumerics.IntegerRange(oracle) is var (low, high)
            && Integer(range.Low) is { } from && Integer(range.High) is { } to && from >= low && to <= high && from <= to
                ? new OracleIntegerRangeType((int)from, (int)to) : null,
    };

    private OracleType? Sized(ITypeDefinition type, string? word, PlSqlSizeConstraint size) {
        var value = size.Size is null ? null : Integer(size.Size);
        var scale = size.Scale is null ? null : Integer(size.Scale);
        // A size that is not known here is not the same as none.
        if ((size.Size is not null && value is null) || (size.Scale is not null && scale is null) || (size.Unit is not PlSqlLengthUnit.Unstated && type is not OracleCharacterType))
            return null;
        switch (type) {
            case OracleCharacterType { Length: null } text when value is >= 1 and <= OracleType.MaxLength && scale is null
                && !(text.IsNational && size.Unit is not PlSqlLengthUnit.Unstated):
                return new OracleCharacterType(text.Kind, (int)value, text.IsNational ? OracleLengthSemantics.Session : SemanticsOf(size.Unit));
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

    private OracleLengthSemantics SemanticsOf(PlSqlLengthUnit unit) => unit switch {
        PlSqlLengthUnit.Unstated => InSession(Unstated),
        PlSqlLengthUnit.Byte => InSession(OracleLengthSemantics.Byte),
        PlSqlLengthUnit.Char => InSession(OracleLengthSemantics.Char),
    };

    /// <summary>A length in the session's own unit is the same type as one without a unit.</summary>
    public OracleLengthSemantics InSession(OracleLengthSemantics semantics) => semantics == Session ? OracleLengthSemantics.Session : semantics;

    public int? Precision(PlSqlExpression? stated, int unstated) =>
        stated is null ? unstated : Integer(stated) is { } value and >= 0 and <= MaxFraction ? (int)value : null;

    public OracleType? Of(PlSqlZonedTimestampType zoned) => Precision(zoned.Precision, 6) is { } fraction
        ? new OracleTimestampType(zoned.IsLocal ? OracleTimeZone.WithLocalTimeZone : OracleTimeZone.WithTimeZone, fraction) : null;

    public OracleType? Of(PlSqlIntervalType interval) => interval switch {
        { From: { Name.Folded: "YEAR", Precisions: [] or [_] }, To: { Name.Folded: "MONTH", Precisions: [] } }
            when Precision(interval.From.Precisions.FirstOrDefault(), 2) is { } years => new OracleYearToMonthType(years),
        { From: { Name.Folded: "DAY", Precisions: [] or [_] }, To: { Name.Folded: "SECOND", Precisions: [] or [_] } }
            when Precision(interval.From.Precisions.FirstOrDefault(), 2) is { } days
                && Precision(interval.To.Precisions.FirstOrDefault(), 6) is { } fraction => new OracleDayToSecondType(days, fraction),
        _ => null,
    };
}
