using Poly.Interpretation.Contracts;

namespace Poly.Extensions.PlSql;

/// <summary>Maps an Oracle type's own facts to the one shared contract-scalar vocabulary.</summary>
internal static class OracleContractFieldMapping {
    public static OracleType Normalize(OracleType type, OracleLengthSemantics session) => type switch {
        OracleCharacterType { Length: not null, Semantics: OracleLengthSemantics.Session, IsNational: false } text =>
            new OracleCharacterType(text.Kind, text.Length, session) { NotNull = text.NotNull },
        _ => type,
    };

    public static (ContractScalar Scalar, ContractBounds Bounds, bool Supported, string? GapCode) Map(OracleType? type) {
        if (type is null)
            return (new ContractScalar("oracle", "UNKNOWN", ContractScalarFamily.Unknown), new ContractBounds(), false, "unknown-column-type");
        return type switch {
            OracleCharacterType text => Character(text),
            OracleRawType raw => (new ContractScalar("oracle", "RAW", ContractScalarFamily.Binary), Bounds(raw.Length, ContractLengthUnit.Byte), true, null),
            OracleNumberType number => (new ContractScalar("oracle", "NUMBER", ContractScalarFamily.Decimal),
                number.Precision is { } precision
                    ? new ContractBounds(Precision: precision, Scale: number.Scale)
                    : new ContractBounds(), true, null),
            OracleTimestampType timestamp => timestamp.TimeZone switch {
                OracleTimeZone.None => (new ContractScalar("oracle", "TIMESTAMP", ContractScalarFamily.Timestamp), new ContractBounds(), true, null),
                OracleTimeZone.WithTimeZone => (new ContractScalar("oracle", "TIMESTAMP WITH TIME ZONE", ContractScalarFamily.TimestampWithTimeZone), new ContractBounds(), true, null),
                OracleTimeZone.WithLocalTimeZone => (new ContractScalar("oracle", "TIMESTAMP WITH LOCAL TIME ZONE", ContractScalarFamily.TimestampWithTimeZone), new ContractBounds(), true, null),
                var other => throw new ArgumentOutOfRangeException(nameof(type), other, "Unknown Oracle timestamp time zone."),
            },
            OracleYearToMonthType => (new ContractScalar("oracle", "INTERVAL YEAR TO MONTH", ContractScalarFamily.Interval), new ContractBounds(), true, null),
            OracleDayToSecondType => (new ContractScalar("oracle", "INTERVAL DAY TO SECOND", ContractScalarFamily.Interval), new ContractBounds(), true, null),
            OracleIntegerRangeType => (new ContractScalar("oracle", "INTEGER_RANGE", ContractScalarFamily.Integer), new ContractBounds(), true, null),
            OracleSimpleType simple => Simple(simple.Kind),
            _ => Unsupported(),
        };
    }

    private static (ContractScalar Scalar, ContractBounds Bounds, bool Supported, string? GapCode) Character(OracleCharacterType text) {
        var (name, family) = text.Kind switch {
            OracleCharacterKind.Varchar2 => ("VARCHAR2", ContractScalarFamily.Text),
            OracleCharacterKind.Char => ("CHAR", ContractScalarFamily.Text),
            OracleCharacterKind.NVarchar2 => ("NVARCHAR2", ContractScalarFamily.Text),
            OracleCharacterKind.NChar => ("NCHAR", ContractScalarFamily.Text),
            var other => throw new ArgumentOutOfRangeException(nameof(text), other, "Unknown Oracle character kind."),
        };
        var bounds = text.Length is { } length
            ? new ContractBounds(length, text.Semantics == OracleLengthSemantics.Char ? ContractLengthUnit.Char : ContractLengthUnit.Byte)
            : new ContractBounds();
        return (new ContractScalar("oracle", name, family), bounds, true, null);
    }

    private static (ContractScalar Scalar, ContractBounds Bounds, bool Supported, string? GapCode) Simple(OracleSimpleKind kind) {
        var (name, family) = kind switch {
            OracleSimpleKind.Clob => ("CLOB", ContractScalarFamily.Text),
            OracleSimpleKind.NClob => ("NCLOB", ContractScalarFamily.Text),
            OracleSimpleKind.Long => ("LONG", ContractScalarFamily.Text),
            OracleSimpleKind.PlsInteger => ("PLS_INTEGER", ContractScalarFamily.Integer),
            OracleSimpleKind.SimpleInteger => ("SIMPLE_INTEGER", ContractScalarFamily.Integer),
            OracleSimpleKind.BinaryFloat => ("BINARY_FLOAT", ContractScalarFamily.Float),
            OracleSimpleKind.BinaryDouble => ("BINARY_DOUBLE", ContractScalarFamily.Float),
            OracleSimpleKind.Date => ("DATE", ContractScalarFamily.Date),
            OracleSimpleKind.Blob => ("BLOB", ContractScalarFamily.Binary),
            OracleSimpleKind.RowId => ("ROWID", ContractScalarFamily.Other),
            OracleSimpleKind.URowId => ("UROWID", ContractScalarFamily.Other),
            OracleSimpleKind.Boolean => ("BOOLEAN", ContractScalarFamily.Boolean),
            var other => throw new ArgumentOutOfRangeException(nameof(kind), other, "Unknown Oracle simple kind."),
        };
        return (new ContractScalar("oracle", name, family), new ContractBounds(), true, null);
    }

    private static ContractBounds Bounds(int? length, ContractLengthUnit unit) =>
        length is { } value ? new ContractBounds(value, unit) : new ContractBounds();

    private static (ContractScalar Scalar, ContractBounds Bounds, bool Supported, string? GapCode) Unsupported() =>
        (new ContractScalar("oracle", "OTHER", ContractScalarFamily.Unknown), new ContractBounds(), false, "unsupported-oracle-type");
}
