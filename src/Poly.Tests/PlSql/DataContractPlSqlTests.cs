using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Interpretation.Contracts;

using static Poly.Tests.PlSql.PlSqlSchemaFixture;

namespace Poly.Tests.PlSql;

/// <summary>Neutral contract-field facts from PL/SQL <c>%TYPE</c> declarations and Oracle schema columns.</summary>
public class DataContractPlSqlTests {
    private const string Source = "CREATE PROCEDURE p IS BEGIN NULL; END;\n/\n";

    private static ContractFieldFact? Fact(IngestResult result, string identity, ContractFieldRole? role = null) =>
        result.ContractFields.FirstOrDefault(fact => fact.Field.Origin.Identity == identity
            && (role is null || fact.Field.Origin.Role == role));

    private static string[] WriteSchema(params (string Name, string Text)[] files) {
        var root = Directory.CreateTempSubdirectory("poly-contract-schema-").FullName;
        return [.. files.Select(file => {
            var path = Path.Combine(root, file.Name);
            File.WriteAllText(path, file.Text);
            return path;
        })];
    }

    [Test]
    [Arguments("s.sql")]
    [Arguments("s.csv")]
    [Arguments("s.json")]
    public async Task Ingest_SchemaColumns_AreContractFieldsInEveryFormat(string name) {
        var text = name switch { "s.sql" => Ddl, "s.csv" => Csv, _ => Json };
        var result = ReadWith(Source, [(name, text)]);
        var columns = result.ContractFields.Where(static fact => fact.Field.Origin.Role == ContractFieldRole.Column).ToList();
        await Assert.That(columns.Count).IsEqualTo(5);
        await Assert.That(columns.All(static fact => fact.Span is null && fact.Language == "plsql" && fact.Supported)).IsTrue();

        var code = columns.Single(static fact => fact.Field.Name == "CODE");
        await Assert.That(code.Field.Origin.Identity).IsEqualTo(name == "s.sql" ? "CUSTOMERS.CODE" : "HR.CUSTOMERS.CODE");
        await Assert.That(code.Field.Type).IsEqualTo(new ContractScalar("oracle", "VARCHAR2", ContractScalarFamily.Text));
        await Assert.That(code.Field.Bounds).IsEqualTo(new ContractBounds(10, ContractLengthUnit.Byte));
        await Assert.That(code.Field.Nullability).IsEqualTo(ContractNullability.NotNull);
        await Assert.That(code.Field.Origin.Column).IsEqualTo(new ContractColumnRef(name == "s.sql" ? null : "HR", "CUSTOMERS", "CODE"));
        await Assert.That(code.Field.Origin.Container).IsEqualTo(code.Field.Origin.Identity);
        await Assert.That(code.Field.Origin.Member).IsEqualTo(code.Field.Origin.Identity);

        var nick = columns.Single(static fact => fact.Field.Name == "NICK");
        await Assert.That(nick.Field.Type).IsEqualTo(new ContractScalar("oracle", "NVARCHAR2", ContractScalarFamily.Text));
        await Assert.That(nick.Field.Bounds).IsEqualTo(new ContractBounds(20, ContractLengthUnit.Char));
        await Assert.That(nick.Field.Nullability).IsEqualTo(ContractNullability.Nullable);

        var balance = columns.Single(static fact => fact.Field.Name == "BALANCE");
        await Assert.That(balance.Field.Type).IsEqualTo(new ContractScalar("oracle", "NUMBER", ContractScalarFamily.Decimal));
        await Assert.That(balance.Field.Bounds).IsEqualTo(new ContractBounds(Precision: 10, Scale: 2));
        await Assert.That(balance.Field.Nullability).IsEqualTo(ContractNullability.Nullable);

        var created = columns.Single(static fact => fact.Field.Name == "CREATED_ON");
        await Assert.That(created.Field.Type).IsEqualTo(new ContractScalar("oracle", "DATE", ContractScalarFamily.Date));
        await Assert.That(created.Field.Bounds).IsEqualTo(new ContractBounds());
    }

    [Test]
    public async Task Ingest_AllFourPercentTypeForms_HaveIdentitiesBoundsAndAnchors() {
        (string Name, string Text)[] schema = [("s.sql", "CREATE TABLE t (code VARCHAR2(10 CHAR) NOT NULL, amount NUMBER(10,2), made DATE);")];
        var result = ReadWith("""
            CREATE PROCEDURE p (c t.code%TYPE, a IN t.amount%TYPE) IS
              TYPE rec IS RECORD (f t.made%TYPE, g t.amount%TYPE NOT NULL);
              v t.code%TYPE NOT NULL;
              r rec;
            BEGIN
              NULL;
            END;
            /
            CREATE FUNCTION fn(x t.amount%TYPE) RETURN t.code%TYPE IS
            BEGIN
              RETURN 'x';
            END;
            /
            """, schema);

        var parameter = Fact(result, "P.C", ContractFieldRole.Parameter);
        await Assert.That(parameter).IsNotNull();
        await Assert.That(parameter!.Field.Name).IsEqualTo("C");
        await Assert.That(parameter.Field.Type).IsEqualTo(new ContractScalar("oracle", "VARCHAR2", ContractScalarFamily.Text));
        await Assert.That(parameter.Field.Bounds).IsEqualTo(new ContractBounds(10, ContractLengthUnit.Char));
        await Assert.That(parameter.Field.Nullability).IsEqualTo(ContractNullability.Unknown);
        await Assert.That(parameter.Field.Origin.ExplicitNotNull).IsFalse();
        await Assert.That(parameter.Field.Origin.AnchorReference).IsEqualTo("T.CODE");
        await Assert.That(parameter.Field.Origin.Column).IsEqualTo(new ContractColumnRef(null, "T", "CODE"));

        // A parameter takes no size from its declared type for conversions, but its %TYPE endpoint keeps it.
        var amount = Fact(result, "P.A", ContractFieldRole.Parameter);
        await Assert.That(amount).IsNotNull();
        await Assert.That(amount!.Field.Bounds).IsEqualTo(new ContractBounds(Precision: 10, Scale: 2));
        await Assert.That(amount.Field.Origin.Column).IsEqualTo(new ContractColumnRef(null, "T", "AMOUNT"));

        var recordField = Fact(result, "P.REC.F", ContractFieldRole.RecordField);
        await Assert.That(recordField).IsNotNull();
        await Assert.That(recordField!.Field.Type).IsEqualTo(new ContractScalar("oracle", "DATE", ContractScalarFamily.Date));
        await Assert.That(recordField.Field.Nullability).IsEqualTo(ContractNullability.Unknown);
        await Assert.That(recordField.Field.Origin.Container).IsEqualTo("P.REC");
        await Assert.That(recordField.Field.Origin.AnchorReference).IsEqualTo("T.MADE");

        var explicitField = Fact(result, "P.REC.G", ContractFieldRole.RecordField);
        await Assert.That(explicitField).IsNotNull();
        await Assert.That(explicitField!.Field.Nullability).IsEqualTo(ContractNullability.NotNull);
        await Assert.That(explicitField.Field.Origin.ExplicitNotNull).IsTrue();
        await Assert.That(explicitField.Field.Origin.Column).IsEqualTo(new ContractColumnRef(null, "T", "AMOUNT"));

        var variable = Fact(result, "P.V", ContractFieldRole.Variable);
        await Assert.That(variable).IsNotNull();
        await Assert.That(variable!.Field.Nullability).IsEqualTo(ContractNullability.NotNull);
        await Assert.That(variable.Field.Origin.ExplicitNotNull).IsTrue();
        await Assert.That(variable.Field.Bounds).IsEqualTo(new ContractBounds(10, ContractLengthUnit.Char));

        var returnField = Fact(result, "FN.RETURN", ContractFieldRole.Return);
        await Assert.That(returnField).IsNotNull();
        await Assert.That(returnField!.Field.Name).IsEqualTo("RETURN");
        await Assert.That(returnField.Field.Bounds).IsEqualTo(new ContractBounds(10, ContractLengthUnit.Char));
        await Assert.That(returnField.Field.Nullability).IsEqualTo(ContractNullability.Unknown);
        await Assert.That(returnField.Field.Origin.ExplicitNotNull).IsFalse();
        await Assert.That(returnField.Field.Origin.Column).IsEqualTo(new ContractColumnRef(null, "T", "CODE"));

        var fnParameter = Fact(result, "FN.X", ContractFieldRole.Parameter);
        await Assert.That(fnParameter).IsNotNull();
        await Assert.That(fnParameter!.Field.Bounds).IsEqualTo(new ContractBounds(Precision: 10, Scale: 2));
    }

    [Test]
    public async Task Ingest_PackageSpecificationAndBody_KeepPackageRoutineAndLocalIdentities() {
        (string Name, string Text)[] schema = [("s.sql", "CREATE TABLE t (code VARCHAR2(10), amount NUMBER(10,2), made DATE);")];
        var result = ReadWith("""
            CREATE PACKAGE pkg IS
              g t.code%TYPE;
              FUNCTION f(x t.amount%TYPE) RETURN t.code%TYPE;
            END;
            /
            CREATE PACKAGE BODY pkg IS
              b t.made%TYPE;
              FUNCTION f(x t.amount%TYPE) RETURN t.code%TYPE IS
                l t.code%TYPE;
              BEGIN
                RETURN 'x';
              END;
            END;
            /
            """, schema);

        var variables = result.ContractFields.Where(static fact => fact.Field.Origin.Role == ContractFieldRole.Variable).ToList();
        await Assert.That(variables.Select(static fact => fact.Field.Origin.Identity).ToHashSet()).IsEquivalentTo(["PKG.G", "PKG.B", "PKG.F.L"]);
        await Assert.That(variables.Single(static fact => fact.Field.Origin.Identity == "PKG.G").Span!.Line).IsEqualTo(2);
        await Assert.That(variables.Single(static fact => fact.Field.Origin.Identity == "PKG.F.L").Span!.Line).IsEqualTo(9);
        await Assert.That(variables.Single(static fact => fact.Field.Origin.Identity == "PKG.F.L").Field.Origin.Container).IsEqualTo("PKG.F");

        var parameters = result.ContractFields.Where(static fact => fact.Field.Origin.Role == ContractFieldRole.Parameter).ToList();
        await Assert.That(parameters.Count).IsEqualTo(2);
        await Assert.That(parameters.All(static fact => fact.Field.Origin.Identity == "PKG.F.X" && fact.Field.Origin.Container == "PKG.F")).IsTrue();
        await Assert.That(parameters.Select(static fact => fact.Span!.Line).OrderBy(static line => line)).IsEquivalentTo([3, 8]);

        var returns = result.ContractFields.Where(static fact => fact.Field.Origin.Role == ContractFieldRole.Return).ToList();
        await Assert.That(returns.Count).IsEqualTo(2);
        await Assert.That(returns.All(static fact => fact.Field.Origin.Identity == "PKG.F.RETURN" && fact.Field.Name == "RETURN")).IsTrue();
        await Assert.That(returns.Select(static fact => fact.Span!.Line).OrderBy(static line => line)).IsEquivalentTo([3, 8]);
    }

    [Test]
    public async Task Ingest_RowTypeNamedTypeAndPlainDeclaration_AreNotContractFields() {
        (string Name, string Text)[] schema = [("s.sql", "CREATE TABLE customers (code VARCHAR2(10)); CREATE TABLE t (code VARCHAR2(10));")];
        var result = ReadWith("""
            CREATE PROCEDURE p IS
              TYPE rec IS RECORD (a NUMBER);
              r customers%ROWTYPE;
              v rec;
              s VARCHAR2(10);
              x t.code%TYPE;
            BEGIN
              NULL;
            END;
            /
            """, schema);
        var declarations = result.ContractFields.Where(static fact => fact.Field.Origin.Role != ContractFieldRole.Column).ToList();
        await Assert.That(declarations.Count).IsEqualTo(1);
        await Assert.That(declarations[0].Field.Origin.Identity).IsEqualTo("P.X");
        await Assert.That(declarations[0].Field.Origin.AnchorReference).IsEqualTo("T.CODE");
        await Assert.That(declarations[0].Field.Origin.Column).IsEqualTo(new ContractColumnRef(null, "T", "CODE"));
    }

    [Test]
    [Arguments("t.code%TYPE")]
    [Arguments("missing_table.code%TYPE")]
    public async Task Ingest_UnresolvedAnchor_StaysInTheExistingLedgerAndAddsNoDeclarationFact(string anchor) {
        (string Name, string Text)[] schema = [("s.sql", "CREATE TABLE t (code VARCHAR2(10));")];
        var result = ReadWith($"CREATE PROCEDURE p IS a {anchor}; BEGIN NULL; END;\n/\n", schema);
        var declarations = result.ContractFields.Where(static fact => fact.Field.Origin.Role != ContractFieldRole.Column).ToList();
        if (anchor.StartsWith("missing", StringComparison.Ordinal)) {
            await Assert.That(declarations).IsEmpty();
            await Assert.That(result.Coverage.Entries.Count(static entry => entry.Code == "PLSQL0301")).IsEqualTo(1);
        }
        else {
            await Assert.That(declarations.Count).IsEqualTo(1);
            await Assert.That(declarations[0].Field.Origin.Identity).IsEqualTo("P.A");
        }
    }

    [Test]
    public async Task Ingest_UnsupportedPercentTypeAndUnknownColumnType_CarryGapCodes() {
        var result = ReadWith("""
            CREATE PROCEDURE p IS
              TYPE rec IS RECORD (a NUMBER);
              r rec;
              x r%TYPE;
            BEGIN
              NULL;
            END;
            /
            """, [("s.sql", "CREATE TABLE t (known NUMBER, unknown XMLTYPE);")]);

        var unsupported = Fact(result, "P.X", ContractFieldRole.Variable);
        await Assert.That(unsupported).IsNotNull();
        await Assert.That(unsupported!.Supported).IsFalse();
        await Assert.That(unsupported.GapCode).IsEqualTo("unsupported-oracle-type");
        await Assert.That(unsupported.Field.Type).IsEqualTo(new ContractScalar("oracle", "OTHER", ContractScalarFamily.Unknown));

        var unknownColumn = Fact(result, "T.UNKNOWN", ContractFieldRole.Column);
        await Assert.That(unknownColumn).IsNotNull();
        await Assert.That(unknownColumn!.Supported).IsFalse();
        await Assert.That(unknownColumn.GapCode).IsEqualTo("unknown-column-type");
        await Assert.That(unknownColumn.Field.Type).IsEqualTo(new ContractScalar("oracle", "UNKNOWN", ContractScalarFamily.Unknown));
        await Assert.That(unknownColumn.Field.Nullability).IsEqualTo(ContractNullability.Nullable);

        var knownColumn = Fact(result, "T.KNOWN", ContractFieldRole.Column);
        await Assert.That(knownColumn!.Supported).IsTrue();
        await Assert.That(knownColumn.Field.Type).IsEqualTo(new ContractScalar("oracle", "NUMBER", ContractScalarFamily.Decimal));
    }

    [Test]
    public async Task SchemaEndpoints_Read_MatchesFrontEndColumnsAndDefaultsToByte() {
        var directory = Directory.CreateTempSubdirectory("poly-contract-read-").FullName;
        try {
            var ddl = Path.Combine(directory, "s.sql");
            File.WriteAllText(ddl, "CREATE TABLE hr.t (code VARCHAR2(10) NOT NULL, text VARCHAR2(10 CHAR), amount NUMBER(10,2) NOT NULL, payload BLOB);");
            var csv = Path.Combine(directory, "s.csv");
            File.WriteAllText(csv, Csv);
            var json = Path.Combine(directory, "s.json");
            File.WriteAllText(json, Json);

            var byByte = PlSqlSchemaContractEndpoints.Read([ddl], null);
            var byChar = PlSqlSchemaContractEndpoints.Read([ddl], "char");
            await Assert.That(byByte.Count).IsEqualTo(4);
            await Assert.That(byByte.All(static fact => fact.Span is null && fact.Language == "plsql" && fact.Occurrence == 0)).IsTrue();
            var code = byByte.Single(static fact => fact.Field.Name == "CODE");
            await Assert.That(code.Field.Origin.Identity).IsEqualTo("HR.T.CODE");
            await Assert.That(code.Field.Origin.Column).IsEqualTo(new ContractColumnRef("HR", "T", "CODE"));
            await Assert.That(code.Field.Bounds).IsEqualTo(new ContractBounds(10, ContractLengthUnit.Byte));
            await Assert.That(code.Field.Type).IsEqualTo(new ContractScalar("oracle", "VARCHAR2", ContractScalarFamily.Text));
            await Assert.That(code.Field.Nullability).IsEqualTo(ContractNullability.NotNull);
            var text = byByte.Single(static fact => fact.Field.Name == "TEXT");
            await Assert.That(text.Field.Bounds).IsEqualTo(new ContractBounds(10, ContractLengthUnit.Char));
            await Assert.That(byChar.Single(static fact => fact.Field.Name == "CODE").Field.Bounds)
                .IsEqualTo(new ContractBounds(10, ContractLengthUnit.Char));

            var byCsv = PlSqlSchemaContractEndpoints.Read([csv], "byte");
            var byJson = PlSqlSchemaContractEndpoints.Read([json], "byte");
            await Assert.That(byCsv.Select(static fact => (fact.Field.Name, fact.Field.Type, fact.Field.Bounds, fact.Field.Nullability, fact.Supported)))
                .IsEquivalentTo(byJson.Select(static fact => (fact.Field.Name, fact.Field.Type, fact.Field.Bounds, fact.Field.Nullability, fact.Supported)));
            await Assert.That(byCsv.Count).IsEqualTo(5);
            await Assert.That(byJson.Single(static fact => fact.Field.Name == "BALANCE").Field.Bounds)
                .IsEqualTo(new ContractBounds(Precision: 10, Scale: 2));
            await Assert.That(byJson.Single(static fact => fact.Field.Name == "BALANCE").Field.Origin.Identity).IsEqualTo("HR.CUSTOMERS.BALANCE");

            var result = ReadWith("CREATE PROCEDURE p IS v hr.t.code%TYPE; BEGIN NULL; END;\n/\n", [("s.sql", File.ReadAllText(ddl))]);
            await Assert.That(result.ContractFields.Count(static fact => fact.Field.Origin.Role == ContractFieldRole.Column)).IsEqualTo(4);
        }
        finally {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task SchemaEndpoints_Read_RefusesBadInputsLikeSchemaReading() {
        var directory = Directory.CreateTempSubdirectory("poly-contract-bad-").FullName;
        try {
            var good = Path.Combine(directory, "s.sql");
            File.WriteAllText(good, "CREATE TABLE t (c NUMBER);");
            var notSchema = Path.Combine(directory, "s.txt");
            File.WriteAllText(notSchema, "CREATE TABLE t (c NUMBER);");
            var malformed = Path.Combine(directory, "bad.sql");
            File.WriteAllText(malformed, "CREATE TABLE t (c NUMBER);\nCOMMENT ON TABLE t IS 'never closed;\n");
            var badUtf8 = Path.Combine(directory, "utf8.sql");
            File.WriteAllBytes(badUtf8, [0x43, 0x52, 0xFF, 0xFE]);
            var first = Path.Combine(directory, "a.sql");
            File.WriteAllText(first, "CREATE TABLE t (c NUMBER);");
            var second = Path.Combine(directory, "b.sql");
            File.WriteAllText(second, "CREATE TABLE t (c DATE);");

            await Assert.That(() => PlSqlSchemaContractEndpoints.Read([good], "word")).Throws<ArgumentException>();
            var notSchemaError = await Assert.That(() => PlSqlSchemaContractEndpoints.Read([notSchema], null)).Throws<ArgumentException>();
            await Assert.That(notSchemaError!.ParamName).IsEqualTo("request");
            var malformedError = await Assert.That(() => PlSqlSchemaContractEndpoints.Read([malformed], null)).Throws<ArgumentException>();
            await Assert.That(malformedError!.ParamName).IsEqualTo("request");
            var utf8Error = await Assert.That(() => PlSqlSchemaContractEndpoints.Read([badUtf8], null)).Throws<ArgumentException>();
            await Assert.That(utf8Error!.ParamName).IsEqualTo("request");
            var contradiction = await Assert.That(() => PlSqlSchemaContractEndpoints.Read([first, second], null)).Throws<ArgumentException>();
            await Assert.That(contradiction!.ParamName).IsEqualTo("request");
            await Assert.That(() => PlSqlSchemaContractEndpoints.Read([good], null, new CancellationToken(canceled: true)))
                .Throws<OperationCanceledException>();
            await Assert.That(() => PlSqlSchemaContractEndpoints.Read(null!, null)).Throws<ArgumentNullException>();
        }
        finally {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Ingest_SchemaReferencesAndReferences_BothCarrySchemaFiles() {
        using var package = new PlSqlSourcePackage(("a.pkb", "CREATE PROCEDURE p IS v t.code%TYPE; BEGIN NULL; END;\n/\n"));
        var schemaPath = Path.Combine(package.Root, "s.sql");
        File.WriteAllText(schemaPath, "CREATE TABLE t (code VARCHAR2(10));");
        var frontEnd = new PlSqlPackageFrontEnd();
        foreach (var request in new[] {
            new SourcePackageRequest("Demo", package.Root, package.Documents, references: [schemaPath]),
            new SourcePackageRequest("Demo", package.Root, package.Documents, schemaReferences: [schemaPath]),
        }) {
            var result = frontEnd.Ingest(request);
            await Assert.That(Fact(result, "P.V", ContractFieldRole.Variable)!.Field.Origin.Column)
                .IsEqualTo(new ContractColumnRef(null, "T", "CODE"));
        }
    }
}
