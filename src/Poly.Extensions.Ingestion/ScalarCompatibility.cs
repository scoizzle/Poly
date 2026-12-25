using Poly.Interpretation.Contracts;

namespace Poly.Extensions.Ingestion;

internal enum CSharpScalarType {
    String,
    Char,
    Boolean,
    SByte,
    Byte,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Single,
    Double,
    Decimal,
    DateTime,
    DateTimeOffset,
    TimeSpan,
    ByteArray,
    Guid,
    Object,
    Other,
    Unknown,
}

internal enum OracleScalarType {
    Varchar2,
    Char,
    Nvarchar2,
    Nchar,
    Clob,
    Nclob,
    Long,
    Number,
    PlsInteger,
    SimpleInteger,
    BinaryFloat,
    BinaryDouble,
    Date,
    Timestamp,
    TimestampWithTimeZone,
    TimestampWithLocalTimeZone,
    IntervalYearToMonth,
    IntervalDayToSecond,
    Raw,
    Blob,
    Rowid,
    Urowid,
    Boolean,
    IntegerRange,
    Other,
    Unknown,
}

internal static class ScalarNameParser {
    public static bool TryParseCSharp(string name, out CSharpScalarType type) {
        CSharpScalarType? parsed = name switch {
            "String" => CSharpScalarType.String,
            "Char" => CSharpScalarType.Char,
            "Boolean" => CSharpScalarType.Boolean,
            "SByte" => CSharpScalarType.SByte,
            "Byte" => CSharpScalarType.Byte,
            "Int16" => CSharpScalarType.Int16,
            "UInt16" => CSharpScalarType.UInt16,
            "Int32" => CSharpScalarType.Int32,
            "UInt32" => CSharpScalarType.UInt32,
            "Int64" => CSharpScalarType.Int64,
            "UInt64" => CSharpScalarType.UInt64,
            "Single" => CSharpScalarType.Single,
            "Double" => CSharpScalarType.Double,
            "Decimal" => CSharpScalarType.Decimal,
            "DateTime" => CSharpScalarType.DateTime,
            "DateTimeOffset" => CSharpScalarType.DateTimeOffset,
            "TimeSpan" => CSharpScalarType.TimeSpan,
            "Byte[]" => CSharpScalarType.ByteArray,
            "Guid" => CSharpScalarType.Guid,
            "Object" => CSharpScalarType.Object,
            "Other" => CSharpScalarType.Other,
            "Unknown" => CSharpScalarType.Unknown,
            _ => null,
        };
        type = parsed ?? CSharpScalarType.Unknown;
        return parsed is not null;
    }

    public static bool TryParseOracle(string name, out OracleScalarType type) {
        OracleScalarType? parsed = name switch {
            "VARCHAR2" => OracleScalarType.Varchar2,
            "CHAR" => OracleScalarType.Char,
            "NVARCHAR2" => OracleScalarType.Nvarchar2,
            "NCHAR" => OracleScalarType.Nchar,
            "CLOB" => OracleScalarType.Clob,
            "NCLOB" => OracleScalarType.Nclob,
            "LONG" => OracleScalarType.Long,
            "NUMBER" => OracleScalarType.Number,
            "PLS_INTEGER" => OracleScalarType.PlsInteger,
            "SIMPLE_INTEGER" => OracleScalarType.SimpleInteger,
            "BINARY_FLOAT" => OracleScalarType.BinaryFloat,
            "BINARY_DOUBLE" => OracleScalarType.BinaryDouble,
            "DATE" => OracleScalarType.Date,
            "TIMESTAMP" => OracleScalarType.Timestamp,
            "TIMESTAMP WITH TIME ZONE" => OracleScalarType.TimestampWithTimeZone,
            "TIMESTAMP WITH LOCAL TIME ZONE" => OracleScalarType.TimestampWithLocalTimeZone,
            "INTERVAL YEAR TO MONTH" => OracleScalarType.IntervalYearToMonth,
            "INTERVAL DAY TO SECOND" => OracleScalarType.IntervalDayToSecond,
            "RAW" => OracleScalarType.Raw,
            "BLOB" => OracleScalarType.Blob,
            "ROWID" => OracleScalarType.Rowid,
            "UROWID" => OracleScalarType.Urowid,
            "BOOLEAN" => OracleScalarType.Boolean,
            "INTEGER_RANGE" => OracleScalarType.IntegerRange,
            "OTHER" => OracleScalarType.Other,
            "UNKNOWN" => OracleScalarType.Unknown,
            _ => null,
        };
        type = parsed ?? OracleScalarType.Unknown;
        return parsed is not null;
    }
}

/// <summary>
/// The one closed cross-language compatibility table: a canonical C# scalar mapped to an Oracle scalar.
/// Unknown systems, unparsed names and unclassified scalars never guess a verdict.
/// </summary>
public sealed class CSharpOracleTypeCompatibility : IContractTypeCompatibility {
    private CSharpOracleTypeCompatibility() { }

    public static CSharpOracleTypeCompatibility Instance { get; } = new();

    public ContractTypeVerdict Compare(ContractScalar local, ContractScalar remote) =>
        Compare(local, remote, new ContractBounds(), new ContractBounds());

    public ContractTypeVerdict Compare(
        ContractScalar local, ContractScalar remote, ContractBounds localBounds, ContractBounds remoteBounds) {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(localBounds);
        ArgumentNullException.ThrowIfNull(remoteBounds);
        if (local.TypeSystem != "csharp" || remote.TypeSystem != "oracle")
            return ContractTypeVerdict.Unknown;
        if (!ScalarNameParser.TryParseCSharp(local.Name, out var csharp)
            || !ScalarNameParser.TryParseOracle(remote.Name, out var oracle))
            return ContractTypeVerdict.Unknown;
        if (csharp is CSharpScalarType.Object or CSharpScalarType.Other or CSharpScalarType.Unknown
            || oracle is OracleScalarType.Other or OracleScalarType.Unknown)
            return ContractTypeVerdict.Unknown;
        var verdict = CompareParsed(csharp, oracle);
        // A declared fractional scale cannot hold an integral C# value exactly. CLR capacity is never inferred:
        // only the declared Oracle scale drives this verdict.
        if (verdict == ContractTypeVerdict.Same
            && (csharp is CSharpScalarType.SByte or CSharpScalarType.Byte or CSharpScalarType.Int16
                or CSharpScalarType.UInt16 or CSharpScalarType.Int32 or CSharpScalarType.UInt32
                or CSharpScalarType.Int64 or CSharpScalarType.UInt64)
            && oracle == OracleScalarType.Number
            && remoteBounds.Scale is { } scale && scale != 0)
            return ContractTypeVerdict.Lossy;
        return verdict;
    }

    private static ContractTypeVerdict CompareParsed(CSharpScalarType local, OracleScalarType remote) => local switch {
        CSharpScalarType.String or CSharpScalarType.Char => remote is OracleScalarType.Varchar2
            or OracleScalarType.Char or OracleScalarType.Nvarchar2 or OracleScalarType.Nchar
            or OracleScalarType.Clob or OracleScalarType.Nclob or OracleScalarType.Long
            ? ContractTypeVerdict.Same : ContractTypeVerdict.CrossFamily,
        CSharpScalarType.Boolean => remote is OracleScalarType.Boolean
            ? ContractTypeVerdict.Same : ContractTypeVerdict.CrossFamily,
        CSharpScalarType.SByte or CSharpScalarType.Byte or CSharpScalarType.Int16 or CSharpScalarType.UInt16
            or CSharpScalarType.Int32 or CSharpScalarType.UInt32 or CSharpScalarType.Int64 or CSharpScalarType.UInt64 =>
            remote is OracleScalarType.Number or OracleScalarType.PlsInteger or OracleScalarType.SimpleInteger
                or OracleScalarType.IntegerRange
                ? ContractTypeVerdict.Same
                : remote is OracleScalarType.BinaryFloat or OracleScalarType.BinaryDouble
                    ? ContractTypeVerdict.Lossy : ContractTypeVerdict.CrossFamily,
        CSharpScalarType.Decimal => remote is OracleScalarType.Number
            ? ContractTypeVerdict.Same
            : remote is OracleScalarType.BinaryFloat or OracleScalarType.BinaryDouble
                or OracleScalarType.PlsInteger or OracleScalarType.SimpleInteger or OracleScalarType.IntegerRange
                ? ContractTypeVerdict.Lossy : ContractTypeVerdict.CrossFamily,
        CSharpScalarType.Single => remote is OracleScalarType.BinaryFloat
            ? ContractTypeVerdict.Same
            : remote is OracleScalarType.BinaryDouble
                ? ContractTypeVerdict.Widening
                : remote is OracleScalarType.Number or OracleScalarType.PlsInteger or OracleScalarType.SimpleInteger
                    or OracleScalarType.IntegerRange
                    ? ContractTypeVerdict.Lossy : ContractTypeVerdict.CrossFamily,
        CSharpScalarType.Double => remote is OracleScalarType.BinaryDouble
            ? ContractTypeVerdict.Same
            : remote is OracleScalarType.BinaryFloat
                ? ContractTypeVerdict.Narrowing
                : remote is OracleScalarType.Number or OracleScalarType.PlsInteger or OracleScalarType.SimpleInteger
                    or OracleScalarType.IntegerRange
                    ? ContractTypeVerdict.Lossy : ContractTypeVerdict.CrossFamily,
        CSharpScalarType.DateTime => remote is OracleScalarType.Date or OracleScalarType.Timestamp
            ? ContractTypeVerdict.Same : ContractTypeVerdict.CrossFamily,
        CSharpScalarType.DateTimeOffset => remote is OracleScalarType.TimestampWithTimeZone
            or OracleScalarType.TimestampWithLocalTimeZone
            ? ContractTypeVerdict.Same
            : remote is OracleScalarType.Date or OracleScalarType.Timestamp
                ? ContractTypeVerdict.Lossy : ContractTypeVerdict.CrossFamily,
        CSharpScalarType.TimeSpan => remote is OracleScalarType.IntervalDayToSecond
            ? ContractTypeVerdict.Same : ContractTypeVerdict.CrossFamily,
        CSharpScalarType.ByteArray => remote is OracleScalarType.Raw or OracleScalarType.Blob
            ? ContractTypeVerdict.Same : ContractTypeVerdict.CrossFamily,
        CSharpScalarType.Guid => remote is OracleScalarType.Raw or OracleScalarType.Blob
            ? ContractTypeVerdict.Same : ContractTypeVerdict.CrossFamily,
        CSharpScalarType.Object or CSharpScalarType.Other or CSharpScalarType.Unknown => ContractTypeVerdict.Unknown,
        var other => throw new ArgumentOutOfRangeException(nameof(local), other, "Unknown C# scalar."),
    };
}
