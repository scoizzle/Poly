using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.ConstantFolding;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using static Poly.Interpretation.Analysis.Semantics.ConversionTraits;
using static Poly.Tests.PlSql.OracleTypes;

namespace Poly.Tests.PlSql;

/// <summary>The table of conversions, through the type system. Only which pairs are contested is asked of an internal
/// type: no public surface tells such a pair from one Oracle does not convert, until a front end reports it.</summary>
public class OracleConversionTests {
    internal const ConversionTraits Session = MayFail | EnvironmentDependent;

    private static OracleTypeSystem Oracle => OracleTypeSystem.Shared;

    private static (string Category, ConversionTraits Traits) Categorize(ITypeDefinition source, ITypeDefinition target) =>
        Oracle.Rule<IConversionCategoryRule>()!.Categorize(
            new ConversionMetadata(new Constant(0), source, target, ConversionKind.BuiltIn, IsImplicit: true), Oracle);

    private static async Task AssertPair(string source, string target, string category, ConversionTraits traits, bool subtype = false) {
        var (from, to) = (T(source), T(target));
        await Assert.That(Categorize(from, to)).IsEqualTo((category, traits)).Because($"{source} -> {target}");
        await Assert.That(Oracle.IsAssignableWithoutConversion(to, from)).IsEqualTo(subtype).Because($"{source} -> {target}");
        var conversion = Oracle.Conversion(from, to);
        await Assert.That(conversion is null).IsEqualTo(subtype).Because($"{source} -> {target}");
        if (conversion is not null) {
            await Assert.That(conversion.Kind).IsEqualTo(ConversionOperatorKind.Implicit);
            await Assert.That(conversion.Method).IsNull();
        }
    }

    [Test]
    [Arguments("VARCHAR2(10)", "VARCHAR2(20)", "plsql.char.widening", None, true)]
    [Arguments("VARCHAR2(10)", "VARCHAR2", "plsql.char.widening", None, true)]
    [Arguments("VARCHAR2(10 BYTE)", "VARCHAR2(10 CHAR)", "plsql.char.widening", None, true)]
    [Arguments("VARCHAR2(10 BYTE)", "VARCHAR2(10)", "plsql.char.widening", None, true)]
    [Arguments("VARCHAR2(10)", "VARCHAR2(10 CHAR)", "plsql.char.widening", None, true)]
    [Arguments("VARCHAR2(10 CHAR)", "VARCHAR2(40 BYTE)", "plsql.char.widening", None, true)]
    [Arguments("VARCHAR2(10 CHAR)", "VARCHAR2(39 BYTE)", "plsql.char.narrowing", MayFail, false)]
    [Arguments("VARCHAR2(10 CHAR)", "VARCHAR2(39)", "plsql.char.narrowing", MayFail, false)]
    [Arguments("VARCHAR2(10)", "VARCHAR2(39 BYTE)", "plsql.char.narrowing", MayFail, false)]
    [Arguments("VARCHAR2(100)", "VARCHAR2(10)", "plsql.char.narrowing", MayFail, false)]
    [Arguments("VARCHAR2", "VARCHAR2(32767)", "plsql.char.narrowing-unproven", MayFail, false)]
    [Arguments("CHAR", "VARCHAR2(10)", "plsql.char.narrowing-unproven", MayFail, false)]
    [Arguments("NVARCHAR2", "NCHAR(10)", "plsql.char.narrowing-unproven", MayFail, false)]
    [Arguments("VARCHAR2", "NVARCHAR2(10)", "plsql.char.charset", MayFail, false)]
    [Arguments("VARCHAR2(20)", "VARCHAR2(10)", "plsql.char.narrowing", MayFail, false)]
    [Arguments("VARCHAR2(10)", "CHAR(20)", "plsql.char.widening", None, false)]
    [Arguments("CHAR(10)", "VARCHAR2", "plsql.char.widening", None, true)]
    [Arguments("CHAR(10)", "VARCHAR2(9)", "plsql.char.narrowing", MayFail, false)]
    [Arguments("VARCHAR2(10) NOT NULL", "VARCHAR2(10)", "plsql.identity", None, true)]
    [Arguments("VARCHAR2(10)", "VARCHAR2(10) NOT NULL", "plsql.not-null", MayFail, false)]
    [Arguments("VARCHAR2(10)", "VARCHAR2(20) NOT NULL", "plsql.not-null", MayFail, false)]
    [Arguments("VARCHAR2(20)", "VARCHAR2(10) NOT NULL", "plsql.char.narrowing", MayFail, false)]
    [Arguments("VARCHAR2(10) NOT NULL", "VARCHAR2(20) NOT NULL", "plsql.char.widening", None, true)]
    [Arguments("CLOB", "CLOB NOT NULL", "plsql.not-null", MayFail, false)]
    [Arguments("BOOLEAN", "BOOLEAN NOT NULL", "plsql.not-null", MayFail, false)]
    [Arguments("BOOLEAN NOT NULL", "BOOLEAN", "plsql.identity", None, true)]
    [Arguments("NVARCHAR2(10)", "NVARCHAR2(11)", "plsql.char.widening", None, true)]
    [Arguments("CHAR(10)", "VARCHAR2(10)", "plsql.char.widening", None, true)]
    [Arguments("VARCHAR2(10)", "CHAR(10)", "plsql.char.widening", None, false)]
    [Arguments("VARCHAR2(10)", "CHAR(9)", "plsql.char.narrowing", MayFail, false)]
    [Arguments("NCHAR(10)", "NVARCHAR2(10)", "plsql.char.widening", None, true)]
    [Arguments("VARCHAR2(10 CHAR)", "NVARCHAR2(20)", "plsql.char.charset", None, false)]
    [Arguments("VARCHAR2(10 CHAR)", "NVARCHAR2(19)", "plsql.char.charset", MayFail, false)]
    [Arguments("VARCHAR2(10)", "NCHAR(19)", "plsql.char.charset", MayFail, false)]
    [Arguments("VARCHAR2(10 BYTE)", "NVARCHAR2(10)", "plsql.char.charset", None, false)]
    [Arguments("NVARCHAR2(10)", "VARCHAR2(10 CHAR)", "plsql.char.charset", Lossy, false)]
    [Arguments("NVARCHAR2(10)", "VARCHAR2(40 BYTE)", "plsql.char.charset", Lossy, false)]
    [Arguments("NVARCHAR2(10)", "VARCHAR2(39 BYTE)", "plsql.char.charset", Lossy | MayFail, false)]
    [Arguments("VARCHAR2(10)", "CLOB", "plsql.char-to-clob", None, false)]
    [Arguments("VARCHAR2(10)", "NCLOB", "plsql.char-to-clob", None, false)]
    [Arguments("NCHAR(10)", "CLOB", "plsql.char-to-clob", Lossy, false)]
    [Arguments("NCHAR(10)", "NCLOB", "plsql.char-to-clob", None, false)]
    [Arguments("CLOB", "VARCHAR2", "plsql.clob-to-char", MayFail, false)]
    [Arguments("NCLOB", "NVARCHAR2(9)", "plsql.clob-to-char", MayFail, false)]
    [Arguments("NCLOB", "CHAR(9)", "plsql.clob-to-char", MayFail | Lossy, false)]
    [Arguments("CLOB", "NCLOB", "plsql.clob.charset", None, false)]
    [Arguments("NCLOB", "CLOB", "plsql.clob.charset", Lossy, false)]
    [Arguments("VARCHAR2(32760 BYTE)", "LONG", "plsql.char-to-long", None, false)]
    [Arguments("VARCHAR2(32761 BYTE)", "LONG", "plsql.char-to-long", MayFail, false)]
    [Arguments("VARCHAR2(8190)", "LONG", "plsql.char-to-long", None, false)]
    [Arguments("VARCHAR2(8191)", "LONG", "plsql.char-to-long", MayFail, false)]
    [Arguments("VARCHAR2", "LONG", "plsql.char-to-long", MayFail, false)]
    [Arguments("NVARCHAR2(10)", "LONG", "plsql.char-to-long", Lossy, false)]
    [Arguments("LONG", "VARCHAR2", "plsql.long-to-char", MayFail, false)]
    [Arguments("LONG", "NCHAR(5)", "plsql.long-to-char", MayFail, false)]
    [Arguments("LONG", "CLOB", "plsql.long-to-clob", None, false)]
    [Arguments("LONG", "NCLOB", "plsql.long-to-clob", None, false)]
    [Arguments("CLOB", "LONG", "plsql.clob-to-long", MayFail, false)]
    [Arguments("NCLOB", "LONG", "plsql.clob-to-long", MayFail | Lossy, false)]
    [Arguments("VARCHAR2(10)", "RAW(5)", "plsql.char-to-raw", MayFail, false)]
    [Arguments("LONG", "RAW", "plsql.char-to-raw", MayFail, false)]
    [Arguments("RAW(5)", "VARCHAR2(10 BYTE)", "plsql.raw-to-char", None, false)]
    [Arguments("RAW(5)", "NCHAR(9)", "plsql.raw-to-char", MayFail, false)]
    [Arguments("RAW(5)", "VARCHAR2", "plsql.raw-to-char", None, false)]
    [Arguments("RAW(16384)", "VARCHAR2", "plsql.raw-to-char", MayFail, false)]
    [Arguments("RAW", "VARCHAR2", "plsql.raw-to-char", MayFail, false)]
    [Arguments("RAW(16380)", "LONG", "plsql.raw-to-char", None, false)]
    [Arguments("RAW(16381)", "LONG", "plsql.raw-to-char", MayFail, false)]
    [Arguments("RAW(5)", "RAW(6)", "plsql.raw.widening", None, true)]
    [Arguments("RAW(5)", "RAW", "plsql.raw.widening", None, true)]
    [Arguments("RAW(6)", "RAW(5)", "plsql.raw.narrowing", MayFail, false)]
    [Arguments("RAW", "RAW(5)", "plsql.raw.narrowing-unproven", MayFail, false)]
    [Arguments("RAW(5)", "BLOB", "plsql.raw-to-blob", None, false)]
    [Arguments("BLOB", "RAW", "plsql.blob-to-raw", MayFail, false)]
    [Arguments("CHAR(18)", "ROWID", "plsql.char-to-rowid", MayFail, false)]
    [Arguments("VARCHAR2", "UROWID", "plsql.char-to-rowid", MayFail, false)]
    [Arguments("ROWID", "VARCHAR2(18)", "plsql.rowid-to-char", None, false)]
    [Arguments("ROWID", "VARCHAR2", "plsql.rowid-to-char", None, false)]
    [Arguments("ROWID", "NVARCHAR2(17)", "plsql.rowid-to-char", MayFail, false)]
    [Arguments("UROWID", "VARCHAR2", "plsql.rowid-to-char", MayFail, false)]
    [Arguments("ROWID", "UROWID", "plsql.rowid.widening", None, false)]
    [Arguments("UROWID", "ROWID", "plsql.rowid.narrowing", MayFail, false)]
    public async Task Conversion_TextAndBytes_HasCategoryAndTraits(
        string source, string target, string category, ConversionTraits traits, bool subtype) =>
        await AssertPair(source, target, category, traits, subtype);

    [Test]
    [Arguments("DATE", "VARCHAR2(9)", "plsql.date-to-char", Session | Lossy, false)]
    [Arguments("DATE", "LONG", "plsql.date-to-char", Session | Lossy, false)]
    [Arguments("TIMESTAMP", "VARCHAR2", "plsql.timestamp-to-char", Session | Lossy, false)]
    [Arguments("VARCHAR2", "TIMESTAMP", "plsql.char-to-timestamp", Session, false)]
    [Arguments("DATE", "DATE NOT NULL", "plsql.not-null", MayFail, false)]
    [Arguments("DATE NOT NULL", "DATE", "plsql.identity", None, true)]
    [Arguments("DATE", "TIMESTAMP NOT NULL", "plsql.date-to-timestamp", MayFail, false)]
    [Arguments("VARCHAR2", "INTERVAL YEAR TO MONTH", "plsql.char-to-interval", MayFail, false)]
    [Arguments("CHAR(5)", "INTERVAL DAY TO SECOND", "plsql.char-to-interval", MayFail, false)]
    [Arguments("INTERVAL YEAR TO MONTH", "VARCHAR2", "plsql.interval-to-char", MayFail, false)]
    [Arguments("DATE", "TIMESTAMP(0)", "plsql.date-to-timestamp", None, false)]
    [Arguments("DATE", "TIMESTAMP WITH TIME ZONE", "plsql.date-to-timestamp", Session, false)]
    [Arguments("DATE", "TIMESTAMP WITH LOCAL TIME ZONE", "plsql.date-to-timestamp", Session, false)]
    [Arguments("TIMESTAMP(0)", "DATE", "plsql.timestamp-to-date", None, false)]
    [Arguments("TIMESTAMP(1)", "DATE", "plsql.timestamp-to-date", Lossy, false)]
    [Arguments("TIMESTAMP(0) WITH TIME ZONE", "DATE", "plsql.timestamp-to-date", Lossy, false)]
    [Arguments("TIMESTAMP(0) WITH LOCAL TIME ZONE", "DATE", "plsql.timestamp-to-date", Lossy | EnvironmentDependent, false)]
    [Arguments("TIMESTAMP(3)", "TIMESTAMP(6)", "plsql.timestamp.widening", None, true)]
    [Arguments("TIMESTAMP(6)", "TIMESTAMP(3)", "plsql.timestamp.narrowing", Lossy, false)]
    [Arguments("TIMESTAMP(3) WITH TIME ZONE", "TIMESTAMP(9) WITH TIME ZONE", "plsql.timestamp.widening", None, true)]
    [Arguments("TIMESTAMP", "TIMESTAMP WITH TIME ZONE", "plsql.timestamp.zone", Session, false)]
    [Arguments("TIMESTAMP", "TIMESTAMP WITH LOCAL TIME ZONE", "plsql.timestamp.zone", Session, false)]
    [Arguments("TIMESTAMP", "TIMESTAMP(5) WITH TIME ZONE", "plsql.timestamp.zone", Session | Lossy, false)]
    [Arguments("TIMESTAMP WITH TIME ZONE", "TIMESTAMP", "plsql.timestamp.zone", Lossy, false)]
    [Arguments("TIMESTAMP WITH TIME ZONE", "TIMESTAMP WITH LOCAL TIME ZONE", "plsql.timestamp.zone", Lossy, false)]
    [Arguments("TIMESTAMP WITH LOCAL TIME ZONE", "TIMESTAMP WITH TIME ZONE", "plsql.timestamp.zone", EnvironmentDependent, false)]
    [Arguments("TIMESTAMP WITH LOCAL TIME ZONE", "TIMESTAMP(5) WITH TIME ZONE", "plsql.timestamp.zone", EnvironmentDependent | Lossy, false)]
    [Arguments("TIMESTAMP WITH LOCAL TIME ZONE", "TIMESTAMP", "plsql.timestamp.zone", EnvironmentDependent | Lossy, false)]
    [Arguments("INTERVAL YEAR TO MONTH", "INTERVAL YEAR(3) TO MONTH", "plsql.interval.widening", None, true)]
    [Arguments("INTERVAL YEAR TO MONTH", "INTERVAL YEAR(1) TO MONTH", "plsql.interval.narrowing", MayFail, false)]
    [Arguments("INTERVAL DAY TO SECOND", "INTERVAL DAY(3) TO SECOND(9)", "plsql.interval.widening", None, true)]
    [Arguments("INTERVAL DAY TO SECOND", "INTERVAL DAY(1) TO SECOND", "plsql.interval.narrowing", MayFail, false)]
    [Arguments("INTERVAL DAY TO SECOND", "INTERVAL DAY(3) TO SECOND(5)", "plsql.interval.narrowing", Lossy, false)]
    [Arguments("INTERVAL DAY TO SECOND", "INTERVAL DAY TO SECOND(5)", "plsql.interval.narrowing", Lossy | MayFail, false)]
    [Arguments("INTERVAL DAY TO SECOND", "INTERVAL DAY(1) TO SECOND(5)", "plsql.interval.narrowing", Lossy | MayFail, false)]
    public async Task Conversion_DatetimeAndInterval_HasCategoryAndTraits(
        string source, string target, string category, ConversionTraits traits, bool subtype) =>
        await AssertPair(source, target, category, traits, subtype);

    [Test]
    [Arguments("NUMBER(5,2)", "NUMBER(6,2)", "plsql.numeric.widening", None, true)]
    [Arguments("NUMBER(5,2)", "NUMBER", "plsql.numeric.widening", None, true)]
    [Arguments("NUMBER(3,-2)", "NUMBER(5)", "plsql.numeric.widening", None, true)]
    [Arguments("NUMBER(5,2)", "NUMBER(6,3)", "plsql.numeric.widening", None, true)]
    [Arguments("NUMBER(5,2)", "NUMBER(5,3)", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("NUMBER(5)", "NUMBER(4)", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("NUMBER(2,1)", "NUMBER(1)", "plsql.numeric.lossy", Lossy | MayFail, false)]
    [Arguments("NUMBER(2,1)", "NUMBER(2)", "plsql.numeric.lossy", Lossy, false)]
    [Arguments("NUMBER(10,2)", "NUMBER(5)", "plsql.numeric.lossy", Lossy | MayFail, false)]
    [Arguments("NUMBER", "NUMBER(38)", "plsql.numeric.narrowing-unproven", Lossy | MayFail, false)]
    [Arguments("NUMBER", "NUMBER(5,2)", "plsql.numeric.narrowing-unproven", Lossy | MayFail, false)]
    [Arguments("NUMBER", "NUMBER NOT NULL", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("NUMBER NOT NULL", "NUMBER", "plsql.numeric.widening", None, true)]
    [Arguments("PLS_INTEGER", "POSITIVE", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("NUMBER", "POSITIVE", "plsql.numeric.lossy", Lossy | MayFail, false)]
    [Arguments("NUMBER(9)", "NATURAL", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("NUMBER(1)", "PLS_INTEGER RANGE -9..9", "plsql.numeric.widening", None, false)]
    [Arguments("NUMBER(2,1)", "PLS_INTEGER RANGE -9..9", "plsql.numeric.lossy", Lossy | MayFail, false)]
    [Arguments("NUMBER(2,1)", "PLS_INTEGER RANGE -10..10", "plsql.numeric.lossy", Lossy, false)]
    [Arguments("NUMBER(2,4)", "SIGNTYPE", "plsql.numeric.lossy", Lossy, false)]
    [Arguments("NUMBER(38)", "NATURAL", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("POSITIVE", "NATURAL", "plsql.numeric.widening", None, true)]
    [Arguments("NATURAL", "POSITIVE", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("NATURAL", "PLS_INTEGER", "plsql.numeric.widening", None, true)]
    [Arguments("NATURAL", "NATURALN", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("NATURALN", "NATURAL", "plsql.numeric.widening", None, true)]
    [Arguments("NATURALN", "SIMPLE_INTEGER", "plsql.numeric.widening", None, true)]
    [Arguments("NATURAL", "SIMPLE_INTEGER", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("SIMPLE_INTEGER", "POSITIVEN", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("PLS_INTEGER NOT NULL", "SIMPLE_INTEGER", "plsql.numeric.widening", None, true)]
    [Arguments("PLS_INTEGER RANGE 0..9", "PLS_INTEGER RANGE 0..99", "plsql.numeric.widening", None, true)]
    [Arguments("PLS_INTEGER RANGE 0..9", "PLS_INTEGER RANGE 10..99", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("SIGNTYPE", "NUMBER(1)", "plsql.numeric.widening", None, false)]
    [Arguments("PLS_INTEGER RANGE -99..9", "NUMBER(1)", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("SIGNTYPE", "BINARY_FLOAT", "plsql.numeric.widening", None, false)]
    [Arguments("BINARY_FLOAT", "SIMPLE_FLOAT", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("SIMPLE_FLOAT", "BINARY_FLOAT", "plsql.numeric.widening", None, true)]
    [Arguments("SIMPLE_FLOAT", "SIMPLE_DOUBLE", "plsql.numeric.widening", None, false)]
    [Arguments("SIMPLE_DOUBLE", "BINARY_DOUBLE", "plsql.numeric.widening", None, true)]
    [Arguments("NUMBER(7)", "SIMPLE_FLOAT", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("NUMBER(9)", "PLS_INTEGER", "plsql.numeric.widening", None, false)]
    [Arguments("NUMBER(10)", "PLS_INTEGER", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("NUMBER(9,1)", "PLS_INTEGER", "plsql.numeric.lossy", Lossy, false)]
    [Arguments("NUMBER(11,1)", "PLS_INTEGER", "plsql.numeric.lossy", Lossy | MayFail, false)]
    [Arguments("NUMBER(9,-1)", "PLS_INTEGER", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("NUMBER", "PLS_INTEGER", "plsql.numeric.lossy", Lossy | MayFail, false)]
    [Arguments("NUMBER(9)", "SIMPLE_INTEGER", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("PLS_INTEGER", "SIMPLE_INTEGER", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("SIMPLE_INTEGER", "PLS_INTEGER", "plsql.numeric.widening", None, true)]
    [Arguments("PLS_INTEGER", "NUMBER", "plsql.numeric.widening", None, false)]
    [Arguments("PLS_INTEGER", "NUMBER(10)", "plsql.numeric.widening", None, false)]
    [Arguments("SIMPLE_INTEGER", "NUMBER(9)", "plsql.numeric.narrowing", MayFail, false)]
    [Arguments("PLS_INTEGER", "BINARY_FLOAT", "plsql.numeric.lossy", Lossy, false)]
    [Arguments("SIMPLE_INTEGER", "BINARY_DOUBLE", "plsql.numeric.widening", None, false)]
    [Arguments("NUMBER(7)", "BINARY_FLOAT", "plsql.numeric.widening", None, false)]
    [Arguments("NUMBER(8)", "BINARY_FLOAT", "plsql.numeric.lossy", Lossy, false)]
    [Arguments("NUMBER(2,1)", "BINARY_FLOAT", "plsql.numeric.lossy", Lossy, false)]
    [Arguments("NUMBER(15)", "BINARY_DOUBLE", "plsql.numeric.widening", None, false)]
    [Arguments("NUMBER(16)", "BINARY_DOUBLE", "plsql.numeric.lossy", Lossy, false)]
    [Arguments("NUMBER", "BINARY_DOUBLE", "plsql.numeric.lossy", Lossy, false)]
    [Arguments("BINARY_FLOAT", "BINARY_DOUBLE", "plsql.numeric.widening", None, false)]
    [Arguments("BINARY_DOUBLE", "BINARY_FLOAT", "plsql.numeric.lossy", Lossy, false)]
    [Arguments("BINARY_FLOAT", "NUMBER", "plsql.numeric.lossy", Lossy | MayFail, false)]
    [Arguments("BINARY_DOUBLE", "NUMBER(5)", "plsql.numeric.lossy", Lossy | MayFail, false)]
    [Arguments("BINARY_DOUBLE", "PLS_INTEGER", "plsql.numeric.lossy", Lossy | MayFail, false)]
    [Arguments("BINARY_FLOAT", "SIMPLE_INTEGER", "plsql.numeric.lossy", Lossy | MayFail, false)]
    [Arguments("NUMBER(5)", "VARCHAR2(40)", "plsql.number-to-char", Session, false)]
    [Arguments("PLS_INTEGER", "NCHAR(11)", "plsql.number-to-char", None, false)]
    [Arguments("PLS_INTEGER", "VARCHAR2(10)", "plsql.number-to-char", MayFail, false)]
    [Arguments("SIMPLE_INTEGER", "VARCHAR2", "plsql.number-to-char", None, false)]
    [Arguments("PLS_INTEGER", "LONG", "plsql.number-to-char", None, false)]
    [Arguments("NATURAL", "VARCHAR2(10)", "plsql.number-to-char", None, false)]
    [Arguments("SIGNTYPE", "CHAR(2)", "plsql.number-to-char", None, false)]
    [Arguments("SIGNTYPE", "CHAR(1)", "plsql.number-to-char", MayFail, false)]
    [Arguments("PLS_INTEGER", "VARCHAR2(11) NOT NULL", "plsql.number-to-char", MayFail, false)]
    [Arguments("NUMBER", "LONG", "plsql.number-to-char", Session, false)]
    [Arguments("BINARY_DOUBLE", "VARCHAR2", "plsql.number-to-char", Session | Lossy, false)]
    public async Task Conversion_Numeric_HasCategoryAndTraits(
        string source, string target, string category, ConversionTraits traits, bool subtype) =>
        await AssertPair(source, target, category, traits, subtype);

    // An indexed VARCHAR2 column compared with a number is itself converted, so its index is not used.
    [Test]
    [Arguments("VARCHAR2(10)", "NUMBER", Session)]
    [Arguments("VARCHAR2(38)", "NUMBER", Session)]
    [Arguments("VARCHAR2(39)", "NUMBER", Session | Lossy)]
    [Arguments("VARCHAR2", "NUMBER", Session | Lossy)]
    [Arguments("CHAR(10)", "NUMBER(10)", Session | Lossy)]
    [Arguments("NVARCHAR2(10)", "PLS_INTEGER", Session | Lossy)]
    [Arguments("VARCHAR2(10)", "SIMPLE_INTEGER", Session | Lossy)]
    [Arguments("VARCHAR2(10)", "BINARY_FLOAT", Session | Lossy)]
    [Arguments("VARCHAR2(10)", "BINARY_DOUBLE", Session | Lossy)]
    public async Task Conversion_CharToNumber_MayFailAndReadsTheSession(string source, string target, ConversionTraits traits) =>
        await AssertPair(source, target, "plsql.char-to-number", traits);

    [Test]
    [Arguments("VARCHAR2(10)")]
    [Arguments("CHAR(9)")]
    [Arguments("NVARCHAR2")]
    [Arguments("NCHAR(9)")]
    public async Task Conversion_CharToDate_MayFailAndReadsTheSession(string source) =>
        await AssertPair(source, "DATE", "plsql.char-to-date", Session);

    private const string Text = "VARCHAR2 CHAR NVARCHAR2 NCHAR";
    private const string Integers = "PLS_INTEGER SIMPLE_INTEGER NATURAL NATURALN POSITIVE POSITIVEN SIGNTYPE";
    private const string Binary = "BINARY_FLOAT BINARY_DOUBLE SIMPLE_FLOAT SIMPLE_DOUBLE";
    private const string Numbers = $"NUMBER {Integers} {Binary}";

    // Oracle's two published matrices, with the differences OracleConversions states; multi-word types are abbreviated.
    private static readonly Dictionary<string, string> Convertible = new() {
        ["VARCHAR2"] = $"{Text} {Numbers} CLOB NCLOB LONG DATE TS TSTZ TSLTZ YM DS RAW ROWID UROWID",
        ["CHAR"] = $"{Text} {Numbers} CLOB NCLOB LONG DATE TS TSTZ TSLTZ YM DS RAW ROWID UROWID",
        ["NVARCHAR2"] = $"{Text} {Numbers} CLOB NCLOB LONG DATE TS TSTZ TSLTZ YM DS RAW ROWID UROWID",
        ["NCHAR"] = $"{Text} {Numbers} CLOB NCLOB LONG DATE TS TSTZ TSLTZ YM DS RAW ROWID UROWID",
        ["CLOB"] = $"{Text} NCLOB LONG",
        ["NCLOB"] = $"{Text} CLOB LONG",
        ["LONG"] = $"{Text} CLOB NCLOB RAW",
        ["NUMBER"] = $"{Text} {Numbers} LONG",
        ["PLS_INTEGER"] = $"{Text} {Numbers} LONG",
        ["SIMPLE_INTEGER"] = $"{Text} {Numbers} LONG",
        ["NATURAL"] = $"{Text} {Numbers} LONG",
        ["NATURALN"] = $"{Text} {Numbers} LONG",
        ["POSITIVE"] = $"{Text} {Numbers} LONG",
        ["POSITIVEN"] = $"{Text} {Numbers} LONG",
        ["SIGNTYPE"] = $"{Text} {Numbers} LONG",
        ["BINARY_FLOAT"] = $"{Text} {Numbers}",
        ["BINARY_DOUBLE"] = $"{Text} {Numbers}",
        ["SIMPLE_FLOAT"] = $"{Text} {Numbers}",
        ["SIMPLE_DOUBLE"] = $"{Text} {Numbers}",
        ["DATE"] = $"{Text} LONG TS TSTZ TSLTZ",
        ["TS"] = $"{Text} DATE TSTZ TSLTZ",
        ["TSTZ"] = $"{Text} DATE TS TSLTZ",
        ["TSLTZ"] = $"{Text} DATE TS TSTZ",
        ["YM"] = $"{Text}",
        ["DS"] = $"{Text}",
        ["RAW"] = $"{Text} LONG BLOB",
        ["BLOB"] = "RAW",
        ["ROWID"] = $"{Text} UROWID",
        ["UROWID"] = $"{Text} ROWID",
        ["BOOLEAN"] = "",
        ["emp.sal%TYPE"] = "",
        ["emp%ROWTYPE"] = "",
        ["System.String"] = "",
        ["System.Int32"] = "",
    };

    // The cells Oracle's pages contradict, which must not be answered as "no conversion exists".
    private static readonly Dictionary<string, string> Contested = new() {
        ["LONG"] = $"TS TSTZ TSLTZ YM DS {Binary}",
        ["TS"] = "LONG",
        ["TSTZ"] = "LONG",
        ["TSLTZ"] = "LONG",
        ["YM"] = "LONG",
        ["DS"] = "LONG",
        ["BINARY_FLOAT"] = "LONG",
        ["BINARY_DOUBLE"] = "LONG",
        ["SIMPLE_FLOAT"] = "LONG",
        ["SIMPLE_DOUBLE"] = "LONG",
        ["CHAR"] = "BLOB",
        ["VARCHAR2"] = "BLOB",
    };

    private static HashSet<string> Pairs(Dictionary<string, string> table) => table
        .SelectMany(static row => row.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(target => (row.Key, target)))
        .Where(static pair => pair.Key != pair.target).Select(static pair => $"{pair.Key} -> {pair.target}").ToHashSet();

    private static ITypeDefinition Representative(string name) => name switch {
        "TS" => T("TIMESTAMP"),
        "TSTZ" => T("TIMESTAMP WITH TIME ZONE"),
        "TSLTZ" => T("TIMESTAMP WITH LOCAL TIME ZONE"),
        "YM" => T("INTERVAL YEAR TO MONTH"),
        "DS" => T("INTERVAL DAY TO SECOND"),
        "System.String" => ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(typeof(string)),
        "System.Int32" => ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(typeof(int)),
        _ => T(name),
    };

    [Test]
    public async Task Conversion_EveryPairOfTypes_ExistsExactlyWhereOracleStatesIt() {
        var types = Convertible.Keys.ToDictionary(static name => name, Representative);
        await Assert.That(Oracle.Sources.Single().TypesIn(null).Except(types.Values)).IsEmpty().Because("every type has a row");
        var expected = Pairs(Convertible);
        var actual = new HashSet<string>();
        var contested = new HashSet<string>();
        foreach (var (source, from) in types) {
            foreach (var (target, to) in types) {
                if (source == target)
                    continue;
                if (from is OracleType first && to is OracleType second && OracleContested.Conversion(first, second))
                    contested.Add($"{source} -> {target}");
                if (Oracle.Conversion(from, to) is not null || Oracle.IsAssignableWithoutConversion(to, from))
                    actual.Add($"{source} -> {target}");
                else
                    await Assert.That(() => Categorize(from, to)).Throws<InvalidOperationException>().Because($"{source} -> {target}");
            }
        }
        await Assert.That(string.Join("; ", actual.Except(expected))).IsEmpty().Because("Oracle states no such conversion");
        await Assert.That(string.Join("; ", expected.Except(actual))).IsEmpty().Because("Oracle states this conversion");
        await Assert.That(contested.Order()).IsEquivalentTo(Pairs(Contested).Order());
    }

    [Test]
    [Arguments("BOOLEAN", "VARCHAR2")]
    [Arguments("BOOLEAN", "NUMBER")]
    [Arguments("DATE", "NUMBER")]
    [Arguments("TIMESTAMP", "NUMBER")]
    [Arguments("INTERVAL DAY TO SECOND", "NUMBER")]
    [Arguments("INTERVAL DAY TO SECOND", "INTERVAL YEAR TO MONTH")]
    [Arguments("INTERVAL DAY TO SECOND", "DATE")]
    [Arguments("VARCHAR2", "BLOB")]
    [Arguments("CLOB", "NUMBER")]
    [Arguments("CLOB", "DATE")]
    [Arguments("emp.sal%TYPE", "NUMBER")]
    public async Task Classify_PairOracleDoesNotConvert_IsNoneBothWays(string first, string second) {
        foreach (var (source, target) in new[] { (T(first), T(second)), (T(second), T(first)) })
            await Assert.That(ConversionRules.Classify(Oracle, source, target, explicitAllowed: true).Kind).IsEqualTo(ConversionKind.None);
    }

    [Test]
    [Arguments("NUMBER", "PLS_INTEGER", ConversionKind.Numeric)]
    [Arguments("PLS_INTEGER", "BINARY_FLOAT", ConversionKind.Numeric)]
    [Arguments("BINARY_DOUBLE", "NUMBER(5)", ConversionKind.Numeric)]
    [Arguments("VARCHAR2(10)", "NUMBER", ConversionKind.BuiltIn)]
    [Arguments("NUMBER", "VARCHAR2(10)", ConversionKind.BuiltIn)]
    [Arguments("VARCHAR2(10)", "DATE", ConversionKind.BuiltIn)]
    [Arguments("CHAR(10)", "VARCHAR2(5)", ConversionKind.BuiltIn)]
    [Arguments("TIMESTAMP", "DATE", ConversionKind.BuiltIn)]
    [Arguments("VARCHAR2(100)", "VARCHAR2(10)", ConversionKind.BuiltIn)]
    [Arguments("VARCHAR2(10)", "VARCHAR2(10) NOT NULL", ConversionKind.BuiltIn)]
    [Arguments("NUMBER(10,2)", "NUMBER(5)", ConversionKind.Numeric)]
    [Arguments("PLS_INTEGER", "POSITIVE", ConversionKind.Numeric)]
    [Arguments("VARCHAR2(10)", "VARCHAR2(20)", ConversionKind.ReferenceOrBoxing)]
    [Arguments("NUMBER(5,2)", "NUMBER(5,2)", ConversionKind.Identity)]
    public async Task Classify_ImplicitPair_IsNumericOnlyBetweenNumericTypes(string source, string target, ConversionKind kind) =>
        await Assert.That(ConversionRules.Classify(Oracle, T(source), T(target), explicitAllowed: false).Kind).IsEqualTo(kind);

    [Test]
    public async Task Categorize_SameType_IsIdentity() =>
        await Assert.That(Categorize(T("DATE"), T("DATE"))).IsEqualTo(("plsql.identity", None));

    private static TypeCast Cast(Node operand, string target) => new(operand, new TypeDefinitionReference(T(target)));

    private static ConversionMetadata Recorded(string source, string target) {
        var value = new Parameter("p", new TypeDefinitionReference(T(source)));
        var x = new Variable("x");
        var unit = new Block([new Assignment(x, Cast(value, target)), x], [x]);
        return Interpreter.Analyze(unit, Oracle).GetConversions().Single();
    }

    [Test]
    [Arguments("VARCHAR2(10)", "NUMBER", ConversionKind.BuiltIn, "plsql.char-to-number", Session)]
    [Arguments("NUMBER(9,1)", "PLS_INTEGER", ConversionKind.Numeric, "plsql.numeric.lossy", Lossy)]
    public async Task Analysis_RecordedConversion_CarriesOraclesCategoryAndTraits(
        string source, string target, ConversionKind kind, string category, ConversionTraits traits) {
        var conversion = Recorded(source, target);
        await Assert.That(conversion.Kind).IsEqualTo(kind);
        await Assert.That(conversion.Category).IsEqualTo(category);
        await Assert.That(conversion.Traits).IsEqualTo(traits);
    }

    // The front end stamps its own types, so no pass but the recorder runs.
    [Test]
    public async Task UseConversionMetadata_StampedTree_RecordsOperandAndAssignmentWithoutAnotherPass() {
        var (code, wide, narrow, forty2) = (new Variable("code"), new Variable("wide"), new Variable("narrow"), new Constant(42m));
        var comparison = new Equal(code, forty2);
        var assignment = new Assignment(narrow, wide);
        var analyzer = new AnalyzerBuilder()
            .AddAnalyzer(new Binder(new() {
                [code] = "VARCHAR2(10)", [forty2] = "NUMBER", [comparison] = "BOOLEAN", [wide] = "VARCHAR2(100)", [narrow] = "VARCHAR2(10)",
            }))
            .UseConversionMetadata().Build();
        var conversions = analyzer.Analyze(new Block([comparison, assignment], [code, wide, narrow]),
            settings: AnalysisSettings.Default.With<ITypeSystem>(Oracle)).GetConversions();
        await Assert.That(conversions.Select(static c => (c.Node, c.SourceType.Name, c.TargetType.Name, c.Kind, c.Category, c.IsImplicit)))
            .IsEquivalentTo(new (Node, string, string, ConversionKind, string?, bool)[] {
                (code, "VARCHAR2(10)", "NUMBER", ConversionKind.BuiltIn, "plsql.char-to-number", true),
                (assignment, "VARCHAR2(100)", "VARCHAR2(10)", ConversionKind.BuiltIn, "plsql.char.narrowing", true),
            });
    }

    private sealed class Binder(Dictionary<Node, string> types) : INodeAnalyzer {
        public string PassName => "TestBinder";
        public void Analyze(AnalysisContext context, Node node) {
            foreach (var (typed, spelling) in types)
                context.SetResolvedType(typed, T(spelling));
        }
    }

    [Test]
    public async Task Adapter_OracleConversion_SpellsOraclesTypes() {
        var fact = ConversionFactAdapter.From(
            Recorded("VARCHAR2(10 CHAR)", "TIMESTAMP(3) WITH TIME ZONE"), Oracle, "plsql",
            new SourceSpan("pkg.pkb", 1, 1, 1, 9), ConversionSites.Argument, "PKG.P");
        await Assert.That((fact.SourceType, fact.TargetType)).IsEqualTo(("VARCHAR2(10 CHAR)", "TIMESTAMP(3) WITH TIME ZONE"));
        await Assert.That((fact.Kind, fact.Category, fact.Traits))
            .IsEqualTo((ConversionKind.BuiltIn, "plsql.char-to-timestamp", Session));
    }

    private static object? ConstLocalValue(object literal, string target) {
        var x = new Variable("x") { IsConst = true };
        var analysis = Interpreter.Analyze(new Block([new Assignment(x, Cast(new Constant(literal), target)), x], [x]), Oracle);
        return analysis.GetMetadata<ConstantValueMetadata>(x)?.Value;
    }

    [Test]
    [Arguments(123.456, "NUMBER(2)")]
    [Arguments(123, "NUMBER(2)")]
    [Arguments(1.55, "NUMBER(2,1)")]
    [Arguments(2.5, "PLS_INTEGER")]
    [Arguments(2.5, "SIMPLE_INTEGER")]
    [Arguments(0.1, "BINARY_FLOAT")]
    public async Task ConstantCast_ToAnOracleNumber_IsNotFoldedByAnotherLanguagesRules(object literal, string target) {
        await Assert.That(ConstLocalValue(literal, target)).IsNull();
        if (literal is double number)
            await Assert.That(ConstLocalValue((decimal)number, target)).IsNull();
    }

    [Test]
    [Arguments("NUMBER(2)")]
    [Arguments("PLS_INTEGER")]
    [Arguments("VARCHAR2(1)")]
    [Arguments("DATE")]
    public async Task Compile_CastToAnOracleType_IsRefused(string target) {
        await Assert.That(() => Interpreter.Compile(Cast(new Constant(123), target), Oracle)).Throws<VmCompileRejectedException>();
        await Assert.That(() => Interpreter.Compile(Cast(Cast(new Constant(123), "BINARY_DOUBLE"), target), Oracle))
            .Throws<VmCompileRejectedException>();
    }
}
