using Poly.Extensions.Ingestion;
using Poly.Interpretation.Contracts;

using AnalysisFinding = Poly.Extensions.Ingestion.AnalysisFinding;

using static Poly.Tests.Ingestion.DataContractFixtures;

namespace Poly.Tests.Ingestion;

public class DataContractModelTests {
    private static readonly SourceSpan Span = new("src/A.cs", 3, 5, 3, 20);

    private static ContractField SampleField() => new(
        "Amount",
        new ContractScalar("oracle", "NUMBER", ContractScalarFamily.Decimal),
        new ContractBounds(12, ContractLengthUnit.Char, 10, 2),
        ContractNullability.Nullable,
        new ContractFieldOrigin(
            ContractFieldRole.Column, "ODPT.T.AMOUNT", "ODPT.T.AMOUNT", "ODPT.T.AMOUNT",
            new ContractColumnRef("ODPT", "T", "AMOUNT"), "ODPT.T.AMOUNT", true));

    private static ContractFieldFact Fact(
        string language = "plsql",
        SourceSpan? span = null,
        ContractField? field = null,
        bool supported = true,
        string? gapCode = null,
        int occurrence = 0) =>
        new(language, span ?? Span, field ?? SampleField(), supported, gapCode, occurrence);

    [Test]
    public async Task ContractFieldFactId_IsPinned() {
        await Assert.That(Fact().Id).IsEqualTo("04434c14ca2cb465af8d1ea3bc0df0894a99a2b6c388944454eb32ca589257cf");
    }

    [Test]
    public async Task ContractFieldFactId_ChangesWithEveryContentPart() {
        var baseField = SampleField();
        var baseFact = Fact(field: baseField);
        ContractField V(
            string name = "Amount", ContractScalar? type = null, ContractBounds? bounds = null,
            ContractNullability nullability = ContractNullability.Nullable,
            ContractFieldRole role = ContractFieldRole.Column, string identity = "ODPT.T.AMOUNT",
            string? container = "ODPT.T.AMOUNT", string? member = "ODPT.T.AMOUNT",
            bool withColumn = true, ContractColumnRef? column = null,
            bool withAnchor = true, string? anchor = null, bool explicitNotNull = true) =>
            new(name, type ?? baseField.Type, bounds ?? baseField.Bounds, nullability,
                new ContractFieldOrigin(
                    role, identity, container, member,
                    withColumn ? column ?? new ContractColumnRef("ODPT", "T", "AMOUNT") : null,
                    withAnchor ? anchor ?? "ODPT.T.AMOUNT" : null, explicitNotNull));
        ContractFieldFact[] changed = [
            Fact(language: "csharp"),
            Fact(span: new SourceSpan("src/B.cs", 3, 5, 3, 20)),
            Fact(span: new SourceSpan("src/A.cs", 4, 5, 4, 20)),
            Fact(field: V(name: "Other")),
            Fact(field: V(type: new ContractScalar("oracle", "NUMBER", ContractScalarFamily.Integer))),
            Fact(field: V(type: new ContractScalar("oracle", "INTEGER", ContractScalarFamily.Decimal))),
            Fact(field: V(type: new ContractScalar("plsql", "NUMBER", ContractScalarFamily.Decimal))),
            Fact(field: V(bounds: new ContractBounds(13, ContractLengthUnit.Char, 10, 2))),
            Fact(field: V(bounds: new ContractBounds(12, ContractLengthUnit.Byte, 10, 2))),
            Fact(field: V(bounds: new ContractBounds(12, ContractLengthUnit.Char, 11, 2))),
            Fact(field: V(bounds: new ContractBounds(12, ContractLengthUnit.Char, 10, 3))),
            Fact(field: V(nullability: ContractNullability.NotNull)),
            Fact(field: V(role: ContractFieldRole.Variable)),
            Fact(field: V(identity: "ODPT.T.OTHER")),
            Fact(field: V(container: "ODPT.T")),
            Fact(field: V(member: "ODPT.T.M")),
            Fact(field: V(column: new ContractColumnRef("ODPT", "T", "OTHER"))),
            Fact(field: V(column: new ContractColumnRef(null, "T", "AMOUNT"))),
            Fact(field: V(withColumn: false)),
            Fact(field: V(anchor: "ODPT.T.OTHER")),
            Fact(field: V(withAnchor: false)),
            Fact(field: V(explicitNotNull: false)),
            Fact(supported: false),
            Fact(gapCode: "unsupported-type"),
            Fact(occurrence: 1),
        ];
        await Assert.That(changed.All(fact => fact.Id != baseFact.Id)).IsTrue();
        await Assert.That(changed.Select(static fact => fact.Id).Distinct().Count()).IsEqualTo(changed.Length);
        await Assert.That(Fact().Id).IsEqualTo(baseFact.Id);
    }

    [Test]
    public async Task ContractFieldFact_SpanMayBeNullOnlyForColumn_AndValidationRefusesBadValues() {
        var column = Column("ODPT", "T", "ID", Oracle("NUMBER", ContractScalarFamily.Decimal));
        var columnFact = new ContractFieldFact("plsql", null, column);
        await Assert.That(columnFact.Span).IsNull();
        var columnWithSpan = new ContractFieldFact("plsql", Span, column);
        await Assert.That(columnWithSpan.Span).IsEqualTo(Span);

        await Assert.That(() => new ContractFieldFact("plsql", null, Property("Ns.Type.P", CSharp("Int32", ContractScalarFamily.Integer))))
            .Throws<ArgumentException>();
        await Assert.That(() => new ContractFieldFact(" ", Span, column)).Throws<ArgumentException>();
        await Assert.That(() => new ContractFieldFact("plsql", Span, null!)).Throws<ArgumentNullException>();
        await Assert.That(() => new ContractFieldFact("plsql", Span, column, GapCode: " ")).Throws<ArgumentException>();
        await Assert.That(() => new ContractFieldFact("plsql", Span, column, Occurrence: -1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task SourcePackageRequest_SchemaReferences_AreValidatedDedupedAndOrdered() {
        var request = new SourcePackageRequest(
            "Demo", "/work", ["b.cs", "a.cs"], schemaReferences: ["b.sql", "a.sql", "b.sql", "a.sql"]);
        await Assert.That(request.SchemaReferences.SequenceEqual(["a.sql", "b.sql"])).IsTrue();
        await Assert.That(request.References).IsEmpty();
        var none = new SourcePackageRequest("Demo", "/work", ["a.cs"]);
        await Assert.That(none.SchemaReferences).IsEmpty();
        await Assert.That(() => new SourcePackageRequest(
            "Demo", "/work", ["a.cs"], schemaReferences: ["a.sql", " "])).Throws<ArgumentException>();
    }

    [Test]
    public async Task DataContractMap_Parse_PreservesCSharpAndNormalizesTargets() {
        var json = """
            {
              "version": 1,
              "contracts": [
                {
                  "csharp": "Ns.Type.Prop",
                  "column": "odpt.table_big.id",
                  "plsql": ["pkg.run", "Pkg.Proc.Return"]
                },
                {
                  "csharp": "Ns.Type.Other",
                  "plsql": ["pkg.other"]
                },
                {
                  "csharp": "Ns.Type.Special",
                  "column": "OWNER.T#A.C$L"
                }
              ]
            }
            """;
        var map = DataContractMap.Parse(json);
        await Assert.That(map.Edges.Count).IsEqualTo(3);
        await Assert.That(map.Edges[0].CSharp).IsEqualTo("Ns.Type.Prop");
        await Assert.That(map.Edges[0].Column).IsEqualTo("ODPT.TABLE_BIG.ID");
        await Assert.That(map.Edges[0].PlSql.SequenceEqual(["PKG.RUN", "PKG.PROC.RETURN"])).IsTrue();
        await Assert.That(map.Edges[1].Column).IsNull();
        await Assert.That(map.Edges[1].PlSql.SequenceEqual(["PKG.OTHER"])).IsTrue();
        await Assert.That(map.Edges[2].Column).IsEqualTo("OWNER.T#A.C$L");

        var maps = map.ToFieldMaps();
        await Assert.That(maps.Count).IsEqualTo(5);
        await Assert.That(maps[0]).IsEqualTo(new ContractFieldMap("ODPT.TABLE_BIG.ID", "Ns.Type.Prop"));
        await Assert.That(maps[1]).IsEqualTo(new ContractFieldMap("PKG.RUN", "Ns.Type.Prop"));
        await Assert.That(maps[2]).IsEqualTo(new ContractFieldMap("PKG.PROC.RETURN", "Ns.Type.Prop"));
        await Assert.That(maps[3]).IsEqualTo(new ContractFieldMap("PKG.OTHER", "Ns.Type.Other"));
        await Assert.That(maps[4]).IsEqualTo(new ContractFieldMap("OWNER.T#A.C$L", "Ns.Type.Special"));

        await Assert.That(map.IsColumnTarget("ODPT.TABLE_BIG.ID")).IsTrue();
        await Assert.That(map.IsColumnTarget("Ns.Type.Prop")).IsFalse();
        await Assert.That(map.IsColumnTarget("PKG.RUN")).IsFalse();
    }

    [Test]
    public async Task DataContractMapEdge_CopiesPlSqlListAndValidates() {
        var targets = new List<string> { "pkg.run" };
        var edge = new DataContractMapEdge("Ns.Type.Prop", null, targets);
        targets.Add("pkg.other");
        await Assert.That(edge.PlSql.SequenceEqual(["pkg.run"])).IsTrue();
        await Assert.That(() => new DataContractMapEdge(" ", null, [])).Throws<ArgumentException>();
        await Assert.That(() => new DataContractMapEdge("A.B", " ", [])).Throws<ArgumentException>();
        await Assert.That(() => new DataContractMapEdge("A.B", null, null!)).Throws<ArgumentNullException>();
        await Assert.That(() => new DataContractMapEdge("A.B", null, [" "])).Throws<ArgumentException>();
    }

    [Test]
    public async Task DataContractMap_Parse_RefusesMalformedOrContradictoryMaps() {
        string[] invalid = [
            "not json",
            "[]",
            """{"version":1}""",
            """{"contracts":[]}""",
            """{"version":2,"contracts":[]}""",
            """{"version":"1","contracts":[]}""",
            """{"version":1,"edges":[]}""",
            """{"version":1,"version":1,"contracts":[]}""",
            """{"version":1,"contracts":{}}""",
            """{"version":1,"contracts":[1]}""",
            """{"version":1,"contracts":[{"column":"A.B"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","column":"A.B","extra":1}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","csharp":"A.B","column":"A.B"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","column":"A"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","column":"A.B.C.D"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","column":"A..B"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","column":" A.B"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","column":"A.B "}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","column":"1A.B"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","column":1}]}""",
            """{"version":1,"contracts":[{"csharp":"A","column":"A.B"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.$B","column":"A.B"}]}""",
            """{"version":1,"contracts":[{"csharp":"Box<T>.Count","column":"A.B"}]}""",
            """{"version":1,"contracts":[{"csharp":"Outer<T>.Inner.Name","column":"A.B"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","plsql":[]}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","plsql":"PKG.V"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","plsql":[1]}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","plsql":["PKG..V"]}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","plsql":[" PKG.V"]}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","column":"A.B","plsql":["A.B"]}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","plsql":["PKG.V","pkg.v"]}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","column":"A.B"},{"csharp":"A.B","column":"C.D"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","column":"A.B"},{"csharp":"A.B","column":"A.B"}]}""",
            """{"version":1,"contracts":[{"csharp":1,"column":"A.B"}]}""",
            """{"version":1,"contracts":[{"csharp":"A.B","plsql":["PKG.V"],"column":null}]}""",
        ];
        foreach (var json in invalid)
            await Assert.That(() => DataContractMap.Parse(json)).Throws<DataContractMapException>()
                .Because(json);

        var tooLarge = new string('x', 1024 * 1024 + 1);
        await Assert.That(() => DataContractMap.Parse(tooLarge)).Throws<DataContractMapException>();
        await Assert.That(() => DataContractMap.Parse(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task CSharpOracleTypeCompatibility_TableRelationsAndUnknowns() {
        var compatibility = CSharpOracleTypeCompatibility.Instance;
        await Assert.That(CSharpOracleTypeCompatibility.Instance).IsSameReferenceAs(compatibility);

        async Task Expect(
            string csharp, ContractScalarFamily csharpFamily, string oracle, ContractScalarFamily oracleFamily,
            ContractTypeVerdict expected) {
            var actual = compatibility.Compare(CSharp(csharp, csharpFamily), Oracle(oracle, oracleFamily));
            await Assert.That(actual).IsEqualTo(expected).Because($"{csharp} vs {oracle}");
        }

        foreach (var csharp in new[] { "String", "Char" }) {
            foreach (var oracle in new[] { "VARCHAR2", "CHAR", "NVARCHAR2", "NCHAR", "CLOB", "NCLOB", "LONG" })
                await Expect(csharp, ContractScalarFamily.Text, oracle, ContractScalarFamily.Text, ContractTypeVerdict.Same);
            await Expect(csharp, ContractScalarFamily.Text, "NUMBER", ContractScalarFamily.Decimal,
                ContractTypeVerdict.CrossFamily);
        }

        foreach (var oracle in new[] { "RAW", "BLOB" })
            await Expect("Byte[]", ContractScalarFamily.Binary, oracle, ContractScalarFamily.Binary, ContractTypeVerdict.Same);
        await Expect("Byte[]", ContractScalarFamily.Binary, "VARCHAR2", ContractScalarFamily.Text,
            ContractTypeVerdict.CrossFamily);

        await Expect("Boolean", ContractScalarFamily.Boolean, "BOOLEAN", ContractScalarFamily.Boolean,
            ContractTypeVerdict.Same);
        await Expect("Boolean", ContractScalarFamily.Boolean, "NUMBER", ContractScalarFamily.Decimal,
            ContractTypeVerdict.CrossFamily);

        foreach (var csharp in new[] { "SByte", "Byte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64" }) {
            foreach (var oracle in new[] { "NUMBER", "PLS_INTEGER", "SIMPLE_INTEGER", "INTEGER_RANGE" })
                await Expect(csharp, ContractScalarFamily.Integer, oracle, ContractScalarFamily.Integer,
                    ContractTypeVerdict.Same);
            foreach (var oracle in new[] { "BINARY_FLOAT", "BINARY_DOUBLE" })
                await Expect(csharp, ContractScalarFamily.Integer, oracle, ContractScalarFamily.Float,
                    ContractTypeVerdict.Lossy);
            await Expect(csharp, ContractScalarFamily.Integer, "VARCHAR2", ContractScalarFamily.Text,
                ContractTypeVerdict.CrossFamily);
        }

        await Expect("Decimal", ContractScalarFamily.Decimal, "NUMBER", ContractScalarFamily.Decimal,
            ContractTypeVerdict.Same);
        foreach (var oracle in new[] { "BINARY_FLOAT", "BINARY_DOUBLE" })
            await Expect("Decimal", ContractScalarFamily.Decimal, oracle, ContractScalarFamily.Float,
                ContractTypeVerdict.Lossy);
        foreach (var oracle in new[] { "PLS_INTEGER", "SIMPLE_INTEGER", "INTEGER_RANGE" })
            await Expect("Decimal", ContractScalarFamily.Decimal, oracle, ContractScalarFamily.Integer,
                ContractTypeVerdict.Lossy);
        await Expect("Decimal", ContractScalarFamily.Decimal, "VARCHAR2", ContractScalarFamily.Text,
            ContractTypeVerdict.CrossFamily);

        await Expect("Single", ContractScalarFamily.Float, "BINARY_FLOAT", ContractScalarFamily.Float,
            ContractTypeVerdict.Same);
        await Expect("Single", ContractScalarFamily.Float, "BINARY_DOUBLE", ContractScalarFamily.Float,
            ContractTypeVerdict.Widening);
        foreach (var oracle in new[] { "NUMBER", "PLS_INTEGER", "SIMPLE_INTEGER", "INTEGER_RANGE" })
            await Expect("Single", ContractScalarFamily.Float, oracle,
                oracle == "NUMBER" ? ContractScalarFamily.Decimal : ContractScalarFamily.Integer,
                ContractTypeVerdict.Lossy);
        await Expect("Single", ContractScalarFamily.Float, "VARCHAR2", ContractScalarFamily.Text,
            ContractTypeVerdict.CrossFamily);

        await Expect("Double", ContractScalarFamily.Float, "BINARY_DOUBLE", ContractScalarFamily.Float,
            ContractTypeVerdict.Same);
        await Expect("Double", ContractScalarFamily.Float, "BINARY_FLOAT", ContractScalarFamily.Float,
            ContractTypeVerdict.Narrowing);
        foreach (var oracle in new[] { "NUMBER", "PLS_INTEGER", "SIMPLE_INTEGER", "INTEGER_RANGE" })
            await Expect("Double", ContractScalarFamily.Float, oracle,
                oracle == "NUMBER" ? ContractScalarFamily.Decimal : ContractScalarFamily.Integer,
                ContractTypeVerdict.Lossy);
        await Expect("Double", ContractScalarFamily.Float, "VARCHAR2", ContractScalarFamily.Text,
            ContractTypeVerdict.CrossFamily);

        foreach (var oracle in new[] { "DATE", "TIMESTAMP" })
            await Expect("DateTime", ContractScalarFamily.Timestamp, oracle,
                oracle == "DATE" ? ContractScalarFamily.Date : ContractScalarFamily.Timestamp,
                ContractTypeVerdict.Same);
        foreach (var oracle in new[] { "TIMESTAMP WITH TIME ZONE", "TIMESTAMP WITH LOCAL TIME ZONE", "NUMBER" })
            await Expect("DateTime", ContractScalarFamily.Timestamp, oracle, ContractScalarFamily.Other,
                ContractTypeVerdict.CrossFamily);

        foreach (var oracle in new[] { "TIMESTAMP WITH TIME ZONE", "TIMESTAMP WITH LOCAL TIME ZONE" })
            await Expect("DateTimeOffset", ContractScalarFamily.TimestampWithTimeZone, oracle,
                ContractScalarFamily.TimestampWithTimeZone, ContractTypeVerdict.Same);
        foreach (var oracle in new[] { "DATE", "TIMESTAMP" })
            await Expect("DateTimeOffset", ContractScalarFamily.TimestampWithTimeZone, oracle,
                ContractScalarFamily.Timestamp, ContractTypeVerdict.Lossy);
        await Expect("DateTimeOffset", ContractScalarFamily.TimestampWithTimeZone, "VARCHAR2",
            ContractScalarFamily.Text, ContractTypeVerdict.CrossFamily);

        await Expect("TimeSpan", ContractScalarFamily.Interval, "INTERVAL DAY TO SECOND",
            ContractScalarFamily.Interval, ContractTypeVerdict.Same);
        await Expect("TimeSpan", ContractScalarFamily.Interval, "INTERVAL YEAR TO MONTH",
            ContractScalarFamily.Interval, ContractTypeVerdict.CrossFamily);
        await Expect("TimeSpan", ContractScalarFamily.Interval, "VARCHAR2", ContractScalarFamily.Text,
            ContractTypeVerdict.CrossFamily);

        foreach (var oracle in new[] { "RAW", "BLOB" })
            await Expect("Guid", ContractScalarFamily.Guid, oracle, ContractScalarFamily.Binary,
                ContractTypeVerdict.Same);
        foreach (var oracle in new[] { "VARCHAR2", "CLOB", "NUMBER" })
            await Expect("Guid", ContractScalarFamily.Guid, oracle, ContractScalarFamily.Text,
                ContractTypeVerdict.CrossFamily);

        await Expect("DateTime", ContractScalarFamily.Timestamp, "NUMBER", ContractScalarFamily.Decimal,
            ContractTypeVerdict.CrossFamily);
        await Expect("Boolean", ContractScalarFamily.Boolean, "BINARY_FLOAT", ContractScalarFamily.Float,
            ContractTypeVerdict.CrossFamily);

        // Unknown systems, unparsed names and unclassified scalars never guess.
        await Assert.That(compatibility.Compare(
                new ContractScalar("poly", "Int32", ContractScalarFamily.Integer),
                Oracle("NUMBER", ContractScalarFamily.Decimal))).IsEqualTo(ContractTypeVerdict.Unknown);
        await Assert.That(compatibility.Compare(
                CSharp("Int32", ContractScalarFamily.Integer),
                new ContractScalar("poly", "NUMBER", ContractScalarFamily.Decimal))).IsEqualTo(ContractTypeVerdict.Unknown);
        await Assert.That(compatibility.Compare(
                CSharp("int32", ContractScalarFamily.Integer),
                Oracle("NUMBER", ContractScalarFamily.Decimal))).IsEqualTo(ContractTypeVerdict.Unknown);
        await Assert.That(compatibility.Compare(
                CSharp("Int32", ContractScalarFamily.Integer),
                Oracle("number", ContractScalarFamily.Decimal))).IsEqualTo(ContractTypeVerdict.Unknown);
        foreach (var csharp in new[] { "Object", "Other", "Unknown" })
            await Assert.That(compatibility.Compare(
                    CSharp(csharp, ContractScalarFamily.Other),
                    Oracle("NUMBER", ContractScalarFamily.Decimal))).IsEqualTo(ContractTypeVerdict.Unknown)
                .Because(csharp);
        foreach (var oracle in new[] { "OTHER", "UNKNOWN" })
            await Assert.That(compatibility.Compare(
                    CSharp("Int32", ContractScalarFamily.Integer),
                    Oracle(oracle, ContractScalarFamily.Unknown))).IsEqualTo(ContractTypeVerdict.Unknown)
                .Because(oracle);
    }

    [Test]
    public async Task CSharpOracleTypeCompatibility_IntegralAgainstOracleNumber_UsesDeclaredScaleOnly() {
        var compatibility = CSharpOracleTypeCompatibility.Instance;
        var number = Oracle("NUMBER", ContractScalarFamily.Decimal);
        foreach (var name in new[] { "SByte", "Byte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64" }) {
            var integral = CSharp(name, ContractScalarFamily.Integer);
            await Assert.That(compatibility.Compare(
                    integral, number, new ContractBounds(), new ContractBounds(Precision: 10, Scale: 2)))
                .IsEqualTo(ContractTypeVerdict.Lossy).Because($"{name} vs NUMBER(10,2)");
            await Assert.That(compatibility.Compare(
                    integral, number, new ContractBounds(), new ContractBounds(Precision: 10, Scale: 0)))
                .IsEqualTo(ContractTypeVerdict.Same).Because($"{name} vs NUMBER(10,0)");
            await Assert.That(compatibility.Compare(
                    integral, number, new ContractBounds(), new ContractBounds(Precision: 10)))
                .IsEqualTo(ContractTypeVerdict.Same).Because($"{name} vs NUMBER(10) with undeclared scale");
            await Assert.That(compatibility.Compare(integral, number, new ContractBounds(), new ContractBounds()))
                .IsEqualTo(ContractTypeVerdict.Same).Because($"{name} vs undeclared NUMBER");
            await Assert.That(compatibility.Compare(
                    integral, number, new ContractBounds(), new ContractBounds(Precision: 1, Scale: 1)))
                .IsEqualTo(ContractTypeVerdict.Lossy).Because($"{name} vs NUMBER(1,1): no CLR capacity claim");
            await Assert.That(compatibility.Compare(
                    integral, number, new ContractBounds(), new ContractBounds(Precision: 5, Scale: -2)))
                .IsEqualTo(ContractTypeVerdict.Lossy).Because($"{name} vs NUMBER(5,-2): negative scale rounds integral values");
        }

        var dec = CSharp("Decimal", ContractScalarFamily.Decimal);
        await Assert.That(compatibility.Compare(
                dec, number, new ContractBounds(), new ContractBounds(Precision: 10, Scale: 2)))
            .IsEqualTo(ContractTypeVerdict.Same)
            .Because("decimal compatibility stays governed by existing bounds and scale logic");

        var localDecimal = Property("Ns.T.Amount", dec, new ContractBounds(Precision: 10, Scale: 2),
            ContractNullability.NotNull);
        var remoteNumber = Column("ODPT", "T", "AMOUNT", number,
            new ContractBounds(Precision: 10, Scale: 2), ContractNullability.NotNull);
        await Assert.That(ContractFieldComparer.Compare(localDecimal, remoteNumber, compatibility)).IsEmpty();

        var localIntegral = Property("Ns.T.Count", CSharp("Int32", ContractScalarFamily.Integer),
            null, ContractNullability.NotNull);
        var differences = ContractFieldComparer.Compare(localIntegral, remoteNumber, compatibility);
        await Assert.That(differences.Single()).IsEqualTo(new ContractFieldDifference(
            ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeLossy));
    }

    private static DataContractFact SampleFact(
        ContractField? local = null, ContractField? remote = null, string category = "csharp.oracle.type",
        DataContractSeverity severity = DataContractSeverity.Information, string code = "DCT0001",
        string message = "message", DataContractReference? counterpart = null, DataContractReference? provider = null,
        string site = "csharp.oracle", string? member = "Ns.Type.P", int occurrence = 0,
        ContractFieldDimension dimension = ContractFieldDimension.Type,
        ContractFieldDifferenceKind kind = ContractFieldDifferenceKind.TypeCrossFamily) =>
        new("csharp", Span, member, dimension, kind, site, category, severity, code, message,
            local ?? Property("Ns.Type.P", CSharp("String", ContractScalarFamily.Text), nullability: ContractNullability.NotNull),
            remote ?? Column("ODPT", "T", "ID", Oracle("NUMBER", ContractScalarFamily.Decimal)),
            counterpart, provider, occurrence);

    [Test]
    public async Task DataContractFactId_IsContentOnlyAndForDataContractMapsIt() {
        var baseline = SampleFact();
        await Assert.That(baseline.Id).IsEqualTo(SampleFact().Id);
        DataContractFact[] changed = [
            SampleFact(category: "other"),
            SampleFact(severity: DataContractSeverity.Hint),
            SampleFact(code: "DCT9999"),
            SampleFact(message: "different"),
            SampleFact(counterpart: new DataContractReference(
                "plsql", "Prov", "/p", ContractFieldRole.Column, "ODPT.T.ID", "ODPT.T.ID")),
            SampleFact(provider: new DataContractReference(
                "plsql", "Prov", "/p", ContractFieldRole.Variable, "PKG.V", "PKG.V")),
        ];
        foreach (var fact in changed)
            await Assert.That(fact.Id).IsEqualTo(baseline.Id);

        DataContractFact[] identityChanges = [
            SampleFact(member: "Ns.Type.Q"),
            SampleFact(occurrence: 1),
            SampleFact(dimension: ContractFieldDimension.Nullability, kind: ContractFieldDifferenceKind.NullabilityContradiction),
            SampleFact(kind: ContractFieldDifferenceKind.TypeNarrowing),
            SampleFact(site: "csharp.plsql"),
            SampleFact(local: Property("Ns.Type.Q", CSharp("String", ContractScalarFamily.Text), nullability: ContractNullability.NotNull)),
            SampleFact(remote: Column("ODPT", "T", "OTHER", Oracle("NUMBER", ContractScalarFamily.Decimal))),
            new("plsql", Span, "Ns.Type.P", ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeCrossFamily,
                "csharp.oracle", "csharp.oracle.type", DataContractSeverity.Information, "DCT0001", "message",
                baseline.Local, baseline.Remote),
            new("csharp", new SourceSpan("src/B.cs", 3, 5, 3, 20), "Ns.Type.P", ContractFieldDimension.Type,
                ContractFieldDifferenceKind.TypeCrossFamily, "csharp.oracle", "csharp.oracle.type",
                DataContractSeverity.Information, "DCT0001", "message", baseline.Local, baseline.Remote),
        ];
        await Assert.That(identityChanges.All(fact => fact.Id != baseline.Id)).IsTrue();
        await Assert.That(identityChanges.Select(static fact => fact.Id).Distinct().Count()).IsEqualTo(identityChanges.Length);

        var finding = AnalysisFinding.ForDataContract(baseline);
        await Assert.That(finding.Id).IsEqualTo(baseline.Id);
        await Assert.That(finding.FactKind).IsEqualTo(AnalysisFactKinds.DataContract);
        await Assert.That(finding.Kind).IsEqualTo(baseline.Kind.ToString());
        await Assert.That(finding.Category).IsEqualTo(baseline.Category);
        await Assert.That(finding.Severity).IsEqualTo("information");
        await Assert.That(finding.ContractDimension).IsEqualTo(baseline.Dimension);
        await Assert.That(finding.ContractLocal).IsEqualTo(baseline.Local);
        await Assert.That(finding.ContractRemote).IsEqualTo(baseline.Remote);
        await Assert.That(finding.ContractCounterpart).IsNull();
        await Assert.That(finding.ContractProvider).IsNull();
        await Assert.That(finding.Traits).IsEmpty();

        var hint = AnalysisFinding.ForDataContract(SampleFact(severity: DataContractSeverity.Hint));
        await Assert.That(hint.Severity).IsEqualTo("hint");
    }

    [Test]
    public async Task DataContractFact_RelationsValidationAndColumnHelper() {
        var local = Property("Ns.Type.P", CSharp("String", ContractScalarFamily.Text));
        var remote = Column("ODPT", "T", "ID", Oracle("NUMBER", ContractScalarFamily.Decimal));
        var fact = SampleFact(local: local, remote: remote);
        await Assert.That(fact.Column).IsEqualTo(new ContractColumnRef("ODPT", "T", "ID"));
        var localColumn = new ContractField(
            "P", CSharp("String", ContractScalarFamily.Text), new ContractBounds(), ContractNullability.Unknown,
            new ContractFieldOrigin(
                ContractFieldRole.Property, "Ns.Type.P", Column: new ContractColumnRef("ODPT", "T", "LOCAL")));
        var noRemoteColumn = new ContractField(
            "P", CSharp("String", ContractScalarFamily.Text), new ContractBounds(), ContractNullability.Unknown,
            new ContractFieldOrigin(ContractFieldRole.Property, "Ns.Type.Remote"));
        await Assert.That(SampleFact(local: localColumn, remote: noRemoteColumn).Column)
            .IsEqualTo(new ContractColumnRef("ODPT", "T", "LOCAL"));

        await Assert.That(() => SampleFact(member: " ")).Throws<ArgumentException>();
        await Assert.That(() => SampleFact(site: " ")).Throws<ArgumentException>();
        await Assert.That(() => SampleFact(category: " ")).Throws<ArgumentException>();
        await Assert.That(() => SampleFact(code: " ")).Throws<ArgumentException>();
        await Assert.That(() => SampleFact(message: " ")).Throws<ArgumentException>();
        await Assert.That(() => SampleFact(occurrence: -1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new DataContractFact(
            "csharp", Span, null, ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeCrossFamily,
            "site", "category", DataContractSeverity.Information, "DCT0001", "message", null!, remote))
            .Throws<ArgumentNullException>();
        await Assert.That(() => new DataContractFact(
            "csharp", Span, null, ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeCrossFamily,
            "site", "category", DataContractSeverity.Information, "DCT0001", "message", local, null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => new DataContractFact(
            "csharp", null!, null, ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeCrossFamily,
            "site", "category", DataContractSeverity.Information, "DCT0001", "message", local, remote))
            .Throws<ArgumentNullException>();
        await Assert.That(() => new DataContractFact(
            "csharp", Span, null, (ContractFieldDimension)99, ContractFieldDifferenceKind.TypeCrossFamily,
            "site", "category", DataContractSeverity.Information, "DCT0001", "message", local, remote))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new DataContractFact(
            "csharp", Span, null, ContractFieldDimension.Type, (ContractFieldDifferenceKind)99,
            "site", "category", DataContractSeverity.Information, "DCT0001", "message", local, remote))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new DataContractFact(
            "csharp", Span, null, ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeCrossFamily,
            "site", "category", (DataContractSeverity)99, "DCT0001", "message", local, remote))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new DataContractReference(
            " ", "P", "/r", ContractFieldRole.Property, "A.B")).Throws<ArgumentException>();
        await Assert.That(() => new DataContractReference(
            "csharp", "P", "/r", (ContractFieldRole)99, "A.B")).Throws<ArgumentOutOfRangeException>();

        await Assert.That(() => new AnalysisFinding(
            "id", "csharp", Span, null, AnalysisFactKinds.Conversion, "Kind", "site", null, [], "information",
            "C1", "message", 0, ContractDimension: ContractFieldDimension.Type)).Throws<ArgumentException>();
        await Assert.That(() => new AnalysisFinding(
            "id", "csharp", Span, null, AnalysisFactKinds.DataContract, "Kind", "site", null, [], "information",
            "C1", "message", 0)).Throws<ArgumentException>();
    }

    [Test]
    public async Task IngestResult_ContractFields_AreOrderedNumberedRootRevisionIndependentAndValidated() {
        ContractField Variable(string identity) => new(
            "V", Oracle("VARCHAR2", ContractScalarFamily.Text), new ContractBounds(),
            ContractNullability.Unknown,
            new ContractFieldOrigin(ContractFieldRole.Variable, identity, "PKG", "PKG.V"));
        var column = Column("ODPT", "T", "ID", Oracle("NUMBER", ContractScalarFamily.Decimal));
        var spanA = new SourceSpan("src/A.sql", 2, 3, 2, 10);
        var spanB = new SourceSpan("src/A.sql", 3, 3, 3, 10);
        ContractFieldFact[] found = [
            FieldFact(Variable("PKG.B"), spanB, "plsql"),
            FieldFact(column, null, "plsql"),
            FieldFact(Variable("PKG.A"), spanA, "plsql"),
            FieldFact(Variable("PKG.A"), spanA, "plsql"),
        ];
        var first = Result(Package("plsql", "/work/a", "r1", "src/B.sql", "src/A.sql"), found);
        var second = Result(Package("plsql", "/other", "r2", "src/A.sql", "src/B.sql"), found.Reverse());
        await Assert.That(first.ContractFields.Select(static fact => (fact.Field.Origin.Role, fact.Field.Origin.Identity, fact.Span?.Line, fact.Occurrence)))
            .IsEquivalentTo([
                (ContractFieldRole.Column, "ODPT.T.ID", (int?)null, 0),
                (ContractFieldRole.Variable, "PKG.A", (int?)2, 0),
                (ContractFieldRole.Variable, "PKG.A", (int?)2, 1),
                (ContractFieldRole.Variable, "PKG.B", (int?)3, 0),
            ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(first.ContractFields.Select(static fact => fact.Id).Distinct().Count()).IsEqualTo(found.Length);
        await Assert.That(second.ContractFields.Select(static fact => fact.Id)
            .SequenceEqual(first.ContractFields.Select(static fact => fact.Id))).IsTrue();

        await Assert.That(() => Result(Package("csharp", documents: "src/A.sql"), found)).Throws<ArgumentException>();
        await Assert.That(() => Result(Package("plsql", documents: "src/B.sql"), found)).Throws<ArgumentException>();
        await Assert.That(() => Result(Package("plsql", documents: "src/A.sql"),
            [FieldFact(Variable("PKG.A"), new SourceSpan("src/C.sql", 1, 1, 1, 2), "plsql")])).Throws<ArgumentException>();
    }

    [Test]
    public async Task IngestResult_DataContracts_AreOrderedNumberedAndAllowProviderAnchoredFactsAndFindings() {
        var package = Package("csharp", documents: "src/A.cs");
        var local = Property("Ns.Type.P", CSharp("String", ContractScalarFamily.Text));
        var remote = Column("ODPT", "T", "ID", Oracle("NUMBER", ContractScalarFamily.Decimal));
        var consumerSpan = new SourceSpan("src/A.cs", 4, 5, 4, 10);
        var consumerFact = new DataContractFact(
            "csharp", consumerSpan, "Ns.Type.P", ContractFieldDimension.Type,
            ContractFieldDifferenceKind.TypeCrossFamily, "csharp.oracle", "csharp.oracle.type",
            DataContractSeverity.Information, "DCT0001", "message", local, remote);
        var providerSpan = new SourceSpan("provider/P.sql", 7, 3, 7, 20);
        var anchoredLocal = Anchored("PKG.LBL", "LBL", Oracle("VARCHAR2", ContractScalarFamily.Text),
            new ContractBounds(30, ContractLengthUnit.Char), ContractNullability.NotNull,
            new ContractColumnRef("ODPT", "T", "ID"), "ODPT.T.ID", explicitNotNull: true);
        var providerReference = new DataContractReference(
            "plsql", "Prov", "/work/prov", ContractFieldRole.Variable, "PKG.LBL", "PKG.LBL",
            "provider/P.sql", providerSpan);
        var providerFact = new DataContractFact(
            "plsql", providerSpan, "PKG.LBL", ContractFieldDimension.PercentType,
            ContractFieldDifferenceKind.PercentTypeMismatch, "plsql.oracle", "plsql.oracle.percent-type",
            DataContractSeverity.Information, "DCT0004", "mismatch", anchoredLocal, remote,
            Counterpart: null, Provider: providerReference);
        AnalysisFinding[] findings = [
            AnalysisFinding.ForDataContract(consumerFact),
            AnalysisFinding.ForDataContract(providerFact),
        ];
        var first = Result(package, dataContracts: [consumerFact, providerFact],
            findings: findings.Reverse());
        var second = Result(Package("csharp", "/other", "r2", "src/A.cs"),
            dataContracts: [providerFact, consumerFact], findings: findings);
        await Assert.That(first.DataContracts.Count).IsEqualTo(2);
        await Assert.That(first.DataContracts[0].Language).IsEqualTo("plsql");
        await Assert.That(first.DataContracts[1].Language).IsEqualTo("csharp");
        await Assert.That(first.DataContracts.Select(static fact => fact.Id)
            .SequenceEqual(second.DataContracts.Select(static fact => fact.Id))).IsTrue();
        await Assert.That(first.Findings.Select(static finding => finding.Id)
            .SequenceEqual(first.DataContracts.Select(static fact => fact.Id))).IsTrue();
        await Assert.That(second.Findings.Select(static finding => finding.Id)
            .SequenceEqual(first.Findings.Select(static finding => finding.Id))).IsTrue();
        await Assert.That(first.Diagnostics.Count).IsEqualTo(2);

        var duplicate = Result(package, dataContracts: [consumerFact, consumerFact]);
        await Assert.That(duplicate.DataContracts.Count).IsEqualTo(2);
        await Assert.That(duplicate.DataContracts[0].Id).IsNotEqualTo(duplicate.DataContracts[1].Id);
        await Assert.That(duplicate.DataContracts.Select(static fact => fact.Occurrence).SequenceEqual([0, 1])).IsTrue();

        DataContractFact WithProvider(DataContractReference? provider) => new(
            "plsql", providerSpan, "PKG.LBL", ContractFieldDimension.PercentType,
            ContractFieldDifferenceKind.PercentTypeMismatch, "plsql.oracle", "plsql.oracle.percent-type",
            DataContractSeverity.Information, "DCT0004", "mismatch", anchoredLocal, remote,
            Counterpart: null, Provider: provider);
        var externalWithoutProvider = WithProvider(null);
        await Assert.That(() => Result(package, dataContracts: [externalWithoutProvider])).Throws<ArgumentException>();
        var providerWrongDocument = WithProvider(new DataContractReference(
            "plsql", "Prov", "/work/prov", ContractFieldRole.Variable, "PKG.LBL", "PKG.LBL",
            "provider/Q.sql", providerSpan));
        await Assert.That(() => Result(package, dataContracts: [providerWrongDocument])).Throws<ArgumentException>();
        var wrongProviderLanguage = WithProvider(new DataContractReference(
            "csharp", "Prov", "/work/prov", ContractFieldRole.Variable, "PKG.LBL", "PKG.LBL",
            "provider/P.sql", providerSpan));
        await Assert.That(() => Result(package, dataContracts: [wrongProviderLanguage])).Throws<ArgumentException>();
        await Assert.That(() => Result(package, dataContracts: [providerFact],
            findings: [AnalysisFinding.ForDataContract(externalWithoutProvider)])).Throws<ArgumentException>();
    }
}
