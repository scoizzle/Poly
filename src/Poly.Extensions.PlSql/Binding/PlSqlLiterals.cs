using System.Globalization;
using System.Numerics;
using System.Text;

using Poly.Extensions.PlSql.Syntax;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>What a literal's value fits in. A literal that fits its target is no conversion; one that does not has the
/// smallest type that holds it.</summary>
internal static class PlSqlLiterals {
    /// <summary>The value of a number literal without a type suffix; null when a decimal does not hold it exactly.</summary>
    public static decimal? NumberOf(string text) {
        var digits = text.TakeWhile(static ch => ch is not ('e' or 'E')).Where(char.IsAsciiDigit).ToArray();
        return digits.AsSpan().TrimStart('0').Length <= 28
            && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && (value != 0) == digits.Any(static digit => digit != '0') ? value : null;
    }

    public static bool IsInteger(decimal value) => value == decimal.Truncate(value) && value is >= int.MinValue and <= int.MaxValue;

    /// <summary>The mantissa without trailing zeros of a fraction, and its scale.</summary>
    private static (BigInteger Mantissa, int Scale) PartsOf(decimal value) {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        var mantissa = ((BigInteger)(uint)bits[2] << 64) + ((BigInteger)(uint)bits[1] << 32) + (uint)bits[0];
        int scale = value.Scale;
        while (scale > 0 && mantissa % 10 == 0) {
            mantissa /= 10;
            scale--;
        }
        return (mantissa, scale);
    }

    /// <summary>NUMBER(p,s) for exactly this value's digits.</summary>
    private static OracleNumberType ExactType(decimal value) {
        var (mantissa, scale) = PartsOf(value);
        return new(mantissa.ToString(CultureInfo.InvariantCulture).Length, scale);
    }

    public static bool Fits(decimal value, OracleType type) => type switch {
        OracleNumberType { Precision: null } => true,
        OracleNumberType { Precision: { } precision, Scale: { } scale } => FitsNumber(value, precision, scale),
        OracleSimpleType { Kind: OracleSimpleKind.BinaryFloat } => IsExactBinary(value, bits: 24),
        OracleSimpleType { Kind: OracleSimpleKind.BinaryDouble } => IsExactBinary(value, bits: 53),
        _ => OracleNumerics.IntegerRange(type) is var (low, high) && value == decimal.Truncate(value) && value >= low && value <= high,
    };

    private static bool FitsNumber(decimal value, int precision, int scale) {
        var (mantissa, own) = PartsOf(value);
        // In units of the target's last digit.
        if (own > scale) {
            var unit = BigInteger.Pow(10, own - scale);
            if (mantissa % unit != 0)
                return false;
            mantissa /= unit;
        }
        else
            mantissa *= BigInteger.Pow(10, scale - own);
        return mantissa < BigInteger.Pow(10, precision);
    }

    private static bool IsExactBinary(decimal value, int bits) {
        var (mantissa, scale) = PartsOf(value);
        // A tenth is a half of a fifth, and only fifths are not binary fractions.
        var fifths = BigInteger.Pow(5, scale);
        if (mantissa % fifths != 0)
            return false;
        mantissa /= fifths;
        while (!mantissa.IsZero && mantissa.IsEven)
            mantissa >>= 1;
        return mantissa.GetBitLength() <= bits;
    }

    /// <summary>What the literal is for a target that is a number: the target when the value fits, else its own type.</summary>
    public static OracleType TypeFor(decimal value, OracleType target) =>
        Fits(value, target) ? target
        : OracleNumerics.IntegerRange(target) is not null && IsInteger(value) ? OracleNumerics.OfRank(OracleNumerics.Integer)
        : ExactType(value);

    /// <summary>What a number literal is before anything decides its type.</summary>
    public static OracleType TypeOf(decimal? value) => OracleNumerics.OfRank(value is { } known && IsInteger(known) ? OracleNumerics.Integer : OracleNumerics.Decimal);

    /// <summary>DATE, or a TIMESTAMP with as many fractional digits as are written and a zone when one is.</summary>
    public static OracleType TypeOf(PlSqlDatetimeLiteral literal) {
        if (!literal.IsTimestamp)
            return new OracleSimpleType(OracleSimpleKind.Date);
        var text = literal.Value.AsSpan().Trim();
        var time = text.IndexOf(' ') is var blank and >= 0 ? text[(blank + 1)..].TrimStart() : [];
        var end = time.IndexOfAnyExcept("0123456789:.");
        var clock = end < 0 ? time : time[..end];
        var digits = clock.IndexOf('.') is var point and >= 0 ? clock.Length - point - 1 : 0;
        return new OracleTimestampType(end < 0 ? OracleTimeZone.None : OracleTimeZone.WithTimeZone, Math.Min(digits, 9));
    }

    /// <summary>The type of an interval literal, whose first field holds <paramref name="leading"/> digits.</summary>
    public static OracleType IntervalType(string from, int leading, int fraction) {
        // How many of the field make a day.
        int? perDay = from switch { "HOUR" => 24, "MINUTE" => 24 * 60, "SECOND" => 24 * 60 * 60, _ => null };
        if (from is "YEAR" or "MONTH")
            return new OracleYearToMonthType(from is "YEAR" ? leading : Math.Max(2, Digits(PowerOfTen(leading) / 12)));
        return new OracleDayToSecondType(perDay is { } unit ? Math.Max(2, Digits(PowerOfTen(leading) / unit)) : leading, fraction);

        static long PowerOfTen(int digits) => (long)Math.Pow(10, digits);
        static int Digits(long value) => value.ToString(CultureInfo.InvariantCulture).Length;
    }

    /// <summary>CHAR(n), its length in the session's unit when every character is one byte.</summary>
    public static OracleType TypeOf(string value, bool isNational, OracleLengthSemantics session) {
        var length = isNational ? value.Length : value.EnumerateRunes().Count();
        var kind = isNational ? OracleCharacterKind.NChar : OracleCharacterKind.Char;
        return length is < 1 or > OracleType.MaxLength ? new OracleCharacterType(kind)
            : new OracleCharacterType(kind, length, isNational || Ascii.IsValid(value) || session is OracleLengthSemantics.Char
                ? OracleLengthSemantics.Session : OracleLengthSemantics.Char);
    }

    public static bool Fits(string value, OracleCharacterType type, OracleLengthSemantics session) {
        if (type.Length is not { } limit)
            return true;
        if (type.IsNational)
            return value.Length <= limit;
        var unit = type.Semantics is OracleLengthSemantics.Session ? session : type.Semantics;
        var characters = value.EnumerateRunes().Count();
        // A character is at most 4 bytes.
        return (unit is OracleLengthSemantics.Char || Ascii.IsValid(value) ? characters : 4 * characters) <= limit;
    }
}
