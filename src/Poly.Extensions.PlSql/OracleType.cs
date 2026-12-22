using System.Runtime.CompilerServices;

using Poly.Introspection;

namespace Poly.Extensions.PlSql;

/// <summary>
/// An Oracle PL/SQL scalar type. Its value is its identity: two instances with the same facts are the same type, except
/// an <see cref="OracleAnchorType"/>. It declares no members, operators or conversions; <see cref="OracleTypeSystem"/>
/// decides what the types mean together.
/// </summary>
public closed record OracleType : ITypeDefinition {
    /// <summary>The longest text or raw value a PL/SQL variable holds.</summary>
    internal const int MaxLength = 32767;

    /// <summary>The type as Oracle spells it, without the parts that are Oracle's defaults.</summary>
    public string Name => NotNull ? NotNullSpelling : Spelling;

    /// <summary>Whether the type refuses NULL: a predefined subtype such as NATURALN, or a declaration or user subtype that
    /// says NOT NULL. It is part of the type's identity, because assigning NULL to it fails.</summary>
    public virtual bool NotNull { get; init; }

    /// <summary>The same values and NULL. SIMPLE_INTEGER cannot give up its NOT NULL, so it is PLS_INTEGER.</summary>
    internal OracleType OrNull => this is OracleSimpleType { Kind: OracleSimpleKind.SimpleInteger }
        ? new OracleSimpleType(OracleSimpleKind.PlsInteger) : this with { NotNull = false };

    private protected abstract string Spelling { get; }

    private protected virtual string NotNullSpelling => $"{Spelling} NOT NULL";

    ITypeSystem ITypeDefinition.System => OracleTypeSystem.Shared;
    string? ITypeDefinition.Namespace => null;
    ITypeDefinition? ITypeDefinition.BaseType => null;
    IEnumerable<ITypeDefinition> ITypeDefinition.Interfaces => [];
    IEnumerable<IParameter> ITypeDefinition.GenericParameters => [];
    IEnumerable<ITypeMember> ITypeDefinition.Members => [];
    IEnumerable<ITypeOperator> ITypeDefinition.Operators => [];

    // The conversions between built-in types are the type system's, not declarations of either end.
    IEnumerable<ITypeConversion> ITypeDefinition.Conversions => [];

    public sealed override string ToString() => Name;

    private protected static int InRange(int value, int min, int max, [CallerArgumentExpression(nameof(value))] string? name = null) {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, min, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, max, name);
        return value;
    }

    private protected static int? LengthOf(int? length) =>
        length is { } value ? InRange(value, 1, MaxLength, nameof(length)) : null;

    private protected static T Defined<T>(T value, [CallerArgumentExpression(nameof(value))] string? name = null)
        where T : struct, Enum =>
        Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(name, value, null);

    private protected static string Sized(string word, int? size) => size is { } value ? $"{word}({value})" : word;
}

public enum OracleCharacterKind {
    Varchar2,
    Char,
    NVarchar2,
    NChar,
}

/// <summary>What a character length counts. <see cref="Session"/> is a length written without a unit, which the
/// session's NLS_LENGTH_SEMANTICS decides.</summary>
public enum OracleLengthSemantics {
    Session,
    Byte,
    Char,
}

/// <summary>A character type. A null length is unconstrained, as a parameter's is; a CHAR declared without a length has
/// length 1, which the front end states.</summary>
public sealed record OracleCharacterType(
    OracleCharacterKind Kind, int? Length = null, OracleLengthSemantics Semantics = OracleLengthSemantics.Session) : OracleType {
    public OracleCharacterKind Kind { get; } = Defined(Kind);
    public int? Length { get; } = LengthOf(Length);

    /// <summary>What the length counts: always characters for a national type, and <see cref="OracleLengthSemantics.Session"/>
    /// when there is no length to count.</summary>
    public OracleLengthSemantics Semantics { get; } = (Defined(Semantics), IsNationalKind(Kind)) switch {
        (OracleLengthSemantics.Byte, true) => throw new ArgumentException("A national character type counts characters.", nameof(Semantics)),
        (_, true) => OracleLengthSemantics.Char,
        (var semantics, false) => Length is null ? OracleLengthSemantics.Session : semantics,
    };

    internal bool IsNational => IsNationalKind(Kind);

    private protected override string Spelling {
        get {
            var word = Kind switch {
                OracleCharacterKind.Varchar2 => "VARCHAR2",
                OracleCharacterKind.Char => "CHAR",
                OracleCharacterKind.NVarchar2 => "NVARCHAR2",
                OracleCharacterKind.NChar => "NCHAR",
            };
            if (Length is null || IsNational)
                return Sized(word, Length);
            return Semantics switch {
                OracleLengthSemantics.Session => $"{word}({Length})",
                OracleLengthSemantics.Byte => $"{word}({Length} BYTE)",
                OracleLengthSemantics.Char => $"{word}({Length} CHAR)",
            };
        }
    }

    private static bool IsNationalKind(OracleCharacterKind kind) =>
        kind is OracleCharacterKind.NVarchar2 or OracleCharacterKind.NChar;
}

/// <summary>NUMBER. A null precision is unconstrained; a precision without a scale has scale 0. FLOAT, REAL, DOUBLE PRECISION
/// and FLOAT(n) are the unconstrained NUMBER: their binary precision has no decimal precision and scale.</summary>
public sealed record OracleNumberType(int? Precision = null, int? Scale = null) : OracleType {
    internal const int MaxPrecision = 38;

    public int? Precision { get; } = Precision is { } precision ? InRange(precision, 1, MaxPrecision, nameof(Precision)) : null;

    public int? Scale { get; } = (Precision, Scale) switch {
        (null, null) => null,
        (null, _) => throw new ArgumentException("A scale needs a precision.", nameof(Scale)),
        (_, var scale) => InRange(scale ?? 0, -84, 127, nameof(Scale)),
    };

    private protected override string Spelling => Scale is null or 0 ? Sized("NUMBER", Precision) : $"NUMBER({Precision},{Scale})";
}

public enum OracleTimeZone {
    None,
    WithTimeZone,
    WithLocalTimeZone,
}

public sealed record OracleTimestampType(OracleTimeZone TimeZone = OracleTimeZone.None, int FractionalSeconds = 6) : OracleType {
    public OracleTimeZone TimeZone { get; } = Defined(TimeZone);
    public int FractionalSeconds { get; } = InRange(FractionalSeconds, 0, 9);

    private protected override string Spelling {
        get {
            var word = Sized("TIMESTAMP", FractionalSeconds is 6 ? null : FractionalSeconds);
            return TimeZone switch {
                OracleTimeZone.None => word,
                OracleTimeZone.WithTimeZone => $"{word} WITH TIME ZONE",
                OracleTimeZone.WithLocalTimeZone => $"{word} WITH LOCAL TIME ZONE",
            };
        }
    }
}

/// <summary>INTERVAL YEAR TO MONTH.</summary>
public sealed record OracleYearToMonthType(int YearPrecision = 2) : OracleType {
    public int YearPrecision { get; } = InRange(YearPrecision, 0, 9);

    private protected override string Spelling => $"INTERVAL {Sized("YEAR", YearPrecision is 2 ? null : YearPrecision)} TO MONTH";
}

/// <summary>INTERVAL DAY TO SECOND.</summary>
public sealed record OracleDayToSecondType(int DayPrecision = 2, int FractionalSeconds = 6) : OracleType {
    public int DayPrecision { get; } = InRange(DayPrecision, 0, 9);
    public int FractionalSeconds { get; } = InRange(FractionalSeconds, 0, 9);

    private protected override string Spelling =>
        $"INTERVAL {Sized("DAY", DayPrecision is 2 ? null : DayPrecision)} TO {Sized("SECOND", FractionalSeconds is 6 ? null : FractionalSeconds)}";
}

/// <summary>RAW, its length in bytes. A null length is unconstrained.</summary>
public sealed record OracleRawType(int? Length = null) : OracleType {
    public int? Length { get; } = LengthOf(Length);

    private protected override string Spelling => Sized("RAW", Length);
}

public enum OracleSimpleKind {
    Clob,
    NClob,
    Long,
    PlsInteger,
    SimpleInteger,
    BinaryFloat,
    BinaryDouble,
    Date,
    Blob,
    RowId,
    URowId,
    Boolean,
}

/// <summary>A type that takes no parameters. BINARY_FLOAT and BINARY_DOUBLE with NOT NULL are SIMPLE_FLOAT and
/// SIMPLE_DOUBLE.</summary>
public sealed record OracleSimpleType(OracleSimpleKind Kind) : OracleType {
    public OracleSimpleKind Kind { get; } = Defined(Kind);

    /// <summary>Always true for SIMPLE_INTEGER, whose own NOT NULL cannot be taken away.</summary>
    public override bool NotNull {
        get => Kind is OracleSimpleKind.SimpleInteger || base.NotNull;
        init => base.NotNull = value && Kind is not OracleSimpleKind.SimpleInteger;
    }

    private protected override string NotNullSpelling => Kind switch {
        OracleSimpleKind.SimpleInteger => Spelling,
        OracleSimpleKind.BinaryFloat => "SIMPLE_FLOAT",
        OracleSimpleKind.BinaryDouble => "SIMPLE_DOUBLE",
        OracleSimpleKind.Clob or OracleSimpleKind.NClob or OracleSimpleKind.Long or OracleSimpleKind.PlsInteger
            or OracleSimpleKind.Date or OracleSimpleKind.Blob or OracleSimpleKind.RowId or OracleSimpleKind.URowId
            or OracleSimpleKind.Boolean => base.NotNullSpelling,
    };

    private protected override string Spelling => Kind switch {
        OracleSimpleKind.Clob => "CLOB",
        OracleSimpleKind.NClob => "NCLOB",
        OracleSimpleKind.Long => "LONG",
        OracleSimpleKind.PlsInteger => "PLS_INTEGER",
        OracleSimpleKind.SimpleInteger => "SIMPLE_INTEGER",
        OracleSimpleKind.BinaryFloat => "BINARY_FLOAT",
        OracleSimpleKind.BinaryDouble => "BINARY_DOUBLE",
        OracleSimpleKind.Date => "DATE",
        OracleSimpleKind.Blob => "BLOB",
        OracleSimpleKind.RowId => "ROWID",
        OracleSimpleKind.URowId => "UROWID",
        OracleSimpleKind.Boolean => "BOOLEAN",
    };
}

/// <summary>PLS_INTEGER RANGE low..high, its bounds included: NATURAL, POSITIVE, SIGNTYPE and a user's own range subtype.
/// Two declarations of one range are the same type.</summary>
public sealed record OracleIntegerRangeType(int Low, int High) : OracleType {
    public int Low { get; } = InRange(Low, int.MinValue, High);
    public int High { get; } = High;

    private protected override string Spelling => (Low, High) switch {
        (0, int.MaxValue) => "NATURAL",
        (1, int.MaxValue) => "POSITIVE",
        (-1, 1) => "SIGNTYPE",
        _ => $"PLS_INTEGER RANGE {Low}..{High}",
    };

    private protected override string NotNullSpelling =>
        (Low, High) is (0 or 1, int.MaxValue) ? $"{Spelling}N" : base.NotNullSpelling;
}

public enum OracleAnchorKind {
    Type,
    RowType,
}

/// <summary>A %TYPE or %ROWTYPE whose declaration is not resolved. The scope it is written in decides what
/// <paramref name="Reference"/> names, so two anchors that read the same are not known to be the same type.</summary>
public sealed record OracleAnchorType(OracleAnchorKind Kind, string Reference) : OracleType {
    public OracleAnchorKind Kind { get; } = Defined(Kind);
    public string Reference { get; } = NotBlank(Reference);

    private protected override string Spelling => Kind switch {
        OracleAnchorKind.Type => $"{Reference}%TYPE",
        OracleAnchorKind.RowType => $"{Reference}%ROWTYPE",
    };

    private static string NotBlank(string reference) {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        return reference;
    }
}
