using Poly.Introspection;

namespace Poly.Extensions.PlSql;

/// <summary>
/// What each PL/SQL operator converts its operands to, and its result: "Data Type Precedence", "Implicit Data Type
/// Conversion Rules" and "Datetime/Interval Arithmetic" (SQL Language Reference 19c). A character value compared with a
/// number is the operand that converts, column or literal. <c>||</c> and LIKE are routines (<see cref="OracleRoutineRules"/>),
/// because no <see cref="OperatorKind"/> means either.
/// </summary>
internal static class OracleOperators {
    private const int MaxFraction = 9;
    private const int MaxLeading = 9;

    private static readonly OracleType Date = new OracleSimpleType(OracleSimpleKind.Date);
    private static readonly OracleType Boolean = new OracleSimpleType(OracleSimpleKind.Boolean);

    /// <summary>The operands' types after conversion, and the result.</summary>
    private readonly record struct Signature(OracleType Left, OracleType Right, OracleType Result);

    /// <param name="kind">The operator.</param>
    /// <param name="left">The left operand, or the only one.</param>
    /// <param name="right">The right operand; null exactly for a unary operator.</param>
    public static OracleRuling<ITypeOperator> Find(OperatorKind kind, OracleType left, OracleType? right) {
        ArgumentNullException.ThrowIfNull(left);
        if (left is OracleAnchorType || right is OracleAnchorType)
            return new OracleUndecided<ITypeOperator>();
        return kind switch {
            OperatorKind.Equal or OperatorKind.NotEqual or OperatorKind.LessThan or OperatorKind.LessThanOrEqual
                or OperatorKind.GreaterThan or OperatorKind.GreaterThanOrEqual => right is null ? Unstated
                : OracleContested.Comparison(left, right) ? new OracleDisputed<ITypeOperator>()
                : ComparedWith(left, right) is { } first && ComparedWith(right, left) is { } second
                    ? Binary(kind, new(first, second, Boolean)) : Unstated,
            OperatorKind.Add or OperatorKind.Subtract or OperatorKind.Multiply or OperatorKind.Divide => right is null ? Unstated
                : OracleContested.Arithmetic(kind, left, right) ? new OracleDisputed<ITypeOperator>()
                : Arithmetic(kind, left, right) is { } signature
                    ? Binary(kind, signature with { Result = signature.Result with { NotNull = left.NotNull && right.NotNull } }) : Unstated,
            OperatorKind.And or OperatorKind.Or =>
                right is not null && IsBoolean(left) && IsBoolean(right) ? Binary(kind, new(left, right, Boolean)) : Unstated,
            OperatorKind.Not => right is null && IsBoolean(left) ? Unary(kind, left, Boolean) : Unstated,
            OperatorKind.UnaryMinus or OperatorKind.UnaryPlus => (right, OracleNumerics.RankAmongNumbers(left)) switch {
                (not null, _) or (_, null) => Unstated,
                // The negation of a range's value need not be in the range.
                (null, OracleNumerics.Integer) => Unary(kind, left, IntegerResult(left, left) with { NotNull = left.NotNull }),
                (null, { } rank) => OracleNumerics.At(left, rank) is var operand
                    ? Unary(kind, operand, operand with { NotNull = left.NotNull }) : Unstated,
            },
            OperatorKind.Modulo or OperatorKind.BitwiseAnd or OperatorKind.BitwiseOr or OperatorKind.BitwiseXor
                or OperatorKind.BitwiseNot or OperatorKind.ShiftLeft or OperatorKind.ShiftRight => Unstated,
        };
    }

    private static OracleRuling<ITypeOperator> Unstated => new OracleUnstated<ITypeOperator>();

    /// <summary>What <paramref name="operand"/> becomes in a comparison with <paramref name="other"/>: itself when it does
    /// not convert, null when Oracle does not compare the two.</summary>
    private static OracleType? ComparedWith(OracleType operand, OracleType other) {
        if (NumericRank(operand, other) is { } rank)
            return OracleNumerics.At(operand, rank);
        return (operand, other) switch {
            // "The default direction of conversion is from the database character set to the national character set."
            (OracleCharacterType { IsNational: false } text, OracleCharacterType { IsNational: true } national) =>
                new OracleCharacterType(text.Kind is OracleCharacterKind.Char && national.Kind is OracleCharacterKind.NChar
                    ? OracleCharacterKind.NChar : OracleCharacterKind.NVarchar2),
            (OracleCharacterType, OracleCharacterType) => operand,
            (OracleCharacterType, _) when IsConvertedTo(other) => other with { NotNull = false },
            (_, OracleCharacterType) when IsConvertedTo(operand) => operand,
            // The side with less information becomes the other.
            (OracleSimpleType { Kind: OracleSimpleKind.Date }, OracleTimestampType) => other with { NotNull = false },
            (OracleTimestampType, OracleSimpleType { Kind: OracleSimpleKind.Date }) => operand,
            (OracleTimestampType { TimeZone: OracleTimeZone.None } from, OracleTimestampType { TimeZone: not OracleTimeZone.None } to) =>
                new OracleTimestampType(to.TimeZone, Math.Max(from.FractionalSeconds, to.FractionalSeconds)),
            (OracleTimestampType, OracleTimestampType) or (OracleRawType, OracleRawType)
                or (OracleYearToMonthType, OracleYearToMonthType) or (OracleDayToSecondType, OracleDayToSecondType) => operand,
            (OracleSimpleType { Kind: OracleSimpleKind.RowId or OracleSimpleKind.URowId },
                OracleSimpleType { Kind: OracleSimpleKind.RowId or OracleSimpleKind.URowId }) => operand,
            (OracleSimpleType { Kind: OracleSimpleKind.Date or OracleSimpleKind.Boolean or OracleSimpleKind.Clob or OracleSimpleKind.NClob } left,
                OracleSimpleType right) when left.Kind == right.Kind => operand,
            _ => null,
        };
    }

    /// <summary>A type a character operand converts to when the two are compared.</summary>
    private static bool IsConvertedTo(OracleType type) => OracleContested.IsInstant(type) || OracleContested.IsInterval(type)
        || type is OracleSimpleType { Kind: OracleSimpleKind.RowId or OracleSimpleKind.URowId };

    /// <summary>The precedence two numbers, or a number and a text, meet at; null for another pair.</summary>
    private static int? NumericRank(OracleType left, OracleType right) =>
        OracleNumerics.Is(left) || OracleNumerics.Is(right) ? NumericOrTextRank(left, right) : null;

    private static int? NumericOrTextRank(OracleType left, OracleType right) =>
        (OracleNumerics.RankAmongNumbers(left), OracleNumerics.RankAmongNumbers(right)) is ({ } first, { } second)
            ? Math.Max(first, second) : null;

    private static Signature? Arithmetic(OperatorKind kind, OracleType left, OracleType right) {
        if (NumericOrTextRank(left, right) is { } highest) {
            // Dividing two integers is not integer division.
            var rank = kind is OperatorKind.Divide ? Math.Max(highest, OracleNumerics.Decimal) : highest;
            return new(OracleNumerics.At(left, rank), OracleNumerics.At(right, rank),
                rank is OracleNumerics.Integer ? IntegerResult(left, right) : OracleNumerics.OfRank(rank));
        }
        return kind switch {
            OperatorKind.Add => Shifted(left, right) ?? (Shifted(right, left) is { } mirrored
                ? new Signature(mirrored.Right, mirrored.Left, mirrored.Result) : AddedIntervals(left, right)),
            OperatorKind.Subtract => Shifted(left, right) ?? Elapsed(left, right) ?? AddedIntervals(left, right),
            OperatorKind.Multiply => Scaled(left, right) ?? (Scaled(right, left) is { } mirrored
                ? new Signature(mirrored.Right, mirrored.Left, mirrored.Result) : null),
            OperatorKind.Divide => Scaled(left, right),
            _ => null,
        };
    }

    /// <summary>SIMPLE_INTEGER arithmetic stays SIMPLE_INTEGER only when every operand is one.</summary>
    private static OracleType IntegerResult(OracleType left, OracleType right) =>
        left is OracleSimpleType { Kind: OracleSimpleKind.SimpleInteger } && right is OracleSimpleType { Kind: OracleSimpleKind.SimpleInteger }
            ? new OracleSimpleType(OracleSimpleKind.SimpleInteger) : OracleNumerics.OfRank(OracleNumerics.Integer);

    /// <summary>A date or timestamp moved by days or by an interval.</summary>
    private static Signature? Shifted(OracleType instant, OracleType by) => (instant, by) switch {
        _ when !OracleContested.IsInstant(instant) => null,
        // "Oracle internally converts timestamp values to date values."
        _ when OracleNumerics.Is(by) => new(instant is OracleTimestampType ? Date : instant, Days(by), Date),
        (OracleTimestampType timestamp, OracleDayToSecondType interval) => new(instant, by,
            new OracleTimestampType(timestamp.TimeZone, Math.Max(timestamp.FractionalSeconds, interval.FractionalSeconds))),
        _ when OracleContested.IsInterval(by) => new(instant, by, instant),
        _ => null,
    };

    /// <summary>"Oracle implicitly converts BINARY_FLOAT and BINARY_DOUBLE operands to NUMBER."</summary>
    private static OracleType Days(OracleType number) =>
        OracleNumerics.RankOf(number) > OracleNumerics.Decimal ? OracleNumerics.Number : number;

    private static Signature? Elapsed(OracleType left, OracleType right) => (left, right) switch {
        (OracleTimestampType from, OracleTimestampType to) => new(left, right,
            new OracleDayToSecondType(MaxLeading, Math.Max(from.FractionalSeconds, to.FractionalSeconds))),
        _ when OracleContested.IsInstant(left) && OracleContested.IsInstant(right) => new(left, right, OracleNumerics.Number),
        _ => null,
    };

    private static Signature? AddedIntervals(OracleType left, OracleType right) => (left, right) switch {
        (OracleYearToMonthType, OracleYearToMonthType) => new(left, right, new OracleYearToMonthType(MaxLeading)),
        (OracleDayToSecondType first, OracleDayToSecondType second) => new(left, right,
            new OracleDayToSecondType(MaxLeading, Math.Max(first.FractionalSeconds, second.FractionalSeconds))),
        _ => null,
    };

    private static Signature? Scaled(OracleType interval, OracleType by) => interval switch {
        _ when !OracleNumerics.Is(by) => null,
        OracleYearToMonthType => new(interval, Days(by), new OracleYearToMonthType(MaxLeading)),
        OracleDayToSecondType => new(interval, Days(by), new OracleDayToSecondType(MaxLeading, MaxFraction)),
        _ => null,
    };

    private static bool IsBoolean(OracleType type) => type is OracleSimpleType { Kind: OracleSimpleKind.Boolean };

    private static OracleRuling<ITypeOperator> Binary(OperatorKind kind, Signature signature) => new OracleStated<ITypeOperator>(
        new OracleOperator(kind, [new(0, "left", signature.Left), new(1, "right", signature.Right)], signature.Result));

    private static OracleRuling<ITypeOperator> Unary(OperatorKind kind, OracleType operand, OracleType result) =>
        new OracleStated<ITypeOperator>(new OracleOperator(kind, [new(0, "operand", operand)], result));

    private sealed record OracleOperator(OperatorKind Kind, IReadOnlyList<OracleParameter> Operands, ITypeDefinition ResultTypeDefinition)
        : ITypeOperator {
        public ITypeDefinition DeclaringTypeDefinition => OracleDefinition.Standard;
        public IEnumerable<IParameter> Parameters => Operands;
        public ITypeMethod? Method => null;
    }
}
