using System.Collections.Frozen;
using System.Globalization;

using Poly.Introspection;

namespace Poly.Extensions.PlSql;

/// <summary>
/// Oracle's built-in routines, and what each argument of one call becomes. Every rule is its function's page in the SQL
/// Language Reference 19c, with "When you use a SQL function or operator with an argument of a data type other than the
/// one it accepts, Oracle converts the argument to the accepted data type" where the page lists only what it accepts. A
/// result has a length only where the operands' lengths bound it cheaply. A name that is not here is not a built-in this
/// system knows, which does not mean Oracle has none.
/// </summary>
internal static class OracleRoutineRules {
    /// <summary>The name <c>a || b</c> has as a routine.</summary>
    public const string Concatenation = "||";

    /// <summary>The name <c>a ** b</c> has as a routine.</summary>
    public const string Exponentiation = "**";

    private static readonly OracleType Varchar2 = new OracleCharacterType(OracleCharacterKind.Varchar2);
    private static readonly OracleType NVarchar2 = new OracleCharacterType(OracleCharacterKind.NVarchar2);
    private static readonly OracleType Date = new OracleSimpleType(OracleSimpleKind.Date);
    private static readonly OracleType Boolean = new OracleSimpleType(OracleSimpleKind.Boolean);
    private static readonly OracleType Integer = new OracleSimpleType(OracleSimpleKind.PlsInteger);
    private static readonly OracleType Clob = new OracleSimpleType(OracleSimpleKind.Clob);
    private static readonly OracleType NClob = new OracleSimpleType(OracleSimpleKind.NClob);
    private static OracleType Number => OracleNumerics.Number;
    private const int MaxFraction = 9;

    /// <param name="Apply">States the parameters on the call and returns the result, or refuses and returns null.</param>
    private sealed record Rule(int MinArguments, int MaxArguments, Func<Call, ITypeDefinition?> Apply) {
        public OracleDefinition Package { get; init; } = OracleDefinition.Standard;
        public OracleRoutineContext Context { get; init; }

        /// <summary>Whether the name alone, without parentheses, is a call.</summary>
        public bool IsNiladic { get; init; }
    }

    private static readonly FrozenDictionary<string, Rule> Rules = new Dictionary<string, Rule> {
        [Concatenation] = new(2, 2, Concatenate),
        ["CONCAT"] = new(2, 2, Concatenate),
        ["LIKE"] = new(2, 3, Like),
        ["NVL"] = new(2, 2, static call => call.Replace(0, 1)),
        ["NVL2"] = new(3, 3, Nvl2) { Context = OracleRoutineContext.Sql },
        ["COALESCE"] = new(2, int.MaxValue, static call => call.Unify(convertsText: true)),
        ["DECODE"] = new(3, int.MaxValue, Decode) { Context = OracleRoutineContext.Sql },
        ["GREATEST"] = new(1, int.MaxValue, Extreme),
        ["LEAST"] = new(1, int.MaxValue, Extreme),
        ["TO_NUMBER"] = new(1, 3, static call => {
            call.Accept(0, static type => type is OracleCharacterType || OracleNumerics.Is(type), Varchar2);
            call.Texts(1);
            return Number;
        }),
        ["TO_DATE"] = new(1, 3, static call => { call.Texts(0, largeObjects: false); return Date; }),
        ["TO_CHAR"] = new(1, 3, static call => {
            call.Accept(0, static type => OracleNumerics.Is(type) || OracleContested.IsInstant(type) || OracleContested.IsInterval(type)
                || IsText(type), Varchar2);
            call.Texts(1);
            return Varchar2;
        }),
        ["SUBSTR"] = new(2, 3, Substr),
        ["INSTR"] = new(2, 4, static call => { call.Text(0); call.Text(1); call.WholeNumbers(2); return Number; }),
        ["LENGTH"] = new(1, 1, static call => { call.Text(0); return Number; }),
        ["UPPER"] = new(1, 1, static call => call.TextLike(0)),
        ["LOWER"] = new(1, 1, static call => call.TextLike(0)),
        ["INITCAP"] = new(1, 1, static call => call.TextLike(0, largeObjects: false)),
        // TRIM's source is its first argument here, and its trim character the second.
        ["TRIM"] = new(1, 2, Trimmed),
        ["LTRIM"] = new(1, 2, Trimmed),
        ["RTRIM"] = new(1, 2, Trimmed),
        ["LPAD"] = new(2, 3, Padded),
        ["RPAD"] = new(2, 3, Padded),
        ["REPLACE"] = new(2, 3, static call => { call.Texts(1); return Varying(call.TextLike(0), keepsLength: false); }),
        ["TRUNC"] = new(1, 2, Rounded),
        ["ROUND"] = new(1, 2, Rounded),
        [Exponentiation] = new(2, 2, Power),
        ["POWER"] = new(2, 2, Power),
        ["MOD"] = new(2, 2, static call => call.HighestNumber([0, 1])),
        ["ABS"] = new(1, 1, SameNumber),
        ["CEIL"] = new(1, 1, SameNumber),
        ["FLOOR"] = new(1, 1, SameNumber),
        // "If you pass a PLS_INTEGER parameter, the first matching overload is the one with a NUMBER parameter"
        // ("Overloaded Subprograms", PL/SQL Language Reference 19c).
        ["SQRT"] = new(1, 1, static call => {
            var result = Totalled(call);
            call.NoIntegers(0);
            return result;
        }),
        ["SIGN"] = new(1, 1, static call => { call.NoIntegers(0); return Number; }),
        ["NULLIF"] = new(2, 2, NullIf),
        // The page's example shows nine fractional digits, the most a timestamp has.
        ["TO_TIMESTAMP"] = new(1, 3, static call => { call.Texts(0, largeObjects: false); return new OracleTimestampType(OracleTimeZone.None, MaxFraction); }),
        ["TO_TIMESTAMP_TZ"] = new(1, 3, static call => {
            call.Texts(0, largeObjects: false);
            return new OracleTimestampType(OracleTimeZone.WithTimeZone, MaxFraction);
        }),
        ["TO_CLOB"] = new(1, 1, static call => { call.Accept(0, static type => IsText(type) || type is OracleRawType, Varchar2); return Clob; }),
        ["CHR"] = new(1, 1, static call => {
            call.WholeNumbers(0);
            return new OracleCharacterType(OracleCharacterKind.Varchar2, 1, OracleLengthSemantics.Char);
        }),
        ["ASCII"] = new(1, 1, static call => { call.Text(0, largeObjects: false); return Number; }),
        ["HEXTORAW"] = new(1, 1, static call => {
            call.Text(0, largeObjects: false);
            // Two digits are one byte.
            return new OracleRawType(call[0].Type is OracleCharacterType { Length: { } digits } ? (digits + 1) / 2 : null);
        }),
        ["RAWTOHEX"] = new(1, 1, RawToHex),
        ["NEXT_DAY"] = new(2, 2, static call => { call.Dates(0, 1); call.Text(1, largeObjects: false); return Date; }),
        ["ADD_MONTHS"] = new(2, 2, static call => { call.Dates(0, 1); call.WholeNumbers(1); return Date; }),
        ["LAST_DAY"] = new(1, 1, static call => { call.Dates(0, 1); return Date; }),
        ["MONTHS_BETWEEN"] = new(2, 2, static call => { call.Dates(0, 2); return Number; }),
        // No argument is COUNT(*).
        ["COUNT"] = new(0, 1, static call => { call.Accept(0, static _ => true, Number); return Number; }) { Context = OracleRoutineContext.Sql },
        ["SUM"] = new(1, 1, Totalled) { Context = OracleRoutineContext.Sql },
        ["AVG"] = new(1, 1, Totalled) { Context = OracleRoutineContext.Sql },
        ["MIN"] = new(1, 1, Extremum) { Context = OracleRoutineContext.Sql },
        ["MAX"] = new(1, 1, Extremum) { Context = OracleRoutineContext.Sql },
        ["SYSDATE"] = new(0, 0, static _ => Date) { IsNiladic = true },
        ["SYSTIMESTAMP"] = new(0, 0, static _ => new OracleTimestampType(OracleTimeZone.WithTimeZone)) { IsNiladic = true },
        ["CURRENT_DATE"] = new(0, 0, static _ => Date) { IsNiladic = true },
        // The precision defaults to 6; one that is not a constant can be any.
        ["CURRENT_TIMESTAMP"] = new(0, 1, static call => CurrentTimestamp(call, OracleTimeZone.WithTimeZone)) { IsNiladic = true },
        ["LOCALTIMESTAMP"] = new(0, 1, static call => CurrentTimestamp(call, OracleTimeZone.None)) { IsNiladic = true },
        ["SYS_GUID"] = new(0, 0, static _ => new OracleRawType(16)) { IsNiladic = true },
        ["USER"] = new(0, 0, static _ => Varchar2) { IsNiladic = true },
        ["ROWNUM"] = new(0, 0, static _ => Number) { IsNiladic = true, Context = OracleRoutineContext.Sql },
        ["SQLCODE"] = new(0, 0, static _ => Integer) { IsNiladic = true, Context = OracleRoutineContext.PlSql },
        ["SQLERRM"] = new(0, 1, static call => { call.WholeNumbers(0); return Varchar2; }) { IsNiladic = true, Context = OracleRoutineContext.PlSql },
        ["DBMS_OUTPUT.PUT_LINE"] = new(1, 1, static call => { call.Texts(0, largeObjects: false); return OracleDefinition.NoValue; }) {
            Package = OracleDefinition.DbmsOutput, Context = OracleRoutineContext.PlSql,
        },
        ["RAISE_APPLICATION_ERROR"] = new(2, 3, static call => {
            call.WholeNumbers(0, 1);
            call.Accept(1, static type => type is OracleCharacterType, Varchar2);
            call.Accept(2, static type => type is OracleSimpleType { Kind: OracleSimpleKind.Boolean }, Boolean);
            return OracleDefinition.NoValue;
        }) { Package = OracleDefinition.DbmsStandard, Context = OracleRoutineContext.PlSql },
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>The routine a call with these arguments runs, or null when no built-in has the name. A wrong number of
    /// arguments is not a documented call.</summary>
    public static OracleRuling<ITypeMethod>? Find(string name, IReadOnlyList<OracleArgument> arguments) {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!Rules.TryGetValue(name, out var rule))
            return null;
        if (arguments.Count < rule.MinArguments || arguments.Count > rule.MaxArguments)
            return new OracleUnstated<ITypeMethod>();
        var call = new Call(arguments);
        var result = rule.Apply(call);
        return call.Ruling<ITypeMethod>(result is null
            ? null : new OracleRoutine(name.ToUpperInvariant(), rule.Package, call.Signature(), result));
    }

    /// <summary>The routine a name alone calls, or null when it calls none: COUNT needs its parentheses.</summary>
    public static OracleRuling<ITypeMethod>? FindNiladic(string name) {
        ArgumentNullException.ThrowIfNull(name);
        return Rules.TryGetValue(name, out var rule) && rule.IsNiladic ? Find(name, []) : null;
    }

    /// <summary>Where the built-in can be called, or null when no built-in has the name.</summary>
    public static OracleRoutineContext? ContextOf(string name) {
        ArgumentNullException.ThrowIfNull(name);
        return Rules.TryGetValue(name, out var rule) ? rule.Context : null;
    }

    /// <summary>The type of a CASE expression over its results, ELSE included: they are of one family, or all numeric and
    /// take the highest type. COALESCE, which also converts text to a number, is a routine.</summary>
    public static OracleRuling<OracleType> CaseResult(IReadOnlyList<OracleArgument> results) {
        ArgumentNullException.ThrowIfNull(results);
        var call = new Call(results);
        return call.Ruling(call.Unify(convertsText: false));
    }

    /// <summary>Whether a call never returns NULL, given which arguments never are. False also when that is not known,
    /// and for a result that can be the empty string, which is NULL: SUBSTR, REPLACE, the trimming and padding ones, TO_CHAR with a format.</summary>
    public static bool IsNeverNull(string name, IReadOnlyList<bool> arguments) => name switch {
        "SYSDATE" or "SYSTIMESTAMP" or "CURRENT_DATE" or "CURRENT_TIMESTAMP" or "LOCALTIMESTAMP" or "SYS_GUID" or "USER" or "SQLCODE" or "COUNT" or "ROWNUM" => true,
        "TO_CHAR" => arguments is [true],
        Concatenation or "CONCAT" or "NVL" or "COALESCE" => arguments.Contains(true),
        Exponentiation or "POWER" or "MOD" or "ABS" or "CEIL" or "FLOOR" or "SQRT" or "SIGN" or "ROUND" or "TRUNC" or "GREATEST" or "LEAST"
            or "UPPER" or "LOWER" or "INITCAP" or "LENGTH" or "INSTR" or "ASCII" or "CHR" or "TO_NUMBER" or "TO_DATE"
            or "TO_CLOB" or "HEXTORAW" or "RAWTOHEX" or "LIKE" or "SQLERRM" or "TO_TIMESTAMP" or "TO_TIMESTAMP_TZ" or "ADD_MONTHS" or "LAST_DAY" or "NEXT_DAY" or "MONTHS_BETWEEN" => !arguments.Contains(false),
        _ => false,
    };

    /// <summary>Whether a LOB argument that is empty, and so not NULL, does not make the result NULL. False also when that is not known.</summary>
    public static bool KeepsEmptyLob(string name, int argument) => name switch {
        "NVL" or "COALESCE" => true,
        "TO_CLOB" or "UPPER" or "LOWER" or "LENGTH" or "INSTR" => argument == 0,
        _ => false,
    };

    private static bool IsText(OracleType type) =>
        type is OracleCharacterType or OracleSimpleType { Kind: OracleSimpleKind.Clob or OracleSimpleKind.NClob };

    private static bool IsNational(OracleType? type) =>
        type is OracleCharacterType { IsNational: true } or OracleSimpleType { Kind: OracleSimpleKind.NClob };

    /// <summary>VARCHAR2 for CHAR, NVARCHAR2 for NCHAR, any other type as it is.</summary>
    private static OracleType? Varying(OracleType? type, bool keepsLength) => type is OracleCharacterType text
        ? new OracleCharacterType(text.IsNational ? OracleCharacterKind.NVarchar2 : OracleCharacterKind.Varchar2,
            keepsLength ? text.Length : null, keepsLength ? text.Semantics : OracleLengthSemantics.Session)
        : type;

    private static OracleType? Trimmed(Call call) {
        call.Texts(1);
        return Varying(call.TextLike(0), keepsLength: true);
    }

    private static OracleType? Padded(Call call) {
        call.WholeNumbers(1, 1);
        call.Texts(2);
        return Varying(call.TextLike(0), keepsLength: false);
    }

    private static OracleType CurrentTimestamp(Call call, OracleTimeZone zone) {
        call.WholeNumbers(0);
        return new OracleTimestampType(zone, call.Count is 0 ? 6 : call.WholeConstant(0) is { } digits and >= 0 and <= MaxFraction ? digits : MaxFraction);
    }

    /// <summary>"If any argument is BINARY_FLOAT or BINARY_DOUBLE, then the function returns BINARY_DOUBLE. Otherwise, the
    /// function returns NUMBER."</summary>
    private static OracleType? Power(Call call) {
        if (!call.EveryTypeIsKnown())
            return null;
        var isBinary = Enumerable.Range(0, call.Count).Any(i => call[i].Type is { } type && OracleNumerics.RankOf(type) > OracleNumerics.Decimal);
        if (!isBinary) {
            call.NoIntegers(0);
            call.NoIntegers(1);
            return Number;
        }
        var binary = new OracleSimpleType(OracleSimpleKind.BinaryDouble);
        for (var i = 0; i < call.Count; i++)
            call.Accept(i, static type => type is OracleSimpleType { Kind: OracleSimpleKind.BinaryDouble }, binary);
        return binary;
    }

    /// <summary>"The function returns the same data type as the numeric data type of the argument."</summary>
    private static OracleType? SameNumber(Call call) {
        if (call.Deciding(0) is not { } value)
            return null;
        call.Accept(0, OracleNumerics.Is, Number);
        return OracleNumerics.OfRank(OracleNumerics.RankOf(value) ?? OracleNumerics.Decimal);
    }

    /// <summary>"If both arguments are numeric data types", they take the higher precedence; otherwise "they must be of the
    /// same data type".</summary>
    private static OracleType? NullIf(Call call) {
        if (call.Deciding(0) is not { } first || !call.EveryTypeIsKnown())
            return null;
        if (OracleNumerics.Is(first))
            return call[1].Type is null or { } and not OracleCharacterType ? call.HighestNumber([0, 1]) : call.Refuse(Refusal.Unstated);
        if (!call.IsOneFamily(0, 1))
            return call.Refuse(Refusal.Unstated);
        call.Accept(0, static _ => true, first);
        call.Accept(1, static _ => true, first);
        return first.OrNull;
    }

    /// <summary>"RAWTOHEX functions differently when used as a PL/SQL built-in function", so only a RAW argument is stated.</summary>
    private static OracleType? RawToHex(Call call) {
        if (call.Deciding(0) is not OracleRawType raw)
            return call.Refuse(Refusal.Unstated);
        call.Accept(0, static _ => true, raw);
        return raw.Length is { } bytes and <= OracleType.MaxLength / 2
            ? new OracleCharacterType(OracleCharacterKind.Varchar2, 2 * bytes, OracleLengthSemantics.Byte) : Varchar2;
    }

    private static OracleType? Substr(Call call) {
        call.WholeNumbers(1);
        var text = call.TextLike(0);
        if (Varying(text, keepsLength: true) is not OracleCharacterType source)
            return text;
        // The substring length counts characters, whatever the source's length counts.
        return call.Count is 3 && call.WholeConstant(2) is { } length and >= 1 and <= OracleType.MaxLength
            ? source.Length <= length ? source : new OracleCharacterType(source.Kind, length, OracleLengthSemantics.Char)
            : Varying(source, keepsLength: false);
    }

    /// <summary>"If they differ, then Oracle converts all of them to the data type of char1."</summary>
    private static OracleType? Like(Call call) {
        if (call.TextLike(0) is not { } searched)
            return null;
        var national = IsNational(searched);
        for (var i = 1; i < call.Count; i++)
            call.Accept(i, type => IsText(type) && IsNational(type) == national, national ? NVarchar2 : Varchar2);
        return Boolean;
    }

    /// <summary>"If one of the arguments is a LOB, then the returned value is a LOB. If one of the arguments is a national
    /// data type, then the returned value is a national data type."</summary>
    private static OracleType? Concatenate(Call call) {
        if (!call.EveryTypeIsKnown())
            return null;
        var national = IsNational(call[0].Type) || IsNational(call[1].Type);
        var isLob = false;
        var isFixed = true;
        for (var i = 0; i < 2; i++) {
            var type = call[i].Type;
            var lob = type is not null && type is not OracleCharacterType && IsText(type);
            isLob |= lob;
            isFixed &= type is null or OracleCharacterType { Kind: OracleCharacterKind.Char or OracleCharacterKind.NChar };
            call.Accept(i, type => IsText(type) && (!national || IsNational(type)), (lob, national) switch {
                (true, true) => NClob,
                (true, false) => Clob,
                (false, true) => NVarchar2,
                (false, false) => Varchar2,
            });
        }
        if (isLob)
            return national ? NClob : Clob;
        var kind = (isFixed && !(call[0].IsNull && call[1].IsNull), national) switch {
            (true, true) => OracleCharacterKind.NChar,
            (true, false) => OracleCharacterKind.Char,
            (false, true) => OracleCharacterKind.NVarchar2,
            (false, false) => OracleCharacterKind.Varchar2,
        };
        return (TextBound(call[0], national), TextBound(call[1], national)) is ({ } first, { } second)
            && first.Length + second.Length is var length and >= 1 and <= OracleType.MaxLength
                ? new OracleCharacterType(kind, length, (first.Unit, second.Unit) switch {
                    (null, null) => OracleLengthSemantics.Byte,
                    (null, { } unit) => unit,
                    ({ } unit, null) => unit,
                    // A length in bytes or in the session's unit is at most that many characters.
                    ({ } one, { } other) => one == other ? one : OracleLengthSemantics.Char,
                })
                : new OracleCharacterType(kind);
    }

    /// <summary>The longest text a concatenated operand becomes; null when it is not known. A null unit is a text of
    /// one-byte characters, whose length is the same in every unit.</summary>
    private static (int Length, OracleLengthSemantics? Unit)? TextBound(OracleArgument argument, bool national) => argument.Type switch {
        null => (0, national ? OracleLengthSemantics.Char : null),
        { } type when argument.Constant is decimal value && OracleNumerics.Is(type) =>
            (value.ToString("0.############################", CultureInfo.InvariantCulture).Length, national ? OracleLengthSemantics.Char : null),
        // A character is at most two of a national type's units.
        OracleCharacterType { Length: { } length } text => (
            national && !text.IsNational && text.Semantics is not OracleLengthSemantics.Byte ? 2 * length : length,
            national ? OracleLengthSemantics.Char : text.Semantics),
        // A sign and ten digits.
        { } type when OracleNumerics.RankOf(type) is OracleNumerics.Integer => (11, national ? OracleLengthSemantics.Char : null),
        _ => null,
    };

    private static OracleType? Nvl2(Call call) {
        // "The arguments expr2 and expr3 can have any data types except LONG."
        if (call[1].Type is OracleSimpleType { Kind: OracleSimpleKind.Long } || call[2].Type is OracleSimpleType { Kind: OracleSimpleKind.Long })
            return call.Refuse(Refusal.Unstated);
        call.Accept(0, static _ => true, Varchar2);
        // One of the two is returned, whichever way expr1 decides.
        return call.Replace(1, 2) is { } result
            ? result with { NotNull = call[1].Type is { NotNull: true } && call[2].Type is { NotNull: true } } : null;
    }

    /// <summary>The first expression decides; a text result is of varying length.</summary>
    private static OracleType? Extreme(Call call) {
        if (call.Deciding(0) is not { } first)
            return null;
        int[] all = [.. Enumerable.Range(0, call.Count)];
        return OracleNumerics.Is(first) ? call.HighestNumber(all) : Varying(call.ConvertTo(first, all), keepsLength: false);
    }

    private static OracleType? Decode(Call call) {
        // expr, then pairs of a search and a result, then an optional default.
        int[] searches = [.. Enumerable.Range(1, call.Count - 1).Where(i => i % 2 == 1 && i + 1 < call.Count)];
        int[] compared = [0, .. searches];
        int[] results = [.. Enumerable.Range(1, call.Count - 1).Except(searches)];
        if (!call.EveryTypeIsKnown() || call.Deciding(1) is not { } firstSearch)
            return null;
        var firstResult = call[2].Type;
        // "If the first search-result pair are numeric", one paragraph gives every argument the highest type among all of
        // them; another gives the searches the first search's type and the results the first result's.
        if (firstResult is not null && OracleNumerics.Is(firstSearch) && OracleNumerics.Is(firstResult)) {
            if (SqlRank(call, compared) != SqlRank(call, results))
                return call.Refuse(Refusal.Disputed);
        }
        else if ((OracleNumerics.Is(firstSearch) && SqlRank(call, compared) != SqlRank(call, [1]))
            || (firstResult is not null && OracleNumerics.Is(firstResult) && SqlRank(call, results) != SqlRank(call, [2])))
            return call.Refuse(Refusal.Disputed);
        if ((OracleNumerics.Is(firstSearch) ? call.HighestNumber(compared) : call.ConvertTo(firstSearch, compared)) is null)
            return null;
        return firstResult is not null && OracleNumerics.Is(firstResult)
            ? call.HighestNumber(results)
            // "If the first result has the data type CHAR or if the first result is null", it is VARCHAR2.
            : call.ConvertTo(firstResult is null ? Varchar2 : Varying(firstResult, keepsLength: false)!, results);
    }

    /// <summary>The highest precedence among the numbers and texts of some arguments, where SQL has no type below NUMBER.</summary>
    private static int SqlRank(Call call, int[] indexes) => indexes
        .Select(i => call[i].Type is { } type ? OracleNumerics.RankAmongNumbers(type) ?? OracleNumerics.Decimal : OracleNumerics.Decimal)
        .Append(OracleNumerics.Decimal).Max();

    private static OracleType? Rounded(Call call) {
        if (call.Deciding(0) is not { } first)
            return null;
        if (OracleContested.IsInstant(first)) {
            call.Dates(0, 1);
            call.Texts(1);
            return Date;
        }
        // A text converts to a number; with a text format beside it, it could only be a date, which no page states.
        if (first is OracleCharacterType && call.Count is 2 && call[1].Type is OracleCharacterType)
            return call.Refuse(Refusal.Unstated);
        call.Accept(0, OracleNumerics.Is, Number);
        call.WholeNumbers(1);
        return call.Count is 1 && OracleNumerics.RankOf(first) is { } rank ? OracleNumerics.OfRank(rank) : Number;
    }

    /// <summary>"The function returns the same data type as the numeric data type of the argument"; SQL has no integer type.</summary>
    private static OracleType? Totalled(Call call) {
        if (call.Deciding(0) is not { } value)
            return null;
        call.Accept(0, OracleNumerics.Is, Number);
        return OracleNumerics.OfRank(Math.Max(OracleNumerics.RankOf(value) ?? OracleNumerics.Decimal, OracleNumerics.Decimal));
    }

    private static OracleType? Extremum(Call call) {
        if (call.Deciding(0) is not { } value)
            return null;
        if (value is OracleSimpleType {
            Kind: OracleSimpleKind.Clob or OracleSimpleKind.NClob or OracleSimpleKind.Blob or OracleSimpleKind.Long or OracleSimpleKind.Boolean
        })
            return call.Refuse(Refusal.Unstated);
        call.Accept(0, static _ => true, value);
        return value.OrNull;
    }

    private enum Refusal {
        Unstated,
        Disputed,
        Undecided,
    }

    /// <summary>One call while its rule applies: what each argument becomes so far, and the first reason to refuse it.</summary>
    private sealed class Call(IReadOnlyList<OracleArgument> arguments) {
        private readonly OracleType[] _parameters = new OracleType[arguments.Count];
        private Refusal? _refusal;

        public int Count => arguments.Count;
        public OracleArgument this[int index] => arguments[index];

        public OracleType? Refuse(Refusal refusal) {
            _refusal ??= refusal;
            return null;
        }

        public OracleRuling<T> Ruling<T>(T? value) where T : class => _refusal switch {
            Refusal.Unstated => new OracleUnstated<T>(),
            Refusal.Disputed => new OracleDisputed<T>(),
            Refusal.Undecided => new OracleUndecided<T>(),
            null => new OracleStated<T>(value ?? throw new InvalidOperationException("A rule refused a call without a reason.")),
        };

        public IReadOnlyList<OracleParameter> Signature() => [.. _parameters.Select(static (type, i) => new OracleParameter(i, $"arg{i + 1}",
            type ?? throw new InvalidOperationException($"A rule gave argument {i + 1} no parameter.")))];

        /// <summary>The argument becomes itself when the routine accepts its type, else <paramref name="otherwise"/>. One
        /// without a type is <paramref name="otherwise"/>, which records no conversion. Past the last argument it does
        /// nothing: an optional argument is absent.</summary>
        public void Accept(int index, Func<OracleType, bool> accepts, OracleType otherwise) {
            if (index >= Count)
                return;
            _parameters[index] = otherwise;
            if (arguments[index].Type is not { } type)
                return;
            if (accepts(type))
                _parameters[index] = type;
            else if (OracleConversions.Find(type, otherwise) is null)
                Refuse(OracleContested.Conversion(type, otherwise) ? Refusal.Disputed : Refusal.Unstated);
        }

        public void Text(int index, bool largeObjects = true) =>
            Accept(index, type => type is OracleCharacterType || (largeObjects && IsText(type)), Varchar2);

        /// <summary>Every argument from <paramref name="first"/> on is a text.</summary>
        public void Texts(int first, bool largeObjects = true) {
            for (var i = first; i < Count; i++)
                Text(i, largeObjects);
        }

        /// <summary>A NUMBER, and PL/SQL's own integers: "must be of data type NUMBER, or any data type that can be
        /// implicitly converted to NUMBER".</summary>
        public void WholeNumbers(int first, int count = int.MaxValue) {
            for (var i = first; i < Count && i - first < count; i++)
                Accept(i, static type => OracleNumerics.RankOf(type) <= OracleNumerics.Decimal, Number);
        }

        /// <summary>A number of any type but PL/SQL's integers, which become NUMBER.</summary>
        public void NoIntegers(int index) => Accept(index, static type => OracleNumerics.RankOf(type) >= OracleNumerics.Decimal, Number);

        public void Dates(int first, int count) {
            for (var i = first; i < first + count; i++)
                Accept(i, static type => type is OracleSimpleType { Kind: OracleSimpleKind.Date }, Date);
        }

        /// <summary>A text argument whose type is also the result's; VARCHAR2 for one that converts to it.</summary>
        public OracleType? TextLike(int index, bool largeObjects = true) {
            Text(index, largeObjects);
            if (arguments[index] is { Type: null, IsNull: false })
                return Refuse(Refusal.Undecided);
            return _parameters[index].OrNull;
        }

        /// <summary>The type of an argument that decides the call; without one the call is refused.</summary>
        public OracleType? Deciding(int index) => arguments[index] switch {
            { Type: { } type } => type,
            { IsNull: true } => Refuse(Refusal.Unstated),
            _ => Refuse(Refusal.Undecided),
        };

        /// <summary>Whether two arguments need no conversion to each other; a NULL needs none.</summary>
        public bool IsOneFamily(int left, int right) =>
            arguments[left].Type is not { } first || arguments[right].Type is not { } second || IsOneFamily(first, second);

        public bool EveryTypeIsKnown() {
            if (arguments.All(static argument => argument.Type is not null || argument.IsNull))
                return true;
            Refuse(Refusal.Undecided);
            return false;
        }

        public int? WholeConstant(int index) => arguments[index].Constant switch {
            int value => value,
            decimal value when value == decimal.Truncate(value) && Math.Abs(value) <= int.MaxValue => (int)value,
            _ => null,
        };

        /// <summary>NVL's rule: a numeric first argument gives both the highest numeric type, any other gives the second its
        /// own.</summary>
        public OracleType? Replace(int first, int second) {
            if (Deciding(first) is not { } type)
                return null;
            var result = OracleNumerics.Is(type) ? HighestNumber([first, second])
                : Varying(ConvertTo(type, [first, second]), keepsLength: false);
            return result is null ? null : result with { NotNull = type.NotNull || arguments[second].Type is { NotNull: true } };
        }

        /// <summary>Numbers, and texts that become numbers, all converted to the highest numeric type among them.</summary>
        public OracleType? HighestNumber(int[] indexes) {
            var highest = OracleNumerics.Integer;
            foreach (var i in indexes) {
                if (arguments[i].IsNull)
                    continue;
                if (Deciding(i) is not { } type)
                    return null;
                if (OracleNumerics.RankAmongNumbers(type) is not { } rank)
                    return Refuse(Refusal.Unstated);
                highest = Math.Max(highest, rank);
            }
            var result = OracleNumerics.OfRank(highest);
            foreach (var i in indexes)
                _parameters[i] = arguments[i].Type is { } type ? OracleNumerics.At(type, highest) : result;
            return result;
        }

        /// <summary>Every argument becomes the family of <paramref name="type"/>, and the result holds each of them.</summary>
        public OracleType? ConvertTo(OracleType type, int[] indexes) {
            var target = Unsized(type);
            foreach (var i in indexes)
                Accept(i, other => IsOneFamily(target, other), target);
            return indexes.Select(i => _parameters[i]).Where(other => IsOneFamily(target, other)).Aggregate(target, Join);
        }

        /// <summary>The one type of alternatives that must already agree: one family, or numbers. COALESCE also converts
        /// text to a number, but only its first argument can say that it is one.</summary>
        public OracleType? Unify(bool convertsText) {
            int[] all = [.. Enumerable.Range(0, Count)];
            if (!EveryTypeIsKnown())
                return null;
            OracleType[] types = [.. arguments.Select(static argument => argument.Type).OfType<OracleType>()];
            if (types is not [var first, ..])
                return Refuse(Refusal.Unstated);
            OracleType? result = null;
            if (OracleNumerics.Is(first) && types.All(type => OracleNumerics.Is(type) || (convertsText && type is OracleCharacterType)))
                result = HighestNumber(all);
            else if (!OracleNumerics.Is(first) && types.All(type => IsOneFamily(first, type)))
                result = ConvertTo(first, all);
            else
                return Refuse(Refusal.Unstated);
            return result is null ? null : result with { NotNull = convertsText && types.Any(static type => type.NotNull) };
        }

        /// <summary>The type without the constraint a value of another expression need not meet.</summary>
        private static OracleType Unsized(OracleType type) => type switch {
            OracleCharacterType text => new OracleCharacterType(text.Kind),
            OracleRawType => new OracleRawType(),
            OracleNumberType or OracleIntegerRangeType => OracleNumerics.OfRank(OracleNumerics.RankOf(type)!.Value),
            OracleSimpleType or OracleTimestampType or OracleYearToMonthType or OracleDayToSecondType or OracleAnchorType =>
                type.OrNull,
        };

        /// <summary>Types that differ only in a constraint, or in padding, so neither is converted to the other.</summary>
        private static bool IsOneFamily(OracleType left, OracleType right) => (left, right) switch {
            (OracleCharacterType first, OracleCharacterType second) => first.IsNational == second.IsNational,
            (OracleTimestampType first, OracleTimestampType second) => first.TimeZone == second.TimeZone,
            (OracleSimpleType first, OracleSimpleType second) => first.Kind == second.Kind,
            (OracleRawType, OracleRawType) or (OracleYearToMonthType, OracleYearToMonthType)
                or (OracleDayToSecondType, OracleDayToSecondType) => true,
            _ => false,
        };

        /// <summary>The unsized type of one family that holds both.</summary>
        private static OracleType Join(OracleType left, OracleType right) => (left, right) switch {
            (OracleCharacterType { Kind: OracleCharacterKind.Char }, OracleCharacterType { Kind: OracleCharacterKind.Varchar2 }) => Varchar2,
            (OracleCharacterType { Kind: OracleCharacterKind.NChar }, OracleCharacterType { Kind: OracleCharacterKind.NVarchar2 }) => NVarchar2,
            (OracleTimestampType first, OracleTimestampType second) =>
                new OracleTimestampType(first.TimeZone, Math.Max(first.FractionalSeconds, second.FractionalSeconds)),
            (OracleYearToMonthType first, OracleYearToMonthType second) =>
                new OracleYearToMonthType(Math.Max(first.YearPrecision, second.YearPrecision)),
            (OracleDayToSecondType first, OracleDayToSecondType second) => new OracleDayToSecondType(
                Math.Max(first.DayPrecision, second.DayPrecision), Math.Max(first.FractionalSeconds, second.FractionalSeconds)),
            _ => left,
        };
    }
}
