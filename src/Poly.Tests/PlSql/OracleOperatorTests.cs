using Poly.Extensions.PlSql;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using static Poly.Tests.PlSql.OracleTypes;

namespace Poly.Tests.PlSql;

/// <summary>What every operator converts, through the type system. Whether an unanswered pair is contested or unsupported is
/// asked of an internal type: no public surface tells them apart until a front end reports it.</summary>
public class OracleOperatorTests {
    private static OracleTypeSystem Oracle => OracleTypeSystem.Shared;

    private static readonly OperatorKind[] Comparisons = [
        OperatorKind.Equal, OperatorKind.NotEqual, OperatorKind.LessThan, OperatorKind.LessThanOrEqual,
        OperatorKind.GreaterThan, OperatorKind.GreaterThanOrEqual,
    ];

    private static string? Spell(ITypeOperator? found) => found is null ? null
        : $"{string.Join(", ", found.Parameters.Select(static parameter => parameter.ParameterTypeDefinition.Name))} -> {found.ResultTypeDefinition.Name}";

    [Test]
    // One family: no operand converts, so each parameter is the operand's own type.
    [Arguments("NUMBER(10,2)", "NUMBER", "NUMBER(10,2)", "NUMBER")]
    [Arguments("PLS_INTEGER", "POSITIVE", "PLS_INTEGER", "POSITIVE")]
    [Arguments("BINARY_FLOAT", "SIMPLE_FLOAT", "BINARY_FLOAT", "SIMPLE_FLOAT")]
    [Arguments("VARCHAR2(10)", "CHAR(3)", "VARCHAR2(10)", "CHAR(3)")]
    [Arguments("NVARCHAR2(10)", "NCHAR(3)", "NVARCHAR2(10)", "NCHAR(3)")]
    [Arguments("DATE", "DATE", "DATE", "DATE")]
    [Arguments("TIMESTAMP(3)", "TIMESTAMP(9)", "TIMESTAMP(3)", "TIMESTAMP(9)")]
    [Arguments("INTERVAL DAY TO SECOND", "INTERVAL DAY(9) TO SECOND", "INTERVAL DAY TO SECOND", "INTERVAL DAY(9) TO SECOND")]
    [Arguments("INTERVAL YEAR TO MONTH", "INTERVAL YEAR(4) TO MONTH", "INTERVAL YEAR TO MONTH", "INTERVAL YEAR(4) TO MONTH")]
    [Arguments("RAW(5)", "RAW(6)", "RAW(5)", "RAW(6)")]
    [Arguments("ROWID", "UROWID", "ROWID", "UROWID")]
    [Arguments("CLOB", "CLOB", "CLOB", "CLOB")]
    [Arguments("BOOLEAN", "BOOLEAN", "BOOLEAN", "BOOLEAN")]
    // The character side converts, column or literal.
    [Arguments("VARCHAR2(10)", "NUMBER", "NUMBER", "NUMBER")]
    [Arguments("CHAR(3)", "NUMBER(10)", "NUMBER", "NUMBER(10)")]
    [Arguments("NVARCHAR2(10)", "BINARY_FLOAT", "BINARY_FLOAT", "BINARY_FLOAT")]
    [Arguments("VARCHAR2(10)", "SIMPLE_DOUBLE", "BINARY_DOUBLE", "SIMPLE_DOUBLE")]
    [Arguments("VARCHAR2(10)", "DATE", "DATE", "DATE")]
    [Arguments("VARCHAR2(10)", "DATE NOT NULL", "DATE", "DATE NOT NULL")]
    [Arguments("CHAR(9)", "TIMESTAMP(3) WITH TIME ZONE", "TIMESTAMP(3) WITH TIME ZONE", "TIMESTAMP(3) WITH TIME ZONE")]
    [Arguments("VARCHAR2(10)", "INTERVAL DAY TO SECOND", "INTERVAL DAY TO SECOND", "INTERVAL DAY TO SECOND")]
    [Arguments("VARCHAR2(18)", "ROWID", "ROWID", "ROWID")]
    [Arguments("VARCHAR2(18)", "UROWID", "UROWID", "UROWID")]
    // The lower precedence converts.
    [Arguments("PLS_INTEGER", "NUMBER(5)", "NUMBER", "NUMBER(5)")]
    [Arguments("NATURALN", "BINARY_FLOAT", "BINARY_FLOAT", "BINARY_FLOAT")]
    [Arguments("NUMBER(5)", "BINARY_FLOAT", "BINARY_FLOAT", "BINARY_FLOAT")]
    [Arguments("BINARY_FLOAT", "BINARY_DOUBLE", "BINARY_DOUBLE", "BINARY_DOUBLE")]
    [Arguments("DATE", "TIMESTAMP", "TIMESTAMP", "TIMESTAMP")]
    [Arguments("DATE", "TIMESTAMP WITH TIME ZONE", "TIMESTAMP WITH TIME ZONE", "TIMESTAMP WITH TIME ZONE")]
    [Arguments("TIMESTAMP(9)", "TIMESTAMP(3) WITH TIME ZONE", "TIMESTAMP(9) WITH TIME ZONE", "TIMESTAMP(3) WITH TIME ZONE")]
    [Arguments("TIMESTAMP", "TIMESTAMP WITH LOCAL TIME ZONE", "TIMESTAMP WITH LOCAL TIME ZONE", "TIMESTAMP WITH LOCAL TIME ZONE")]
    // The database character set converts to the national one.
    [Arguments("VARCHAR2(10)", "NVARCHAR2(5)", "NVARCHAR2", "NVARCHAR2(5)")]
    [Arguments("CHAR(10)", "NCHAR(5)", "NCHAR", "NCHAR(5)")]
    [Arguments("VARCHAR2(10)", "NCHAR(5)", "NVARCHAR2", "NCHAR(5)")]
    public async Task Comparison_DocumentedPair_StatesWhichOperandConverts(string left, string right, string leftBecomes, string rightBecomes) {
        foreach (var kind in Comparisons) {
            await Assert.That(Spell(Oracle.Operator(kind, T(left), T(right)))).IsEqualTo($"{leftBecomes}, {rightBecomes} -> BOOLEAN");
            await Assert.That(Spell(Oracle.Operator(kind, T(right), T(left)))).IsEqualTo($"{rightBecomes}, {leftBecomes} -> BOOLEAN");
        }
    }

    [Test]
    [Arguments(OperatorKind.Add, "NUMBER(5)", "NUMBER(5)", "NUMBER(5), NUMBER(5) -> NUMBER")]
    [Arguments(OperatorKind.Subtract, "CHAR(5)", "CHAR(5)", "NUMBER, NUMBER -> NUMBER")]
    [Arguments(OperatorKind.Add, "CHAR(5)", "NVARCHAR2(5)", "NUMBER, NUMBER -> NUMBER")]
    [Arguments(OperatorKind.Multiply, "NUMBER(5)", "VARCHAR2(5)", "NUMBER(5), NUMBER -> NUMBER")]
    [Arguments(OperatorKind.Divide, "VARCHAR2(5)", "BINARY_DOUBLE", "BINARY_DOUBLE, BINARY_DOUBLE -> BINARY_DOUBLE")]
    [Arguments(OperatorKind.Add, "VARCHAR2(5)", "PLS_INTEGER", "NUMBER, NUMBER -> NUMBER")]
    [Arguments(OperatorKind.Add, "PLS_INTEGER", "NATURAL", "PLS_INTEGER, NATURAL -> PLS_INTEGER")]
    [Arguments(OperatorKind.Subtract, "SIMPLE_INTEGER", "SIMPLE_INTEGER", "SIMPLE_INTEGER, SIMPLE_INTEGER -> SIMPLE_INTEGER")]
    [Arguments(OperatorKind.Multiply, "SIMPLE_INTEGER", "PLS_INTEGER", "SIMPLE_INTEGER, PLS_INTEGER -> PLS_INTEGER")]
    [Arguments(OperatorKind.Add, "SIMPLE_INTEGER", "NATURALN", "SIMPLE_INTEGER, NATURALN -> PLS_INTEGER NOT NULL")]
    [Arguments(OperatorKind.Divide, "PLS_INTEGER", "PLS_INTEGER", "NUMBER, NUMBER -> NUMBER")]
    [Arguments(OperatorKind.Add, "PLS_INTEGER", "NUMBER(5)", "NUMBER, NUMBER(5) -> NUMBER")]
    [Arguments(OperatorKind.Add, "NUMBER(5)", "BINARY_FLOAT", "BINARY_FLOAT, BINARY_FLOAT -> BINARY_FLOAT")]
    [Arguments(OperatorKind.Add, "BINARY_FLOAT", "BINARY_DOUBLE", "BINARY_DOUBLE, BINARY_DOUBLE -> BINARY_DOUBLE")]
    [Arguments(OperatorKind.Add, "NUMBER NOT NULL", "NUMBER(5) NOT NULL", "NUMBER NOT NULL, NUMBER(5) NOT NULL -> NUMBER NOT NULL")]
    [Arguments(OperatorKind.Add, "DATE", "NUMBER", "DATE, NUMBER -> DATE")]
    [Arguments(OperatorKind.Add, "NUMBER(3)", "DATE", "NUMBER(3), DATE -> DATE")]
    [Arguments(OperatorKind.Subtract, "DATE", "PLS_INTEGER", "DATE, PLS_INTEGER -> DATE")]
    [Arguments(OperatorKind.Add, "DATE", "BINARY_DOUBLE", "DATE, NUMBER -> DATE")]
    [Arguments(OperatorKind.Subtract, "DATE", "DATE", "DATE, DATE -> NUMBER")]
    [Arguments(OperatorKind.Add, "TIMESTAMP", "NUMBER", "DATE, NUMBER -> DATE")]
    [Arguments(OperatorKind.Subtract, "TIMESTAMP WITH TIME ZONE", "BINARY_FLOAT", "DATE, NUMBER -> DATE")]
    [Arguments(OperatorKind.Add, "NUMBER", "TIMESTAMP", "NUMBER, DATE -> DATE")]
    [Arguments(OperatorKind.Subtract, "TIMESTAMP(3)", "TIMESTAMP", "TIMESTAMP(3), TIMESTAMP -> INTERVAL DAY(9) TO SECOND")]
    [Arguments(OperatorKind.Add, "DATE", "INTERVAL DAY TO SECOND", "DATE, INTERVAL DAY TO SECOND -> DATE")]
    [Arguments(OperatorKind.Add, "INTERVAL YEAR TO MONTH", "DATE", "INTERVAL YEAR TO MONTH, DATE -> DATE")]
    [Arguments(OperatorKind.Subtract, "DATE", "INTERVAL YEAR TO MONTH", "DATE, INTERVAL YEAR TO MONTH -> DATE")]
    [Arguments(OperatorKind.Add, "TIMESTAMP(3)", "INTERVAL DAY TO SECOND", "TIMESTAMP(3), INTERVAL DAY TO SECOND -> TIMESTAMP")]
    [Arguments(OperatorKind.Subtract, "TIMESTAMP(3) WITH TIME ZONE", "INTERVAL YEAR TO MONTH", "TIMESTAMP(3) WITH TIME ZONE, INTERVAL YEAR TO MONTH -> TIMESTAMP(3) WITH TIME ZONE")]
    [Arguments(OperatorKind.Add, "INTERVAL DAY TO SECOND", "INTERVAL DAY(3) TO SECOND(3)", "INTERVAL DAY TO SECOND, INTERVAL DAY(3) TO SECOND(3) -> INTERVAL DAY(9) TO SECOND")]
    [Arguments(OperatorKind.Subtract, "INTERVAL YEAR TO MONTH", "INTERVAL YEAR TO MONTH", "INTERVAL YEAR TO MONTH, INTERVAL YEAR TO MONTH -> INTERVAL YEAR(9) TO MONTH")]
    [Arguments(OperatorKind.Multiply, "INTERVAL DAY TO SECOND", "NUMBER", "INTERVAL DAY TO SECOND, NUMBER -> INTERVAL DAY(9) TO SECOND(9)")]
    [Arguments(OperatorKind.Multiply, "BINARY_FLOAT", "INTERVAL YEAR TO MONTH", "NUMBER, INTERVAL YEAR TO MONTH -> INTERVAL YEAR(9) TO MONTH")]
    [Arguments(OperatorKind.Divide, "INTERVAL YEAR TO MONTH", "PLS_INTEGER", "INTERVAL YEAR TO MONTH, PLS_INTEGER -> INTERVAL YEAR(9) TO MONTH")]
    [Arguments(OperatorKind.And, "BOOLEAN", "BOOLEAN", "BOOLEAN, BOOLEAN -> BOOLEAN")]
    [Arguments(OperatorKind.Or, "BOOLEAN", "BOOLEAN", "BOOLEAN, BOOLEAN -> BOOLEAN")]
    [Arguments(OperatorKind.Not, "BOOLEAN", null, "BOOLEAN -> BOOLEAN")]
    [Arguments(OperatorKind.UnaryMinus, "VARCHAR2(5)", null, "NUMBER -> NUMBER")]
    [Arguments(OperatorKind.UnaryMinus, "NUMBER(5,2)", null, "NUMBER(5,2) -> NUMBER(5,2)")]
    [Arguments(OperatorKind.UnaryMinus, "POSITIVE", null, "POSITIVE -> PLS_INTEGER")]
    [Arguments(OperatorKind.UnaryMinus, "SIMPLE_INTEGER", null, "SIMPLE_INTEGER -> SIMPLE_INTEGER")]
    [Arguments(OperatorKind.UnaryPlus, "BINARY_FLOAT", null, "BINARY_FLOAT -> BINARY_FLOAT")]
    public async Task Operator_DocumentedOperands_HasParametersAndResult(OperatorKind kind, string left, string? right, string signature) =>
        await Assert.That(Spell(Oracle.Operator(kind, T(left), right is null ? null : T(right)))).IsEqualTo(signature);

    [Test]
    [Arguments(OperatorKind.Equal, "RAW(5)", "VARCHAR2(10)")]
    [Arguments(OperatorKind.Equal, "VARCHAR2(10)", "PLS_INTEGER")]
    [Arguments(OperatorKind.LessThan, "NCHAR(10)", "NATURALN")]
    [Arguments(OperatorKind.Equal, "TIMESTAMP WITH TIME ZONE", "TIMESTAMP WITH LOCAL TIME ZONE")]
    [Arguments(OperatorKind.Add, "DATE", "VARCHAR2(10)")]
    [Arguments(OperatorKind.Subtract, "DATE", "CHAR(10)")]
    [Arguments(OperatorKind.Add, "TIMESTAMP", "VARCHAR2(10)")]
    [Arguments(OperatorKind.Subtract, "INTERVAL DAY TO SECOND", "VARCHAR2(10)")]
    [Arguments(OperatorKind.Multiply, "INTERVAL YEAR TO MONTH", "VARCHAR2(10)")]
    [Arguments(OperatorKind.Subtract, "DATE", "TIMESTAMP")]
    [Arguments(OperatorKind.Subtract, "TIMESTAMP", "TIMESTAMP WITH TIME ZONE")]
    public async Task Operator_ContestedOperands_IsNullAndToldApart(OperatorKind kind, string first, string second) {
        foreach (var (left, right) in new[] { (first, second), (second, first) }) {
            await Assert.That(Oracle.Operator(kind, T(left), T(right))).IsNull().Because($"{left} {kind} {right}");
            await Assert.That(OracleOperators.Find(kind, T(left), T(right))).IsTypeOf<OracleDisputed<ITypeOperator>>();
        }
    }

    [Test]
    [Arguments(OperatorKind.Equal, "NUMBER", "DATE")]
    [Arguments(OperatorKind.Equal, "NUMBER", "INTERVAL DAY TO SECOND")]
    [Arguments(OperatorKind.Equal, "INTERVAL YEAR TO MONTH", "INTERVAL DAY TO SECOND")]
    [Arguments(OperatorKind.Equal, "BOOLEAN", "NUMBER")]
    [Arguments(OperatorKind.Equal, "BOOLEAN", "VARCHAR2")]
    [Arguments(OperatorKind.Equal, "CLOB", "VARCHAR2")]
    [Arguments(OperatorKind.Equal, "BLOB", "BLOB")]
    [Arguments(OperatorKind.Equal, "LONG", "LONG")]
    [Arguments(OperatorKind.Equal, "RAW", "NUMBER")]
    [Arguments(OperatorKind.Equal, "NUMBER", null)]
    [Arguments(OperatorKind.Add, "DATE", "DATE")]
    [Arguments(OperatorKind.Subtract, "NUMBER", "DATE")]
    [Arguments(OperatorKind.Subtract, "INTERVAL DAY TO SECOND", "DATE")]
    [Arguments(OperatorKind.Multiply, "DATE", "NUMBER")]
    [Arguments(OperatorKind.Divide, "NUMBER", "INTERVAL DAY TO SECOND")]
    [Arguments(OperatorKind.Divide, "VARCHAR2", "INTERVAL DAY TO SECOND")]
    [Arguments(OperatorKind.Multiply, "DATE", "VARCHAR2")]
    [Arguments(OperatorKind.Add, "INTERVAL DAY TO SECOND", "INTERVAL YEAR TO MONTH")]
    [Arguments(OperatorKind.Add, "INTERVAL DAY TO SECOND", "NUMBER")]
    [Arguments(OperatorKind.Add, "BOOLEAN", "NUMBER")]
    [Arguments(OperatorKind.Add, "RAW", "NUMBER")]
    [Arguments(OperatorKind.And, "BOOLEAN", "NUMBER")]
    [Arguments(OperatorKind.And, "BOOLEAN", null)]
    [Arguments(OperatorKind.Not, "VARCHAR2", null)]
    [Arguments(OperatorKind.UnaryMinus, "DATE", null)]
    [Arguments(OperatorKind.UnaryMinus, "INTERVAL DAY TO SECOND", null)]
    [Arguments(OperatorKind.UnaryMinus, "NUMBER", "NUMBER")]
    [Arguments(OperatorKind.Modulo, "NUMBER", "NUMBER")]
    [Arguments(OperatorKind.BitwiseAnd, "PLS_INTEGER", "PLS_INTEGER")]
    public async Task Operator_UnsupportedOperands_IsNullAndNotContested(OperatorKind kind, string left, string? right) {
        var second = right is null ? null : T(right);
        await Assert.That(Oracle.Operator(kind, T(left), second)).IsNull();
        await Assert.That(OracleOperators.Find(kind, T(left), second)).IsTypeOf<OracleUnstated<ITypeOperator>>();
    }

    [Test]
    public async Task Operator_UnresolvedAnchorOrForeignType_IsNotDecided() {
        await Assert.That(OracleOperators.Find(OperatorKind.Equal, T("emp.sal%TYPE"), T("NUMBER"))).IsTypeOf<OracleUndecided<ITypeOperator>>();
        await Assert.That(OracleOperators.Find(OperatorKind.Add, T("NUMBER"), T("emp.sal%TYPE"))).IsTypeOf<OracleUndecided<ITypeOperator>>();
        ITypeDefinition foreign = ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(typeof(int));
        await Assert.That(Oracle.Operator(OperatorKind.Equal, foreign, T("NUMBER"))).IsNull();
        await Assert.That(Oracle.Operator(OperatorKind.Equal, T("NUMBER"), foreign)).IsNull();
    }

    // Whatever an operator states, the shared recorder can classify: a parameter an operand does not convert to would lose it.
    [Test]
    public async Task Operator_EveryPairOfTypes_StatesOnlyConversionsThatExist() {
        OracleType[] types = [.. Oracle.Sources.Single().TypesIn(null).Cast<OracleType>()];
        foreach (var kind in Enum.GetValues<OperatorKind>()) {
            foreach (var left in types) {
                foreach (var right in types) {
                    if (Oracle.Operator(kind, left, right) is not { } found)
                        continue;
                    foreach (var (operand, parameter) in new[] { left, right }.Zip(found.Parameters)) {
                        var target = parameter.ParameterTypeDefinition;
                        await Assert.That(Oracle.IsAssignableWithoutConversion(target, operand) || Oracle.Conversion(operand, target) is not null)
                            .IsTrue().Because($"{left} {kind} {right}: {operand} -> {target.Name}");
                    }
                }
            }
        }
    }
}
