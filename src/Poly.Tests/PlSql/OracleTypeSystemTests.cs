using Poly.Extensions.PlSql;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using static Poly.Tests.PlSql.OracleTypes;

namespace Poly.Tests.PlSql;

public class OracleTypeSystemTests {
    private static OracleTypeSystem Oracle => OracleTypeSystem.Shared;

    [Test]
    [Arguments("VARCHAR2(10)")]
    [Arguments("VARCHAR2(10 BYTE)")]
    [Arguments("CHAR(10 CHAR)")]
    [Arguments("NVARCHAR2(10)")]
    [Arguments("NCHAR(1)")]
    [Arguments("VARCHAR2(32767)")]
    [Arguments("NUMBER(10)")]
    [Arguments("NUMBER(10,2)")]
    [Arguments("NUMBER(38,-84)")]
    [Arguments("NUMBER(1,127)")]
    [Arguments("RAW(16)")]
    [Arguments("TIMESTAMP(3)")]
    [Arguments("TIMESTAMP(3) WITH TIME ZONE")]
    [Arguments("TIMESTAMP(0) WITH LOCAL TIME ZONE")]
    [Arguments("INTERVAL YEAR(4) TO MONTH")]
    [Arguments("INTERVAL DAY(3) TO SECOND")]
    [Arguments("INTERVAL DAY TO SECOND(0)")]
    [Arguments("INTERVAL DAY(9) TO SECOND(9)")]
    [Arguments("emp.sal%TYPE")]
    [Arguments("emp%ROWTYPE")]
    public async Task Spell_ParameterizedType_IsOraclesOwnSpelling(string spelling) {
        await Assert.That(Oracle.Spell(T(spelling))).IsEqualTo(spelling);
        await Assert.That(T(spelling)).IsEqualTo(T(spelling));
    }

    [Test]
    public async Task Spell_DefaultParameters_AreOmitted() {
        await Assert.That(new OracleNumberType(38, 0).Name).IsEqualTo("NUMBER(38)");
        await Assert.That(new OracleTimestampType(OracleTimeZone.None, 6).Name).IsEqualTo("TIMESTAMP");
        await Assert.That(new OracleYearToMonthType(2).Name).IsEqualTo("INTERVAL YEAR TO MONTH");
        await Assert.That(new OracleDayToSecondType(2, 6).Name).IsEqualTo("INTERVAL DAY TO SECOND");
        await Assert.That(new OracleCharacterType(OracleCharacterKind.NChar, 3, OracleLengthSemantics.Char).Name).IsEqualTo("NCHAR(3)");
        await Assert.That(Oracle.Spell(ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(typeof(int)))).IsNull();
    }

    [Test]
    public async Task Construction_EquivalentFacts_AreTheSameType() {
        await Assert.That(new OracleNumberType(5)).IsEqualTo(new OracleNumberType(5, 0));
        await Assert.That(new OracleCharacterType(OracleCharacterKind.NVarchar2, 5))
            .IsEqualTo(new OracleCharacterType(OracleCharacterKind.NVarchar2, 5, OracleLengthSemantics.Char));
        await Assert.That(new OracleCharacterType(OracleCharacterKind.Varchar2, null, OracleLengthSemantics.Byte))
            .IsEqualTo(new OracleCharacterType(OracleCharacterKind.Varchar2));
        await Assert.That(T("VARCHAR2(5)")).IsNotEqualTo(T("VARCHAR2(5 CHAR)"));
    }

    [Test]
    public async Task Construction_ImpossibleParameter_IsRefused() {
        Func<OracleType>[] outOfRange = [
            static () => new OracleCharacterType(OracleCharacterKind.Varchar2, 0),
            static () => new OracleCharacterType(OracleCharacterKind.Varchar2, 32768),
            static () => new OracleCharacterType((OracleCharacterKind)99),
            static () => new OracleCharacterType(OracleCharacterKind.Varchar2, 1, (OracleLengthSemantics)99),
            static () => new OracleNumberType(0),
            static () => new OracleNumberType(39),
            static () => new OracleNumberType(5, -85),
            static () => new OracleNumberType(5, 128),
            static () => new OracleTimestampType(OracleTimeZone.None, -1),
            static () => new OracleTimestampType(OracleTimeZone.None, 10),
            static () => new OracleTimestampType((OracleTimeZone)99),
            static () => new OracleYearToMonthType(10),
            static () => new OracleYearToMonthType(-1),
            static () => new OracleDayToSecondType(10),
            static () => new OracleDayToSecondType(2, 10),
            static () => new OracleRawType(0),
            static () => new OracleRawType(32768),
            static () => new OracleSimpleType((OracleSimpleKind)99),
            static () => new OracleAnchorType((OracleAnchorKind)99, "emp"),
        ];
        foreach (var create in outOfRange)
            await Assert.That(() => create()).Throws<ArgumentOutOfRangeException>();
        await Assert.That(static () => new OracleNumberType(null, 2)).Throws<ArgumentException>();
        await Assert.That(static () => new OracleCharacterType(OracleCharacterKind.NChar, 5, OracleLengthSemantics.Byte)).Throws<ArgumentException>();
        await Assert.That(static () => new OracleAnchorType(OracleAnchorKind.Type, " ")).Throws<ArgumentException>();
    }

    [Test]
    [Arguments("varchar2", "VARCHAR2")]
    [Arguments("VARCHAR", "VARCHAR2")]
    [Arguments("String", "VARCHAR2")]
    [Arguments("CHARACTER", "CHAR")]
    [Arguments("BINARY_INTEGER", "PLS_INTEGER")]
    [Arguments("INTEGER", "NUMBER(38)")]
    [Arguments("INT", "NUMBER(38)")]
    [Arguments("SMALLINT", "NUMBER(38)")]
    [Arguments("DECIMAL", "NUMBER(38)")]
    [Arguments("DEC", "NUMBER(38)")]
    [Arguments("NUMERIC", "NUMBER(38)")]
    [Arguments("number", "NUMBER")]
    [Arguments("timestamp  with\n\ttime zone", "TIMESTAMP WITH TIME ZONE")]
    [Arguments("TIMESTAMP WITH LOCAL TIME ZONE", "TIMESTAMP WITH LOCAL TIME ZONE")]
    [Arguments("interval  year to month", "INTERVAL YEAR TO MONTH")]
    [Arguments("INTERVAL DAY TO SECOND", "INTERVAL DAY TO SECOND")]
    public async Task Bind_TypeWord_IsItsType(string word, string spelling) =>
        await Assert.That(Oracle.Bind(word)?.Name).IsEqualTo(spelling);

    [Test]
    [Arguments("FLOAT")]
    [Arguments("REAL")]
    [Arguments("NATURAL")]
    [Arguments("LONG RAW")]
    [Arguments("VARCHAR2(10)")]
    [Arguments("")]
    public async Task Bind_WordItDoesNotModel_IsNull(string word) => await Assert.That(Oracle.Bind(word)).IsNull();

    [Test]
    public async Task Source_ListsEveryUnconstrainedType_AndResolveFindsEach() {
        var types = Oracle.Sources.Single().TypesIn(null).ToArray();
        await Assert.That(types.Length).IsEqualTo(23);
        foreach (var type in types) {
            await Assert.That(ReferenceEquals(Oracle.Resolve(type.FullName.ToLowerInvariant()), type)).IsTrue().Because(type.Name);
            await Assert.That(ReferenceEquals(Oracle.Bind(type.Name), type)).IsTrue().Because(type.Name);
            await Assert.That(ReferenceEquals(type.System, Oracle)).IsTrue();
        }
        await Assert.That(Oracle.Sources.Single().TypesIn("SYS")).IsEmpty();
        await Assert.That(Oracle.Resolve("INTEGER")).IsNull().Because("an alias is a word, not a definition");
    }

    [Test]
    public async Task IsSame_ComparesFacts_ExceptAnAnchors() {
        await Assert.That(Oracle.IsSame(T("NUMBER(5,2)"), T("NUMBER(5,2)"))).IsTrue();
        await Assert.That(Oracle.IsSame(T("NUMBER(5,2)"), T("NUMBER(5,1)"))).IsFalse();
        var anchor = T("emp.sal%TYPE");
        await Assert.That(Oracle.IsSame(anchor, anchor)).IsTrue();
        await Assert.That(Oracle.IsSame(anchor, T("emp.sal%TYPE"))).IsFalse();
        await Assert.That(Oracle.IsAssignableWithoutConversion(anchor, T("emp.sal%TYPE"))).IsFalse();
    }

    [Test]
    public async Task ShapeOf_OnlyNumericTypesAndBoolean_HaveOne() {
        var shapes = Oracle.Sources.Single().TypesIn(null)
            .Select(static type => (type.Name, Shape: Oracle.Rule<ITypeShapeRules>()!.ShapeOf(type)))
            .Where(static pair => pair.Shape is not null).ToDictionary(static pair => pair.Name, static pair => pair.Shape!.Value);
        await Assert.That(shapes).IsEquivalentTo(new Dictionary<string, PrimitiveShape> {
            ["NUMBER"] = PrimitiveShape.Decimal,
            ["PLS_INTEGER"] = PrimitiveShape.Decimal,
            ["SIMPLE_INTEGER"] = PrimitiveShape.Decimal,
            ["BINARY_FLOAT"] = PrimitiveShape.Float32,
            ["BINARY_DOUBLE"] = PrimitiveShape.Float64,
            ["BOOLEAN"] = PrimitiveShape.Boolean,
        });
    }

    [Test]
    public async Task Operator_DatePlusNumber_IsNotStated() =>
        await Assert.That(Oracle.Operator(OperatorKind.Add, T("DATE"), T("NUMBER"))).IsNull();
}
