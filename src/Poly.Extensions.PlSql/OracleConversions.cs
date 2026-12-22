using System.Globalization;

using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

using static Poly.Extensions.PlSql.OracleConversionCategories;
using static Poly.Interpretation.Analysis.Semantics.ConversionTraits;

namespace Poly.Extensions.PlSql;

/// <summary>One implicit conversion. <paramref name="IsSubtype"/> is a pair PL/SQL assigns with no conversion, because
/// the target only relaxes the source's constraint.</summary>
internal readonly record struct OracleConversion(string Category, ConversionTraits Traits, bool IsSubtype = false);

/// <summary>
/// The one owner of PL/SQL's implicit conversions between two different types. The pairs are the union of "Implicit Type
/// Conversion Matrix" (Oracle Database SQL Language Reference 19c, Table 2-8) and "Possible Implicit PL/SQL Data Type
/// Conversions" (PL/SQL Language Reference 11.1, Table 3-10), with two differences: the pairs PL/SQL assigns although
/// neither table lists them (between DATE and the timestamps, between ROWID and UROWID) are here, and the pairs of
/// <see cref="OracleContested.Conversion"/> are not. Every other pair is null, as is any pair with a BOOLEAN, an unresolved
/// anchor or another system's type. The traits hold for every value the source type admits.
/// </summary>
internal static class OracleConversions {
    /// <summary>A LONG variable holds 32760 bytes in the database character set.</summary>
    private static readonly OracleCharacterType LongText = new(OracleCharacterKind.Varchar2, 32760, OracleLengthSemantics.Byte);

    /// <summary>An extended ROWID's text.</summary>
    private const int RowIdCharacters = 18;

    public static OracleConversion? Find(ITypeDefinition source, ITypeDefinition target) {
        if (source is not OracleType from || target is not OracleType to || from.Equals(to) || OracleContested.Conversion(from, to))
            return null;
        var found = FindValue(from, to);
        if (found is not { } conversion || !to.NotNull || from.NotNull)
            return found;
        // NULL is one more source value the target does not hold.
        return new(conversion switch {
            { Category: NumericWidening } => NumericNarrowing,
            { IsSubtype: true } => NotNull,
            _ => conversion.Category,
        }, conversion.Traits | MayFail);
    }

    private static OracleType WithNull(OracleType type) => type with { NotNull = false };

    /// <summary>The conversion of every value but NULL.</summary>
    private static OracleConversion? FindValue(OracleType from, OracleType to) {
        if (from is not OracleAnchorType && WithNull(from).Equals(WithNull(to)))
            return new(OracleNumerics.Is(to) ? NumericWidening : Identity, None, IsSubtype: true);
        return from switch {
            OracleCharacterType text => FromText(text, to),
            OracleNumberType or OracleIntegerRangeType => FromNumeric(from, to),
            OracleTimestampType timestamp => FromTimestamp(timestamp, to),
            OracleYearToMonthType interval => FromYearToMonth(interval, to),
            OracleDayToSecondType interval => FromDayToSecond(interval, to),
            OracleRawType raw => FromRaw(raw, to),
            OracleSimpleType simple => simple.Kind switch {
                OracleSimpleKind.Clob or OracleSimpleKind.NClob => FromClob(simple.Kind is OracleSimpleKind.NClob, to),
                OracleSimpleKind.Long => FromLong(to),
                OracleSimpleKind.PlsInteger or OracleSimpleKind.SimpleInteger
                    or OracleSimpleKind.BinaryFloat or OracleSimpleKind.BinaryDouble => FromNumeric(from, to),
                OracleSimpleKind.Date => FromDate(to),
                OracleSimpleKind.Blob => to is OracleRawType ? new(BlobToRaw, MayFail) : null,
                OracleSimpleKind.RowId or OracleSimpleKind.URowId => FromRowId(simple.Kind, to),
                OracleSimpleKind.Boolean => null,
            },
            OracleAnchorType => null,
        };
    }

    private static OracleConversion? FromText(OracleCharacterType from, OracleType to) => to switch {
        OracleCharacterType text => TextToText(from, text),
        OracleSimpleType { Kind: OracleSimpleKind.Clob or OracleSimpleKind.NClob } => new(CharToClob, CharacterSetLoss(from, to)),
        OracleSimpleType { Kind: OracleSimpleKind.Long } =>
            new(CharToLong, When(!Fits(from, LongText), MayFail) | CharacterSetLoss(from, to)),
        // An unconstrained NUMBER keeps every digit of a text too short to exceed its precision; any other target rounds.
        _ when OracleNumerics.Is(to) => new(CharToNumber, MayFail | EnvironmentDependent
            | When(!(to is OracleNumberType { Precision: null } && from.Length <= OracleNumberType.MaxPrecision), Lossy)),
        OracleSimpleType { Kind: OracleSimpleKind.Date } => new(CharToDate, MayFail | EnvironmentDependent),
        OracleTimestampType => new(CharToTimestamp, MayFail | EnvironmentDependent),
        OracleYearToMonthType or OracleDayToSecondType => new(CharToInterval, MayFail),
        OracleRawType => new(CharToRaw, MayFail),
        OracleSimpleType { Kind: OracleSimpleKind.RowId or OracleSimpleKind.URowId } => new(CharToRowid, MayFail),
        _ => null,
    };

    private static OracleConversion TextToText(OracleCharacterType from, OracleCharacterType to) {
        var fits = Fits(from, to);
        if (from.IsNational != to.IsNational)
            return new(CharCharset, When(!fits, MayFail) | CharacterSetLoss(from, to));
        // A CHAR value is a VARCHAR2 value; a VARCHAR2 value becomes a CHAR one by padding.
        if (fits)
            return new(CharWidening, None, IsSubtype: from.Kind == to.Kind || to.Kind is OracleCharacterKind.Varchar2 or OracleCharacterKind.NVarchar2);
        return new(from.Length is null ? CharNarrowingUnproven : CharNarrowing, MayFail);
    }

    /// <summary>Whether every source text is within the target's length. A character is at most 4 bytes, and at most two
    /// of a national type's units.</summary>
    private static bool Fits(OracleCharacterType from, OracleCharacterType to) {
        if (to.Length is not { } limit)
            return true;
        if (from.Length is not { } length)
            return false;
        if (to.IsNational && !from.IsNational && from.Semantics is not OracleLengthSemantics.Byte)
            return 2 * length <= limit;
        var sameUnitOrSmaller = from.Semantics is OracleLengthSemantics.Byte || to.Semantics is OracleLengthSemantics.Char
            || from.Semantics == to.Semantics;
        return (sameUnitOrSmaller ? length : 4 * length) <= limit;
    }

    /// <summary>The database character set need not hold every national character.</summary>
    private static ConversionTraits CharacterSetLoss(OracleType from, OracleType to) => When(IsNational(from) && !IsNational(to), Lossy);

    private static bool IsNational(OracleType type) =>
        type is OracleCharacterType { IsNational: true } or OracleSimpleType { Kind: OracleSimpleKind.NClob };

    private static OracleConversion? FromClob(bool national, OracleType to) {
        var loss = When(national && !IsNational(to), Lossy);
        return to switch {
            OracleCharacterType => new(ClobToChar, MayFail | loss),
            OracleSimpleType { Kind: OracleSimpleKind.Clob or OracleSimpleKind.NClob } => new(ClobCharset, loss),
            OracleSimpleType { Kind: OracleSimpleKind.Long } => new(ClobToLong, MayFail | loss),
            _ => null,
        };
    }

    private static OracleConversion? FromLong(OracleType to) => to switch {
        OracleCharacterType => new(LongToChar, MayFail),
        OracleSimpleType { Kind: OracleSimpleKind.Clob or OracleSimpleKind.NClob } => new(LongToClob, None),
        OracleRawType => new(CharToRaw, MayFail),
        _ => null,
    };

    private static OracleConversion? FromRaw(OracleRawType from, OracleType to) => to switch {
        OracleRawType raw => raw.Length is not { } limit || from.Length <= limit
            ? new(RawWidening, None, IsSubtype: true)
            : new(from.Length is null ? RawNarrowingUnproven : RawNarrowing, MayFail),
        OracleSimpleType { Kind: OracleSimpleKind.Blob } => new(RawToBlob, None),
        _ when TextLimit(to) is { } characters => new(RawToChar, When(!(2 * from.Length <= characters), MayFail)),
        _ => null,
    };

    private static OracleConversion? FromRowId(OracleSimpleKind from, OracleType to) => to switch {
        OracleCharacterType => new(RowidToChar, When(from is OracleSimpleKind.URowId || TextLimit(to) < RowIdCharacters, MayFail)),
        OracleSimpleType { Kind: OracleSimpleKind.URowId } => new(RowidWidening, None),
        OracleSimpleType { Kind: OracleSimpleKind.RowId } => new(RowidNarrowing, MayFail),
        _ => null,
    };

    /// <summary>How many ASCII characters a text type or LONG holds; null for another type.</summary>
    private static int? TextLimit(OracleType type) => type switch {
        OracleCharacterType text => text.Length ?? OracleType.MaxLength,
        OracleSimpleType { Kind: OracleSimpleKind.Long } => LongText.Length,
        _ => null,
    };

    private static OracleConversion? FromDate(OracleType to) => to switch {
        // The default NLS_DATE_FORMAT renders neither the time nor the century.
        _ when TextLimit(to) is not null => new(DateToChar, MayFail | EnvironmentDependent | Lossy),
        // A zone comes from the session, and a local time its clock skips is an error.
        OracleTimestampType { TimeZone: var zone } =>
            new(DateToTimestamp, When(zone is not OracleTimeZone.None, EnvironmentDependent | MayFail)),
        _ => null,
    };

    private static OracleConversion? FromTimestamp(OracleTimestampType from, OracleType to) => to switch {
        _ when TextLimit(to) is not null => new(TimestampToChar, MayFail | EnvironmentDependent | Lossy),
        OracleSimpleType { Kind: OracleSimpleKind.Date } => new(TimestampToDate, from.TimeZone switch {
            OracleTimeZone.None => When(from.FractionalSeconds > 0, Lossy),
            OracleTimeZone.WithTimeZone => Lossy,
            OracleTimeZone.WithLocalTimeZone => Lossy | EnvironmentDependent,
        }),
        OracleTimestampType timestamp => TimestampToTimestamp(from, timestamp),
        _ => null,
    };

    private static OracleConversion TimestampToTimestamp(OracleTimestampType from, OracleTimestampType to) {
        var rounding = When(to.FractionalSeconds < from.FractionalSeconds, Lossy);
        if (from.TimeZone == to.TimeZone)
            return rounding is None ? new(TimestampWidening, None, IsSubtype: true) : new(TimestampNarrowing, rounding);
        return new(TimestampZone, rounding | from.TimeZone switch {
            OracleTimeZone.None => EnvironmentDependent | MayFail,
            OracleTimeZone.WithTimeZone => Lossy,
            OracleTimeZone.WithLocalTimeZone => EnvironmentDependent | When(to.TimeZone is OracleTimeZone.None, Lossy),
        });
    }

    private static OracleConversion? FromYearToMonth(OracleYearToMonthType from, OracleType to) => to switch {
        _ when TextLimit(to) is not null => new(IntervalToChar, MayFail),
        OracleYearToMonthType interval => Interval(When(interval.YearPrecision < from.YearPrecision, MayFail)),
        _ => null,
    };

    private static OracleConversion? FromDayToSecond(OracleDayToSecondType from, OracleType to) => to switch {
        _ when TextLimit(to) is not null => new(IntervalToChar, MayFail),
        // Rounding the fraction can carry into the days.
        OracleDayToSecondType interval => Interval(interval.FractionalSeconds < from.FractionalSeconds
            ? Lossy | When(interval.DayPrecision <= from.DayPrecision, MayFail)
            : When(interval.DayPrecision < from.DayPrecision, MayFail)),
        _ => null,
    };

    private static OracleConversion Interval(ConversionTraits traits) =>
        traits is None ? new(IntervalWidening, None, IsSubtype: true) : new(IntervalNarrowing, traits);

    private static bool IsBinary(OracleType type) =>
        type is OracleSimpleType { Kind: OracleSimpleKind.BinaryFloat or OracleSimpleKind.BinaryDouble };

    private static OracleConversion? FromNumeric(OracleType from, OracleType to) {
        if (TextLimit(to) is { } characters) {
            return OracleNumerics.IntegerRange(from) is var (low, high)
                ? new(NumberToChar, When(Math.Max(Width(low), Width(high)) > characters, MayFail))
                // The session decides the decimal separator, and with it the text's length.
                : new(NumberToChar, MayFail | EnvironmentDependent | When(IsBinary(from), Lossy));
        }
        if (!OracleNumerics.Is(to))
            return null;
        if (from is OracleNumberType { Precision: null } && to is OracleNumberType)
            return new(NumericNarrowingUnproven, Lossy | MayFail);
        var traits = NumericTraits(from, to);
        if (traits.HasFlag(Lossy))
            return new(NumericLossy, traits);
        if (traits.HasFlag(MayFail))
            return new(NumericNarrowing, traits);
        return new(NumericWidening, traits, IsSubtype: (from, to) is (OracleNumberType, OracleNumberType)
            || (OracleNumerics.IntegerRange(from) is not null && OracleNumerics.IntegerRange(to) is not null));
    }

    private static ConversionTraits NumericTraits(OracleType from, OracleType to) {
        // NaN and infinity are in neither NUMBER nor an integer.
        if (IsBinary(from) && !IsBinary(to))
            return Lossy | MayFail;
        return to switch {
            OracleNumberType { Precision: null } => None,
            OracleNumberType { Precision: { } precision, Scale: { } scale } => DigitsOf(from) is var (digits, sourceScale)
                ? When(scale < sourceScale, Lossy)
                    // Rounding can carry into a new digit: 9.9 becomes 10.
                    | When(precision - scale < digits || (scale < sourceScale && precision - scale <= digits), MayFail)
                : Lossy | MayFail,
            _ when OracleNumerics.IntegerRange(to) is var (low, high) => ToInteger(from, low, high),
            OracleSimpleType { Kind: OracleSimpleKind.BinaryFloat } => When(!IsExactInteger(from, digits: 7), Lossy),
            _ => When(from is not OracleSimpleType { Kind: OracleSimpleKind.BinaryFloat } && !IsExactInteger(from, digits: 15), Lossy),
        };
    }

    private static ConversionTraits ToInteger(OracleType from, long low, long high) {
        if (OracleNumerics.IntegerRange(from) is var (sourceLow, sourceHigh))
            return When(sourceLow < low || sourceHigh > high, MayFail);
        if (DigitsOf(from) is not var (digits, scale))
            return Lossy | MayFail;
        // The largest magnitude after rounding, which can carry: 9.9 becomes 10. More than ten digits are in no range.
        var reach = digits < 0 ? 0 : (long)Math.Pow(10, Math.Min(digits, 11)) - (scale > 0 ? 0 : 1);
        return When(scale > 0, Lossy) | When(-reach < low || reach > high, MayFail);
    }

    private static bool IsExactInteger(OracleType from, int digits) =>
        DigitsOf(from) is var (integerDigits, scale) && scale <= 0 && integerDigits <= digits;

    /// <summary>The digits before the point and the scale; null when they are not bounded.</summary>
    private static (int Digits, int Scale)? DigitsOf(OracleType type) => type switch {
        OracleNumberType { Precision: { } precision, Scale: { } scale } => (precision - scale, scale),
        _ when OracleNumerics.IntegerRange(type) is var (low, high) => (Math.Max(Width(-Math.Abs(low)), Width(-Math.Abs(high))) - 1, 0),
        _ => null,
    };

    /// <summary>The characters of an integer's text, its sign included.</summary>
    private static int Width(long value) => value.ToString(CultureInfo.InvariantCulture).Length;

    private static ConversionTraits When(bool condition, ConversionTraits traits) => condition ? traits : None;
}
