using System.Globalization;
using System.Numerics;
using System.Text;

using Poly.Extensions.PlSql.Syntax;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>The exact value <c>Mantissa / 10^Scale</c>. The mantissa does not end in zero, so a whole number can have a negative
/// scale.</summary>
internal readonly record struct PlSqlNumber(BigInteger Mantissa, int Scale) {
    private static readonly BigInteger DecimalLimit = BigInteger.One << 96;

    /// <summary>How many digits the mantissa has.</summary>
    public int Digits => BigInteger.Abs(Mantissa).ToString(CultureInfo.InvariantCulture).Length;

    /// <summary>The value when it has no fraction.</summary>
    public BigInteger? Whole => Scale > 0 ? null : Mantissa * BigInteger.Pow(10, -Scale);

    /// <summary>Whether a PLS_INTEGER holds it.</summary>
    public bool IsInteger => Whole is { } whole && whole >= int.MinValue && whole <= int.MaxValue;

    public static PlSqlNumber operator -(PlSqlNumber value) => value with { Mantissa = -value.Mantissa };

    /// <summary>Null when a decimal does not hold it exactly.</summary>
    public decimal? ToDecimal() {
        var digits = BigInteger.Abs(Whole ?? Mantissa);
        if (digits >= DecimalLimit || Scale > 28)
            return null;
        var parts = decimal.GetBits((decimal)digits);
        return new(parts[0], parts[1], parts[2], Mantissa.Sign < 0, (byte)Math.Max(Scale, 0));
    }
}

/// <summary>What a literal's value fits in. A literal that fits its target is no conversion; one that does not has the
/// smallest type that holds it.</summary>
internal static class PlSqlLiterals {
    /// <summary>The value of a number literal without a type suffix. Null when Oracle does not hold it as written: it cuts more
    /// than 38 digits, and refuses an exponent outside -130 to 125.</summary>
    public static PlSqlNumber? NumberOf(string text) {
        var end = text.IndexOfAny(['e', 'E']);
        var exponent = 0;
        if (end >= 0 && (!int.TryParse(text.AsSpan(end + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent) || exponent is < -130 or > 125))
            return null;
        var written = end < 0 ? text : text[..end];
        var digits = written.Replace(".", "", StringComparison.Ordinal);
        var significant = digits.TrimEnd('0');
        var scale = (written.IndexOf('.') is var point and >= 0 ? written.Length - point - 1 : 0) - (digits.Length - significant.Length) - exponent;
        significant = significant.TrimStart('0');
        if (significant.Length == 0)
            return default(PlSqlNumber);
        return significant.Length > OracleNumberType.MaxPrecision || scale > 130 || significant.Length - scale > 126 ? null
            : new(BigInteger.Parse(significant, NumberStyles.None, CultureInfo.InvariantCulture), scale);
    }

    /// <summary>NUMBER(p,s) for exactly this value's digits; NUMBER when no precision and scale are.</summary>
    private static OracleNumberType ExactType(PlSqlNumber value) {
        // Zeros that end a whole number are digits of it, unless there are too many.
        var scale = value.Scale >= 0 || value.Digits - value.Scale <= OracleNumberType.MaxPrecision ? Math.Max(value.Scale, 0) : Math.Max(value.Scale, -84);
        var precision = value.Digits + scale - value.Scale;
        return precision <= OracleNumberType.MaxPrecision && scale <= 127 ? new(precision, scale) : OracleNumerics.Number;
    }

    public static bool Fits(PlSqlNumber value, OracleType type) => type switch {
        OracleNumberType { Precision: null } => true,
        // The digits in units of the target's last one.
        OracleNumberType { Precision: { } precision, Scale: { } scale } =>
            value.Mantissa.IsZero || (value.Scale <= scale && value.Digits + scale - value.Scale <= precision),
        OracleSimpleType { Kind: OracleSimpleKind.BinaryFloat } => IsExactBinary(value, bits: 24, maxBits: 128),
        OracleSimpleType { Kind: OracleSimpleKind.BinaryDouble } => IsExactBinary(value, bits: 53, maxBits: 1024),
        _ => OracleNumerics.IntegerRange(type) is var (low, high) && value.Whole is { } whole && whole >= low && whole <= high,
    };

    private static bool IsExactBinary(PlSqlNumber value, int bits, int maxBits) {
        var mantissa = BigInteger.Abs(value.Whole ?? value.Mantissa);
        if (value.Scale > 0) {
            // A tenth is a half of a fifth, and only fifths are not binary fractions.
            var fifths = BigInteger.Pow(5, value.Scale);
            if (mantissa % fifths != 0)
                return false;
            mantissa /= fifths;
        }
        if (mantissa.GetBitLength() > maxBits)
            return false;
        while (!mantissa.IsZero && mantissa.IsEven)
            mantissa >>= 1;
        return mantissa.GetBitLength() <= bits;
    }

    /// <summary>What the literal is for a target that is a number: the target when the value fits, else its own type.</summary>
    public static OracleType TypeFor(PlSqlNumber value, OracleType target) =>
        Fits(value, target) ? target
        : OracleNumerics.IntegerRange(target) is not null && value.IsInteger ? OracleNumerics.OfRank(OracleNumerics.Integer)
        : ExactType(value);

    /// <summary>What a number literal is before anything decides its type.</summary>
    public static OracleType TypeOf(PlSqlNumber? value) => OracleNumerics.OfRank(value is { IsInteger: true } ? OracleNumerics.Integer : OracleNumerics.Decimal);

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
