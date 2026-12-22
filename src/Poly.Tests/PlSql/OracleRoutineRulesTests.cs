using System.Globalization;

using Poly.Extensions.PlSql;
using Poly.Introspection;

using static Poly.Tests.PlSql.OracleTypes;

namespace Poly.Tests.PlSql;

/// <summary>
/// What each built-in converts. It tests internal types because the rules are Oracle's own tables, one page a function, and
/// a front end reaches them only through a parser and a binder that would hide which rule answered.
/// </summary>
public class OracleRoutineRulesTests {
    // "NULL" is the literal, "?" an expression without a type, and "NUMBER=5" a constant.
    private static OracleArgument Argument(string text) => text switch {
        "NULL" => OracleArgument.Null,
        "?" => OracleArgument.Unresolved,
        _ when text.Split('=') is [var type, var value] => OracleArgument.Of(T(type), decimal.Parse(value, CultureInfo.InvariantCulture)),
        _ => OracleArgument.Of(T(text)),
    };

    private static OracleArgument[] Arguments(string text) =>
        [.. text.Split("; ", StringSplitOptions.RemoveEmptyEntries).Select(Argument)];

    private static string Spell<T>(OracleRuling<T>? ruling, Func<T, string> spell) => ruling switch {
        null => "unknown name",
        OracleStated<T> stated => spell(stated.Value),
        OracleUnstated<T> => "unstated",
        OracleDisputed<T> => "contested",
        OracleUndecided<T> => "undecided",
    };

    private static string Spell(OracleRuling<ITypeMethod>? ruling) => Spell(ruling, static method =>
        $"{string.Join("; ", method.Parameters.Select(static parameter => parameter.ParameterTypeDefinition.Name))} -> {method.MemberTypeDefinition.Name}");

    [Test]
    // ||
    [Arguments("||", "VARCHAR2(3); VARCHAR2(4)", "VARCHAR2(3); VARCHAR2(4) -> VARCHAR2(7)")]
    [Arguments("||", "CHAR(3); CHAR(4)", "CHAR(3); CHAR(4) -> CHAR(7)")]
    [Arguments("||", "CHAR(3); VARCHAR2(4)", "CHAR(3); VARCHAR2(4) -> VARCHAR2(7)")]
    [Arguments("||", "CHAR(3); PLS_INTEGER", "CHAR(3); VARCHAR2 -> VARCHAR2(14)")]
    [Arguments("||", "PLS_INTEGER; PLS_INTEGER", "VARCHAR2; VARCHAR2 -> VARCHAR2(22 BYTE)")]
    [Arguments("||", "CHAR(3); DATE", "CHAR(3); VARCHAR2 -> VARCHAR2")]
    [Arguments("||", "NUMBER; CHAR(3)", "VARCHAR2; CHAR(3) -> VARCHAR2")]
    [Arguments("||", "VARCHAR2(3 BYTE); VARCHAR2(4 CHAR)", "VARCHAR2(3 BYTE); VARCHAR2(4 CHAR) -> VARCHAR2(7 CHAR)")]
    [Arguments("||", "VARCHAR2(3 BYTE); VARCHAR2(4 BYTE)", "VARCHAR2(3 BYTE); VARCHAR2(4 BYTE) -> VARCHAR2(7 BYTE)")]
    [Arguments("||", "VARCHAR2; VARCHAR2(4)", "VARCHAR2; VARCHAR2(4) -> VARCHAR2")]
    [Arguments("||", "VARCHAR2(32767); VARCHAR2(1)", "VARCHAR2(32767); VARCHAR2(1) -> VARCHAR2")]
    [Arguments("||", "VARCHAR2(3); NULL", "VARCHAR2(3); VARCHAR2 -> VARCHAR2(3)")]
    [Arguments("||", "NULL; NULL", "VARCHAR2; VARCHAR2 -> VARCHAR2")]
    [Arguments("||", "CLOB; VARCHAR2(3)", "CLOB; VARCHAR2(3) -> CLOB")]
    [Arguments("||", "CLOB; NUMBER", "CLOB; VARCHAR2 -> CLOB")]
    [Arguments("||", "CLOB; NCHAR(3)", "NCLOB; NCHAR(3) -> NCLOB")]
    [Arguments("||", "NCLOB; VARCHAR2(3)", "NCLOB; NVARCHAR2 -> NCLOB")]
    [Arguments("||", "VARCHAR2(3); NVARCHAR2(4)", "NVARCHAR2; NVARCHAR2(4) -> NVARCHAR2(10)")]
    [Arguments("||", "VARCHAR2(3 BYTE); NVARCHAR2(4)", "NVARCHAR2; NVARCHAR2(4) -> NVARCHAR2(7)")]
    [Arguments("||", "NCHAR(3); NUMBER", "NCHAR(3); NVARCHAR2 -> NVARCHAR2")]
    [Arguments("||", "RAW(3); CHAR(1)", "VARCHAR2; CHAR(1) -> VARCHAR2")]
    [Arguments("||", "BOOLEAN; CHAR(1)", "unstated")]
    [Arguments("||", "BLOB; CHAR(1)", "unstated")]
    [Arguments("||", "?; CHAR(1)", "undecided")]
    [Arguments("||", "CHAR(1)", "unstated")]
    [Arguments("CONCAT", "CHAR(3); DATE", "CHAR(3); VARCHAR2 -> VARCHAR2")]
    // LIKE
    [Arguments("LIKE", "NUMBER; CHAR(3)", "VARCHAR2; CHAR(3) -> BOOLEAN")]
    [Arguments("LIKE", "VARCHAR2(9); CHAR(3); CHAR(1)", "VARCHAR2(9); CHAR(3); CHAR(1) -> BOOLEAN")]
    [Arguments("LIKE", "VARCHAR2(9); NVARCHAR2(3)", "VARCHAR2(9); VARCHAR2 -> BOOLEAN")]
    [Arguments("LIKE", "NVARCHAR2(9); CHAR(3)", "NVARCHAR2(9); NVARCHAR2 -> BOOLEAN")]
    [Arguments("LIKE", "CLOB; CHAR(3)", "CLOB; CHAR(3) -> BOOLEAN")]
    [Arguments("LIKE", "DATE; CHAR(3)", "VARCHAR2; CHAR(3) -> BOOLEAN")]
    [Arguments("LIKE", "VARCHAR2(9); NULL", "VARCHAR2(9); VARCHAR2 -> BOOLEAN")]
    [Arguments("LIKE", "BOOLEAN; CHAR(3)", "unstated")]
    [Arguments("LIKE", "?; CHAR(3)", "undecided")]
    // NVL, NVL2
    [Arguments("NVL", "VARCHAR2(9); NUMBER", "VARCHAR2(9); VARCHAR2 -> VARCHAR2")]
    [Arguments("NVL", "CHAR(9); CHAR(1)", "CHAR(9); CHAR(1) -> VARCHAR2")]
    [Arguments("NVL", "NVARCHAR2(9); CHAR(1)", "NVARCHAR2(9); NVARCHAR2 -> NVARCHAR2")]
    [Arguments("NVL", "VARCHAR2(9); CLOB", "VARCHAR2(9); VARCHAR2 -> VARCHAR2")]
    [Arguments("NVL", "NUMBER(5); CHAR(1)", "NUMBER(5); NUMBER -> NUMBER")]
    [Arguments("NVL", "NUMBER(5); BINARY_DOUBLE", "BINARY_DOUBLE; BINARY_DOUBLE -> BINARY_DOUBLE")]
    [Arguments("NVL", "PLS_INTEGER; NUMBER(1)", "NUMBER; NUMBER(1) -> NUMBER")]
    [Arguments("NVL", "PLS_INTEGER; NATURALN", "PLS_INTEGER; NATURALN -> PLS_INTEGER NOT NULL")]
    [Arguments("NVL", "DATE; VARCHAR2(9)", "DATE; DATE -> DATE")]
    [Arguments("NVL", "DATE; TIMESTAMP", "DATE; DATE -> DATE")]
    [Arguments("NVL", "TIMESTAMP(3); TIMESTAMP(9)", "TIMESTAMP(3); TIMESTAMP(9) -> TIMESTAMP(9)")]
    [Arguments("NVL", "BOOLEAN; BOOLEAN", "BOOLEAN; BOOLEAN -> BOOLEAN")]
    [Arguments("NVL", "VARCHAR2(9); NULL", "VARCHAR2(9); VARCHAR2 -> VARCHAR2")]
    [Arguments("NVL", "VARCHAR2(9); ?", "VARCHAR2(9); VARCHAR2 -> VARCHAR2")]
    [Arguments("NVL", "NUMBER; ?", "undecided")]
    [Arguments("NVL", "NUMBER; DATE", "unstated")]
    [Arguments("NVL", "DATE; NUMBER", "unstated")]
    [Arguments("NVL", "BLOB; VARCHAR2(9)", "contested")]
    [Arguments("NVL", "NULL; NUMBER", "unstated")]
    [Arguments("NVL", "?; NUMBER", "undecided")]
    [Arguments("NVL2", "DATE; VARCHAR2(9); NUMBER", "DATE; VARCHAR2(9); VARCHAR2 -> VARCHAR2")]
    [Arguments("NVL2", "?; NUMBER(5); BINARY_FLOAT", "VARCHAR2; BINARY_FLOAT; BINARY_FLOAT -> BINARY_FLOAT")]
    // Only one branch is returned, so the result refuses NULL only when both do.
    [Arguments("NVL2", "DATE; PLS_INTEGER NOT NULL; PLS_INTEGER", "DATE; PLS_INTEGER NOT NULL; PLS_INTEGER -> PLS_INTEGER")]
    [Arguments("NVL2", "DATE; PLS_INTEGER; PLS_INTEGER NOT NULL", "DATE; PLS_INTEGER; PLS_INTEGER NOT NULL -> PLS_INTEGER")]
    [Arguments("NVL2", "DATE; PLS_INTEGER NOT NULL; PLS_INTEGER NOT NULL", "DATE; PLS_INTEGER NOT NULL; PLS_INTEGER NOT NULL -> PLS_INTEGER NOT NULL")]
    [Arguments("NVL2", "DATE; LONG; CHAR(1)", "unstated")]
    // COALESCE
    [Arguments("COALESCE", "NUMBER(5); PLS_INTEGER; BINARY_FLOAT", "BINARY_FLOAT; BINARY_FLOAT; BINARY_FLOAT -> BINARY_FLOAT")]
    [Arguments("COALESCE", "NUMBER(5); VARCHAR2(9)", "NUMBER(5); NUMBER -> NUMBER")]
    [Arguments("COALESCE", "CHAR(9); VARCHAR2(5); NULL", "CHAR(9); VARCHAR2(5); CHAR -> VARCHAR2")]
    [Arguments("COALESCE", "DATE; DATE NOT NULL", "DATE; DATE NOT NULL -> DATE NOT NULL")]
    [Arguments("COALESCE", "VARCHAR2(9); NUMBER(5)", "unstated")]
    [Arguments("COALESCE", "NUMBER; DATE", "unstated")]
    [Arguments("COALESCE", "VARCHAR2(9); NVARCHAR2(9)", "unstated")]
    [Arguments("COALESCE", "NULL; NULL", "unstated")]
    [Arguments("COALESCE", "NUMBER; ?", "undecided")]
    [Arguments("COALESCE", "NUMBER", "unstated")]
    // DECODE
    [Arguments("DECODE", "NUMBER; CHAR(1); NUMBER; NUMBER; CHAR(2)", "CHAR; CHAR(1); NUMBER; CHAR; NUMBER -> NUMBER")]
    [Arguments("DECODE", "VARCHAR2(9); NUMBER; CHAR(1); CHAR(2)", "NUMBER; NUMBER; CHAR(1); CHAR(2) -> VARCHAR2")]
    [Arguments("DECODE", "NUMBER(5); NUMBER; NULL; NUMBER(3)", "NUMBER(5); NUMBER; VARCHAR2; VARCHAR2 -> VARCHAR2")]
    [Arguments("DECODE", "NUMBER; NUMBER; NVARCHAR2(5); CHAR(1)", "NUMBER; NUMBER; NVARCHAR2(5); NVARCHAR2 -> NVARCHAR2")]
    [Arguments("DECODE", "DATE; DATE; DATE", "DATE; DATE; DATE -> DATE")]
    [Arguments("DECODE", "NUMBER; NUMBER; NUMBER; BINARY_DOUBLE", "contested")]
    [Arguments("DECODE", "BINARY_DOUBLE; NUMBER; NUMBER", "contested")]
    [Arguments("DECODE", "BINARY_DOUBLE; NUMBER; CHAR(1)", "contested")]
    [Arguments("DECODE", "CHAR(1); CHAR(1); NUMBER; BINARY_FLOAT", "contested")]
    [Arguments("DECODE", "BINARY_DOUBLE; NUMBER; BINARY_DOUBLE", "BINARY_DOUBLE; BINARY_DOUBLE; BINARY_DOUBLE -> BINARY_DOUBLE")]
    [Arguments("DECODE", "NUMBER; NULL; CHAR(1)", "unstated")]
    [Arguments("DECODE", "NUMBER; DATE; CHAR(1)", "unstated")]
    [Arguments("DECODE", "?; NUMBER; CHAR(1)", "undecided")]
    [Arguments("DECODE", "NUMBER; NUMBER", "unstated")]
    // GREATEST, LEAST
    [Arguments("GREATEST", "NUMBER(1); CHAR(5); BINARY_FLOAT", "BINARY_FLOAT; BINARY_FLOAT; BINARY_FLOAT -> BINARY_FLOAT")]
    [Arguments("LEAST", "CHAR(5); NUMBER", "CHAR(5); CHAR -> VARCHAR2")]
    [Arguments("GREATEST", "NCHAR(5); CHAR(5)", "NCHAR(5); NCHAR -> NVARCHAR2")]
    [Arguments("GREATEST", "DATE; VARCHAR2(9); TIMESTAMP", "DATE; DATE; DATE -> DATE")]
    [Arguments("GREATEST", "DATE; NUMBER", "unstated")]
    [Arguments("GREATEST", "NULL; NUMBER", "unstated")]
    [Arguments("GREATEST", "?; NUMBER", "undecided")]
    // TO_NUMBER, TO_DATE, TO_CHAR
    [Arguments("TO_NUMBER", "VARCHAR2(9)", "VARCHAR2(9) -> NUMBER")]
    [Arguments("TO_NUMBER", "NUMBER(5)", "NUMBER(5) -> NUMBER")]
    [Arguments("TO_NUMBER", "CLOB; CHAR(3)", "VARCHAR2; CHAR(3) -> NUMBER")]
    [Arguments("TO_NUMBER", "?", "VARCHAR2 -> NUMBER")]
    [Arguments("TO_NUMBER", "BOOLEAN", "unstated")]
    [Arguments("TO_DATE", "DATE", "VARCHAR2 -> DATE")]
    [Arguments("TO_DATE", "NUMBER; CHAR(1)", "VARCHAR2; CHAR(1) -> DATE")]
    [Arguments("TO_DATE", "NVARCHAR2(9)", "NVARCHAR2(9) -> DATE")]
    [Arguments("TO_DATE", "NULL", "VARCHAR2 -> DATE")]
    [Arguments("TO_CHAR", "NUMBER(5)", "NUMBER(5) -> VARCHAR2")]
    [Arguments("TO_CHAR", "DATE; CHAR(4)", "DATE; CHAR(4) -> VARCHAR2")]
    [Arguments("TO_CHAR", "TIMESTAMP WITH TIME ZONE", "TIMESTAMP WITH TIME ZONE -> VARCHAR2")]
    [Arguments("TO_CHAR", "INTERVAL DAY TO SECOND", "INTERVAL DAY TO SECOND -> VARCHAR2")]
    [Arguments("TO_CHAR", "NCLOB", "NCLOB -> VARCHAR2")]
    [Arguments("TO_CHAR", "BOOLEAN", "unstated")]
    // Text functions
    [Arguments("SUBSTR", "VARCHAR2(100); NUMBER; NUMBER=5", "VARCHAR2(100); NUMBER; NUMBER -> VARCHAR2(5 CHAR)")]
    [Arguments("SUBSTR", "CHAR(4); NUMBER; NUMBER=5", "CHAR(4); NUMBER; NUMBER -> VARCHAR2(4)")]
    [Arguments("SUBSTR", "NCHAR(9); NUMBER; NUMBER=5", "NCHAR(9); NUMBER; NUMBER -> NVARCHAR2(5)")]
    [Arguments("SUBSTR", "DATE; PLS_INTEGER; PLS_INTEGER=5", "VARCHAR2; PLS_INTEGER; PLS_INTEGER -> VARCHAR2(5 CHAR)")]
    [Arguments("SUBSTR", "VARCHAR2(100); NUMBER; NUMBER", "VARCHAR2(100); NUMBER; NUMBER -> VARCHAR2")]
    [Arguments("SUBSTR", "VARCHAR2(100); NUMBER; NUMBER=0", "VARCHAR2(100); NUMBER; NUMBER -> VARCHAR2")]
    [Arguments("SUBSTR", "VARCHAR2(100); NUMBER; NUMBER=2.5", "VARCHAR2(100); NUMBER; NUMBER -> VARCHAR2")]
    [Arguments("SUBSTR", "VARCHAR2(100); CHAR(1)", "VARCHAR2(100); NUMBER -> VARCHAR2")]
    [Arguments("SUBSTR", "VARCHAR2(100); BINARY_FLOAT", "VARCHAR2(100); NUMBER -> VARCHAR2")]
    [Arguments("SUBSTR", "CLOB; NUMBER; NUMBER=5", "CLOB; NUMBER; NUMBER -> CLOB")]
    [Arguments("SUBSTR", "VARCHAR2(9); DATE", "unstated")]
    [Arguments("SUBSTR", "?; NUMBER", "undecided")]
    [Arguments("INSTR", "NUMBER; CHAR(1); CHAR(1)", "VARCHAR2; CHAR(1); NUMBER -> NUMBER")]
    [Arguments("INSTR", "CLOB; CHAR(1)", "CLOB; CHAR(1) -> NUMBER")]
    [Arguments("LENGTH", "NUMBER", "VARCHAR2 -> NUMBER")]
    [Arguments("LENGTH", "CLOB", "CLOB -> NUMBER")]
    [Arguments("LENGTH", "?", "VARCHAR2 -> NUMBER")]
    [Arguments("UPPER", "CHAR(5)", "CHAR(5) -> CHAR(5)")]
    [Arguments("LOWER", "VARCHAR2(5) NOT NULL", "VARCHAR2(5) NOT NULL -> VARCHAR2(5)")]
    [Arguments("UPPER", "DATE", "VARCHAR2 -> VARCHAR2")]
    [Arguments("UPPER", "?", "undecided")]
    [Arguments("INITCAP", "CLOB", "VARCHAR2 -> VARCHAR2")]
    [Arguments("TRIM", "CHAR(5)", "CHAR(5) -> VARCHAR2(5)")]
    [Arguments("TRIM", "NUMBER; NUMBER", "VARCHAR2; VARCHAR2 -> VARCHAR2")]
    [Arguments("LTRIM", "NCHAR(5); CHAR(1)", "NCHAR(5); CHAR(1) -> NVARCHAR2(5)")]
    [Arguments("RTRIM", "CLOB", "CLOB -> CLOB")]
    [Arguments("LPAD", "NUMBER; NUMBER; CHAR(1)", "VARCHAR2; NUMBER; CHAR(1) -> VARCHAR2")]
    [Arguments("RPAD", "CHAR(5); CHAR(2)", "CHAR(5); NUMBER -> VARCHAR2")]
    [Arguments("REPLACE", "CHAR(5); CHAR(1); NUMBER", "CHAR(5); CHAR(1); VARCHAR2 -> VARCHAR2")]
    [Arguments("REPLACE", "NCLOB; CHAR(1)", "NCLOB; CHAR(1) -> NCLOB")]
    // Dates and rounding
    [Arguments("TRUNC", "DATE", "DATE -> DATE")]
    [Arguments("TRUNC", "TIMESTAMP; CHAR(2)", "DATE; CHAR(2) -> DATE")]
    [Arguments("ROUND", "NUMBER(5,2); NUMBER", "NUMBER(5,2); NUMBER -> NUMBER")]
    [Arguments("ROUND", "BINARY_FLOAT", "BINARY_FLOAT -> BINARY_FLOAT")]
    [Arguments("TRUNC", "BINARY_FLOAT; NUMBER", "BINARY_FLOAT; NUMBER -> NUMBER")]
    [Arguments("TRUNC", "VARCHAR2(9)", "NUMBER -> NUMBER")]
    [Arguments("TRUNC", "VARCHAR2(9); CHAR(2)", "unstated")]
    [Arguments("TRUNC", "INTERVAL DAY TO SECOND", "unstated")]
    [Arguments("ROUND", "NULL", "unstated")]
    [Arguments("ROUND", "?", "undecided")]
    [Arguments("ADD_MONTHS", "TIMESTAMP; NUMBER", "DATE; NUMBER -> DATE")]
    [Arguments("ADD_MONTHS", "CHAR(9); CHAR(1)", "DATE; NUMBER -> DATE")]
    [Arguments("ADD_MONTHS", "NUMBER; NUMBER", "unstated")]
    [Arguments("LAST_DAY", "TIMESTAMP WITH TIME ZONE", "DATE -> DATE")]
    [Arguments("MONTHS_BETWEEN", "DATE; TIMESTAMP", "DATE; DATE -> NUMBER")]
    [Arguments("NEXT_DAY", "TIMESTAMP; NUMBER", "DATE; VARCHAR2 -> DATE")]
    [Arguments("TO_TIMESTAMP", "DATE; CHAR(4)", "VARCHAR2; CHAR(4) -> TIMESTAMP(9)")]
    [Arguments("TO_TIMESTAMP_TZ", "CHAR(9)", "CHAR(9) -> TIMESTAMP(9) WITH TIME ZONE")]
    [Arguments("CURRENT_TIMESTAMP", "NUMBER=3", "NUMBER -> TIMESTAMP(3) WITH TIME ZONE")]
    [Arguments("LOCALTIMESTAMP", "NUMBER", "NUMBER -> TIMESTAMP(9)")]
    // Arithmetic
    [Arguments("**", "PLS_INTEGER; NUMBER(5)", "NUMBER; NUMBER(5) -> NUMBER")]
    [Arguments("POWER", "NUMBER; BINARY_FLOAT", "BINARY_DOUBLE; BINARY_DOUBLE -> BINARY_DOUBLE")]
    [Arguments("**", "CHAR(1); NUMBER", "NUMBER; NUMBER -> NUMBER")]
    [Arguments("**", "DATE; NUMBER", "unstated")]
    [Arguments("**", "?; NUMBER", "undecided")]
    [Arguments("MOD", "PLS_INTEGER; NUMBER", "NUMBER; NUMBER -> NUMBER")]
    [Arguments("MOD", "PLS_INTEGER; PLS_INTEGER", "PLS_INTEGER; PLS_INTEGER -> PLS_INTEGER")]
    [Arguments("ABS", "NUMBER(5,2)", "NUMBER(5,2) -> NUMBER")]
    [Arguments("CEIL", "CHAR(3)", "NUMBER -> NUMBER")]
    [Arguments("FLOOR", "BINARY_FLOAT", "BINARY_FLOAT -> BINARY_FLOAT")]
    [Arguments("SQRT", "PLS_INTEGER", "NUMBER -> NUMBER")]
    [Arguments("SQRT", "BINARY_DOUBLE", "BINARY_DOUBLE -> BINARY_DOUBLE")]
    [Arguments("SIGN", "VARCHAR2(9)", "NUMBER -> NUMBER")]
    [Arguments("SIGN", "DATE", "unstated")]
    [Arguments("NULLIF", "NUMBER(5); PLS_INTEGER", "NUMBER(5); NUMBER -> NUMBER")]
    [Arguments("NULLIF", "NUMBER; CHAR(1)", "unstated")]
    [Arguments("NULLIF", "DATE; DATE", "DATE; DATE -> DATE")]
    // Conversions of texts and bytes
    [Arguments("CHR", "CHAR(2)", "NUMBER -> VARCHAR2(1 CHAR)")]
    [Arguments("ASCII", "NUMBER", "VARCHAR2 -> NUMBER")]
    [Arguments("TO_CLOB", "NUMBER", "VARCHAR2 -> CLOB")]
    [Arguments("HEXTORAW", "CHAR(3)", "CHAR(3) -> RAW(2)")]
    [Arguments("RAWTOHEX", "RAW(2)", "RAW(2) -> VARCHAR2(4 BYTE)")]
    [Arguments("RAWTOHEX", "VARCHAR2(4)", "unstated")]
    // Aggregates
    [Arguments("COUNT", "", " -> NUMBER")]
    [Arguments("COUNT", "DATE", "DATE -> NUMBER")]
    [Arguments("SUM", "VARCHAR2(9)", "NUMBER -> NUMBER")]
    [Arguments("SUM", "NUMBER(5,2)", "NUMBER(5,2) -> NUMBER")]
    [Arguments("AVG", "BINARY_DOUBLE", "BINARY_DOUBLE -> BINARY_DOUBLE")]
    [Arguments("AVG", "PLS_INTEGER", "PLS_INTEGER -> NUMBER")]
    [Arguments("SUM", "DATE", "unstated")]
    [Arguments("SUM", "?", "undecided")]
    [Arguments("MIN", "VARCHAR2(9) NOT NULL", "VARCHAR2(9) NOT NULL -> VARCHAR2(9)")]
    [Arguments("MAX", "DATE", "DATE -> DATE")]
    [Arguments("MAX", "CLOB", "unstated")]
    // Procedures
    [Arguments("DBMS_OUTPUT.PUT_LINE", "DATE", "VARCHAR2 -> NO VALUE")]
    [Arguments("DBMS_OUTPUT.PUT_LINE", "CLOB", "VARCHAR2 -> NO VALUE")]
    [Arguments("DBMS_OUTPUT.PUT_LINE", "VARCHAR2(9)", "VARCHAR2(9) -> NO VALUE")]
    [Arguments("DBMS_OUTPUT.PUT_LINE", "BOOLEAN", "unstated")]
    [Arguments("RAISE_APPLICATION_ERROR", "NUMBER; CHAR(9)", "NUMBER; CHAR(9) -> NO VALUE")]
    [Arguments("RAISE_APPLICATION_ERROR", "CHAR(6); NUMBER; BOOLEAN", "NUMBER; VARCHAR2; BOOLEAN -> NO VALUE")]
    [Arguments("RAISE_APPLICATION_ERROR", "NUMBER; CHAR(9); NUMBER", "unstated")]
    [Arguments("SQLERRM", "NUMBER", "NUMBER -> VARCHAR2")]
    [Arguments("NO_SUCH_FUNCTION", "NUMBER", "unknown name")]
    public async Task Find_Call_StatesWhatEachArgumentBecomes(string name, string arguments, string expected) {
        await Assert.That(Spell(OracleRoutineRules.Find(name, Arguments(arguments)))).IsEqualTo(expected);
        await Assert.That(Spell(OracleRoutineRules.Find(name.ToLowerInvariant(), Arguments(arguments)))).IsEqualTo(expected);
    }

    [Test]
    [Arguments("SYSDATE", "DATE", nameof(OracleRoutineContext.Anywhere))]
    [Arguments("SYSTIMESTAMP", "TIMESTAMP WITH TIME ZONE", nameof(OracleRoutineContext.Anywhere))]
    [Arguments("USER", "VARCHAR2", nameof(OracleRoutineContext.Anywhere))]
    [Arguments("CURRENT_DATE", "DATE", nameof(OracleRoutineContext.Anywhere))]
    [Arguments("CURRENT_TIMESTAMP", "TIMESTAMP WITH TIME ZONE", nameof(OracleRoutineContext.Anywhere))]
    [Arguments("LOCALTIMESTAMP", "TIMESTAMP", nameof(OracleRoutineContext.Anywhere))]
    [Arguments("SYS_GUID", "RAW(16)", nameof(OracleRoutineContext.Anywhere))]
    [Arguments("ROWNUM", "NUMBER", nameof(OracleRoutineContext.Sql))]
    [Arguments("SQLCODE", "PLS_INTEGER", nameof(OracleRoutineContext.PlSql))]
    [Arguments("SQLERRM", "VARCHAR2", nameof(OracleRoutineContext.PlSql))]
    public async Task FindNiladic_NameAlone_HasItsType(string name, string type, string context) {
        await Assert.That(Spell(OracleRoutineRules.FindNiladic(name))).IsEqualTo($" -> {type}");
        await Assert.That(OracleRoutineRules.ContextOf(name).ToString()).IsEqualTo(context);
    }

    [Test]
    public async Task FindNiladic_NameThatNeedsParentheses_IsNotACall() {
        await Assert.That(OracleRoutineRules.FindNiladic("COUNT")).IsNull();
        await Assert.That(OracleRoutineRules.FindNiladic("NVL")).IsNull();
        await Assert.That(OracleRoutineRules.FindNiladic("no_such_name")).IsNull();
    }

    [Test]
    public async Task ContextOf_EveryRestrictedName_IsRefusedElsewhere() {
        foreach (var name in new[] { "DECODE", "NVL2", "COUNT", "SUM", "AVG", "MIN", "MAX", "ROWNUM" })
            await Assert.That(OracleRoutineRules.ContextOf(name)).IsEqualTo(OracleRoutineContext.Sql).Because(name);
        foreach (var name in new[] { "SQLCODE", "SQLERRM", "DBMS_OUTPUT.PUT_LINE", "RAISE_APPLICATION_ERROR" })
            await Assert.That(OracleRoutineRules.ContextOf(name)).IsEqualTo(OracleRoutineContext.PlSql).Because(name);
        await Assert.That(OracleRoutineRules.ContextOf("NVL")).IsEqualTo(OracleRoutineContext.Anywhere);
        await Assert.That(OracleRoutineRules.ContextOf("NO_SUCH_FUNCTION")).IsNull();
    }

    [Test]
    [Arguments("CHAR(3); VARCHAR2(5); NULL", "VARCHAR2")]
    [Arguments("CHAR(3); CHAR(5)", "CHAR")]
    [Arguments("PLS_INTEGER; NUMBER(5)", "NUMBER")]
    [Arguments("NATURAL; POSITIVE", "PLS_INTEGER")]
    [Arguments("NUMBER; BINARY_FLOAT; BINARY_DOUBLE", "BINARY_DOUBLE")]
    [Arguments("DATE; NULL", "DATE")]
    [Arguments("TIMESTAMP(3); TIMESTAMP(9)", "TIMESTAMP(9)")]
    [Arguments("BOOLEAN; BOOLEAN", "BOOLEAN")]
    [Arguments("NUMBER; CHAR(3)", "unstated")]
    [Arguments("CHAR(3); NUMBER", "unstated")]
    [Arguments("DATE; TIMESTAMP", "unstated")]
    [Arguments("CHAR(3); NCHAR(3)", "unstated")]
    [Arguments("NULL", "unstated")]
    [Arguments("NUMBER; ?", "undecided")]
    [Arguments("NUMBER; emp.sal%TYPE", "undecided")]
    public async Task CaseResult_Results_AreOneFamilyOrTheHighestNumber(string results, string expected) =>
        await Assert.That(Spell(OracleRoutineRules.CaseResult(Arguments(results)), static type => type.Name)).IsEqualTo(expected);

    // An aggregate over no rows is NULL, whatever the type of the rows; SIMPLE_INTEGER cannot say so and becomes PLS_INTEGER.
    [Test]
    public async Task Find_AggregateOfEveryType_AdmitsNull() {
        await Assert.That(Spell(OracleRoutineRules.Find("MIN", Arguments("SIMPLE_INTEGER"))))
            .IsEqualTo("SIMPLE_INTEGER -> PLS_INTEGER");
        foreach (var type in OracleTypeSystem.Shared.Sources.Single().TypesIn(null).Cast<OracleType>()) {
            foreach (var name in new[] { "MIN", "MAX", "SUM", "AVG" }) {
                if (OracleRoutineRules.Find(name, [OracleArgument.Of(type)]) is OracleStated<ITypeMethod> { Value.MemberTypeDefinition: OracleType { NotNull: true } result })
                    Assert.Fail($"{name}({type}) -> {result}");
            }
        }
    }

    // The recorder classifies each argument against its parameter: a parameter it does not convert to would lose it.
    [Test]
    public async Task Find_EveryRoutineAndType_StatesOnlyConversionsThatExist() {
        string[] names = ["||", "LIKE", "NVL", "NVL2", "COALESCE", "DECODE", "GREATEST", "TO_NUMBER", "TO_DATE", "TO_CHAR", "SUBSTR", "INSTR",
            "LENGTH", "UPPER", "INITCAP", "TRIM", "LPAD", "REPLACE", "TRUNC", "ADD_MONTHS", "MONTHS_BETWEEN", "SUM", "MIN",
            "**", "MOD", "ABS", "SQRT", "SIGN", "NULLIF", "TO_TIMESTAMP", "TO_CLOB", "CHR", "ASCII", "HEXTORAW", "RAWTOHEX", "NEXT_DAY",
            "DBMS_OUTPUT.PUT_LINE", "RAISE_APPLICATION_ERROR"];
        OracleType[] types = [.. OracleTypeSystem.Shared.Sources.Single().TypesIn(null).Cast<OracleType>()];
        var calls = types.Select(static type => new[] { type })
            .Concat(types.SelectMany(first => types.Select(second => new[] { first, second })))
            .Concat(types.SelectMany(first => types.Select(second => new[] { first, second, first }))).ToArray();
        foreach (var name in names) {
            foreach (var call in calls) {
                if (OracleRoutineRules.Find(name, [.. call.Select(static type => OracleArgument.Of(type))]) is not OracleStated<ITypeMethod> { Value: var method })
                    continue;
                foreach (var (argument, parameter) in call.Zip(method.Parameters)) {
                    var target = parameter.ParameterTypeDefinition;
                    if (!OracleTypeSystem.Shared.IsAssignableWithoutConversion(target, argument)
                        && OracleTypeSystem.Shared.Conversion(argument, target) is null)
                        Assert.Fail($"{name}({string.Join<OracleType>(", ", call)}): {argument} -> {target.Name}");
                }
            }
        }
    }
}
