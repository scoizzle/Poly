using Poly.Introspection;

namespace Poly.Extensions.PlSql;

/// <summary>
/// The one owner of the cells Oracle's documentation does not settle. None of them converts and none has an operator, so
/// that no answer is a guess; a front end asks here to tell such a cell from one Oracle does not support. Only a check
/// against a running Oracle Database can remove a row.
/// </summary>
internal static class OracleContested {
    /// <summary>Whether <paramref name="from"/> to <paramref name="to"/> is contested, in this direction.</summary>
    public static bool Conversion(OracleType from, OracleType to) => (from, to) switch {
        // SQL's matrix converts LONG to and from the datetimes and intervals and its footnote excludes one of them; PL/SQL's
        // table has no such pair.
        (OracleSimpleType { Kind: OracleSimpleKind.Long }, _) => IsTimestampOrInterval(to) || IsBinary(to),
        // PL/SQL's table converts NUMBER to LONG and does not mention the binary types; SQL's matrix converts no number.
        (_, OracleSimpleType { Kind: OracleSimpleKind.Long }) => IsTimestampOrInterval(from) || IsBinary(from),
        // SQL's matrix converts CHAR and not VARCHAR2; PL/SQL's table converts neither.
        (OracleCharacterType { IsNational: false }, OracleSimpleType { Kind: OracleSimpleKind.Blob }) => true,
        _ => false,
    };

    /// <summary>Whether a comparison is contested: both operands can convert and the precedence does not say which does.</summary>
    public static bool Comparison(OracleType left, OracleType right) =>
        ContestedPair(left, right) || ContestedPair(right, left);

    private static bool ContestedPair(OracleType left, OracleType right) => (left, right) switch {
        (OracleRawType, OracleCharacterType) => true,
        (OracleCharacterType, _) => OracleNumerics.RankOf(right) is OracleNumerics.Integer,
        (OracleTimestampType { TimeZone: OracleTimeZone.WithTimeZone }, OracleTimestampType { TimeZone: OracleTimeZone.WithLocalTimeZone }) => true,
        _ => false,
    };

    /// <summary>Whether an arithmetic operation is contested.</summary>
    public static bool Arithmetic(OperatorKind kind, OracleType left, OracleType right) => (left, right) switch {
        // The text can become a number, or the other operand's own type.
        (OracleCharacterType, _) when IsInterval(right) => kind is OperatorKind.Add or OperatorKind.Subtract or OperatorKind.Multiply,
        (_, OracleCharacterType) when IsInterval(left) => kind is OperatorKind.Add or OperatorKind.Subtract or OperatorKind.Multiply or OperatorKind.Divide,
        (OracleCharacterType, _) when IsInstant(right) => kind is OperatorKind.Add or OperatorKind.Subtract,
        (_, OracleCharacterType) when IsInstant(left) => kind is OperatorKind.Add or OperatorKind.Subtract,
        // The matrix makes a DATE less a TIMESTAMP an INTERVAL; the text beside it converts the TIMESTAMP to DATE, which would
        // make it a NUMBER. It does not say how timestamps of different zones meet.
        (OracleTimestampType from, OracleTimestampType to) => kind is OperatorKind.Subtract && from.TimeZone != to.TimeZone,
        _ => kind is OperatorKind.Subtract && IsInstant(left) && IsInstant(right) && left.GetType() != right.GetType(),
    };

    /// <summary>DATE or a timestamp.</summary>
    public static bool IsInstant(OracleType type) => type is OracleTimestampType or OracleSimpleType { Kind: OracleSimpleKind.Date };

    public static bool IsInterval(OracleType type) => type is OracleYearToMonthType or OracleDayToSecondType;

    private static bool IsTimestampOrInterval(OracleType type) => type is OracleTimestampType || IsInterval(type);

    private static bool IsBinary(OracleType type) => OracleNumerics.RankOf(type) > OracleNumerics.Decimal;
}
