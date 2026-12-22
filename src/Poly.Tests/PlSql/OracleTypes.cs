using System.Globalization;
using System.Text.RegularExpressions;

using Poly.Extensions.PlSql;

namespace Poly.Tests.PlSql;

/// <summary>Builds an Oracle type from its spelling, so a test table reads as PL/SQL.</summary>
internal static partial class OracleTypes {
    public static OracleType T(string spelling) {
        if (OracleTypeSystem.Shared.Bind(spelling) is OracleType bound)
            return bound;
        if (spelling.EndsWith(" NOT NULL", StringComparison.Ordinal))
            return T(spelling[..^" NOT NULL".Length]) with { NotNull = true };
        if (spelling.StartsWith("PLS_INTEGER RANGE ", StringComparison.Ordinal)
            && spelling["PLS_INTEGER RANGE ".Length..].Split("..") is [var low, var high])
            return new OracleIntegerRangeType(int.Parse(low, CultureInfo.InvariantCulture), int.Parse(high, CultureInfo.InvariantCulture));
        var match = Spelling.Match(spelling);
        if (!match.Success)
            throw new ArgumentException($"'{spelling}' is not a type this parser reads.", nameof(spelling));
        int? Number(string group) =>
            match.Groups[group] is { Success: true, Value: var text } ? int.Parse(text, CultureInfo.InvariantCulture) : null;
        var unit = match.Groups["unit"].Value switch {
            "BYTE" => OracleLengthSemantics.Byte,
            "CHAR" => OracleLengthSemantics.Char,
            _ => OracleLengthSemantics.Session,
        };
        OracleCharacterType Text(OracleCharacterKind kind) => new(kind, Number("a"), unit);
        return match.Groups["word"].Value switch {
            "VARCHAR2" => Text(OracleCharacterKind.Varchar2),
            "CHAR" => Text(OracleCharacterKind.Char),
            "NVARCHAR2" => Text(OracleCharacterKind.NVarchar2),
            "NCHAR" => Text(OracleCharacterKind.NChar),
            "NUMBER" => new OracleNumberType(Number("a"), Number("b")),
            "RAW" => new OracleRawType(Number("a")),
            "TIMESTAMP" => new OracleTimestampType(match.Groups["zone"].Value switch {
                " WITH TIME ZONE" => OracleTimeZone.WithTimeZone,
                " WITH LOCAL TIME ZONE" => OracleTimeZone.WithLocalTimeZone,
                _ => OracleTimeZone.None,
            }, Number("a") ?? 6),
            "INTERVAL YEAR" => new OracleYearToMonthType(Number("a") ?? 2),
            "INTERVAL DAY" => new OracleDayToSecondType(Number("a") ?? 2, Number("f") ?? 6),
            _ => new OracleAnchorType(
                match.Groups["anchor"].Value == "ROWTYPE" ? OracleAnchorKind.RowType : OracleAnchorKind.Type,
                match.Groups["reference"].Value),
        };
    }

    [GeneratedRegex(@"^(?:(?<reference>[\w.]+)%(?<anchor>TYPE|ROWTYPE)|(?<word>VARCHAR2|CHAR|NVARCHAR2|NCHAR|NUMBER|RAW|TIMESTAMP|INTERVAL YEAR|INTERVAL DAY)(?:\((?<a>\d+)(?:,(?<b>-?\d+))?(?: (?<unit>BYTE|CHAR))?\))?(?<zone> WITH(?: LOCAL)? TIME ZONE)?(?: TO (?:MONTH|SECOND(?:\((?<f>\d+)\))?))?)$")]
    private static partial Regex Spelling { get; }
}
