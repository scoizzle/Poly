namespace Poly.Extensions.PlSql;

/// <summary>PL/SQL's numeric types, and their precedence: PLS_INTEGER, NUMBER, BINARY_FLOAT, BINARY_DOUBLE ("Numeric
/// Precedence", SQL Language Reference 19c, with PL/SQL's integers below them).</summary>
internal static class OracleNumerics {
    public const int Integer = 0;
    public const int Decimal = 1;
    private const int BinaryFloat = 2;
    private const int BinaryDouble = 3;

    public static OracleNumberType Number { get; } = new();

    public static bool Is(OracleType type) => RankOf(type) is not null;

    /// <summary>The precedence of a numeric type; null for another type.</summary>
    public static int? RankOf(OracleType type) => type switch {
        OracleNumberType => Decimal,
        OracleSimpleType { Kind: OracleSimpleKind.BinaryFloat } => BinaryFloat,
        OracleSimpleType { Kind: OracleSimpleKind.BinaryDouble } => BinaryDouble,
        _ => IntegerRange(type) is null ? null : Integer,
    };

    /// <summary>The precedence a type has among numbers: a text is converted, to NUMBER unless a binary type is there.</summary>
    public static int? RankAmongNumbers(OracleType type) => type is OracleCharacterType ? Decimal : RankOf(type);

    /// <summary>What an operand is converted to for an operation at <paramref name="rank"/>: itself when it is there already.</summary>
    public static OracleType At(OracleType operand, int rank) => RankOf(operand) == rank ? operand : OfRank(rank);

    public static OracleType OfRank(int rank) => rank switch {
        Integer => new OracleSimpleType(OracleSimpleKind.PlsInteger),
        Decimal => Number,
        BinaryFloat => new OracleSimpleType(OracleSimpleKind.BinaryFloat),
        BinaryDouble => new OracleSimpleType(OracleSimpleKind.BinaryDouble),
        _ => throw new ArgumentOutOfRangeException(nameof(rank), rank, null),
    };

    /// <summary>The values a PL/SQL integer type holds; null for another type.</summary>
    public static (long Low, long High)? IntegerRange(OracleType type) => type switch {
        OracleIntegerRangeType range => (range.Low, range.High),
        OracleSimpleType { Kind: OracleSimpleKind.PlsInteger or OracleSimpleKind.SimpleInteger } => (int.MinValue, int.MaxValue),
        _ => null,
    };
}
