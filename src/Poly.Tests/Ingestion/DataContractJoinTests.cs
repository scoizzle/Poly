using Poly.Extensions.Ingestion;
using Poly.Interpretation.Contracts;

using AnalysisFinding = Poly.Extensions.Ingestion.AnalysisFinding;

using static Poly.Tests.Ingestion.DataContractFixtures;

namespace Poly.Tests.Ingestion;

public class DataContractJoinTests {
    private static SourceSpan CSharpSpan(int line) => new("src/T.cs", line, 5, line, 20);

    private static SourceSpan PlSqlSpan(int line, string document = "src/P.sql") => new(document, line, 3, line, 18);

    private static string ContractEntry(string csharp, string? column = null, params string[] plsql) {
        var parts = new List<string> { $"\"csharp\":\"{csharp}\"" };
        if (column is not null)
            parts.Add($"\"column\":\"{column}\"");
        if (plsql.Length > 0)
            parts.Add($"\"plsql\":[{string.Join(",", plsql.Select(static target => $"\"{target}\""))}]");
        return "{" + string.Join(",", parts) + "}";
    }

    private static string MapJson(params string[] entries) =>
        $"{{\"version\":1,\"contracts\":[{string.Join(",", entries)}]}}";

    private static ContractFieldFact ColumnFact(
        string table, string column, ContractScalar type, ContractBounds? bounds = null,
        ContractNullability nullability = ContractNullability.NotNull, bool supported = true, string? gapCode = null) =>
        FieldFact(Column("ODPT", table, column, type, bounds, nullability), null, "plsql", supported, gapCode);

    private static ContractFieldFact PropertyFact(
        string identity, ContractScalar type, ContractBounds? bounds, ContractNullability nullability, int line,
        bool supported = true, string? gapCode = null) =>
        FieldFact(Property(identity, type, bounds, nullability), CSharpSpan(line), "csharp", supported, gapCode);

    [Test]
    public async Task Join_AllDimensions_SeveritiesSitesCategoriesAndCodes() {
        var consumer = Result(Package("csharp", documents: "src/T.cs"), [
            PropertyFact("Ns.Type.Widen", CSharp("Single", ContractScalarFamily.Float), null, ContractNullability.NotNull, 1),
            PropertyFact("Ns.Type.Narrow", CSharp("Double", ContractScalarFamily.Float), null, ContractNullability.NotNull, 2),
            PropertyFact("Ns.Type.Cross", CSharp("String", ContractScalarFamily.Text), null, ContractNullability.NotNull, 3),
            PropertyFact("Ns.Type.LenNarrow", CSharp("String", ContractScalarFamily.Text),
                new ContractBounds(30, ContractLengthUnit.Char), ContractNullability.NotNull, 4),
            PropertyFact("Ns.Type.LenWide", CSharp("String", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Char), ContractNullability.NotNull, 5),
            PropertyFact("Ns.Type.Unit", CSharp("String", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Char), ContractNullability.NotNull, 6),
            PropertyFact("Ns.Type.NullContra", CSharp("String", ContractScalarFamily.Text), null, ContractNullability.Nullable, 7),
            PropertyFact("Ns.Type.NullAnn", CSharp("String", ContractScalarFamily.Text), null, ContractNullability.NotNull, 8),
            PropertyFact("Ns.Type.Agree", CSharp("Decimal", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 0), ContractNullability.NotNull, 9),
            PropertyFact("Ns.Type.AgreeInt", CSharp("Int32", ContractScalarFamily.Integer), null, ContractNullability.NotNull, 10),
        ]);
        var provider = Result(Package("plsql", documents: "src/P.sql"), [
            ColumnFact("T", "WIDEN", Oracle("BINARY_DOUBLE", ContractScalarFamily.Float)),
            ColumnFact("T", "NARROW", Oracle("BINARY_FLOAT", ContractScalarFamily.Float)),
            ColumnFact("T", "CROSS", Oracle("NUMBER", ContractScalarFamily.Decimal)),
            ColumnFact("T", "LENNARROW", Oracle("VARCHAR2", ContractScalarFamily.Text),
                new ContractBounds(20, ContractLengthUnit.Char)),
            ColumnFact("T", "LENWIDE", Oracle("VARCHAR2", ContractScalarFamily.Text),
                new ContractBounds(20, ContractLengthUnit.Char)),
            ColumnFact("T", "UNIT", Oracle("VARCHAR2", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Byte)),
            ColumnFact("T", "NULLCONTRA", Oracle("VARCHAR2", ContractScalarFamily.Text)),
            ColumnFact("T", "NULLANN", Oracle("VARCHAR2", ContractScalarFamily.Text), nullability: ContractNullability.Nullable),
            ColumnFact("T", "AGREE", Oracle("NUMBER", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 0)),
            ColumnFact("T", "AGREEINT", Oracle("NUMBER", ContractScalarFamily.Decimal)),
        ]);
        var map = DataContractMap.Parse(MapJson(
            ContractEntry("Ns.Type.Widen", "odpt.t.widen"),
            ContractEntry("Ns.Type.Narrow", "odpt.t.narrow"),
            ContractEntry("Ns.Type.Cross", "odpt.t.cross"),
            ContractEntry("Ns.Type.LenNarrow", "odpt.t.lennarrow"),
            ContractEntry("Ns.Type.LenWide", "odpt.t.lenwide"),
            ContractEntry("Ns.Type.Unit", "odpt.t.unit"),
            ContractEntry("Ns.Type.NullContra", "odpt.t.nullcontra"),
            ContractEntry("Ns.Type.NullAnn", "odpt.t.nullann"),
            ContractEntry("Ns.Type.Agree", "odpt.t.agree"),
            ContractEntry("Ns.Type.AgreeInt", "odpt.t.agreeint")));
        var joined = DataContractJoin.Join(new DataContractJoinRequest(consumer, [provider], map));

        await Assert.That(joined.Coverage).IsEmpty();
        await Assert.That(joined.Facts.Count).IsEqualTo(8);
        await Assert.That(joined.Findings.Count).IsEqualTo(joined.Facts.Count);
        await Assert.That(joined.Facts.All(static fact => fact.Occurrence == 0)).IsTrue();
        await Assert.That(joined.Facts.All(static fact => fact.Counterpart is null)).IsTrue();
        await Assert.That(joined.Facts.All(static fact => fact.Provider is null)).IsTrue();

        var byLocal = joined.Facts.ToDictionary(static fact => fact.Local.Origin.Identity, StringComparer.Ordinal);
        async Task Expect(
            string local, ContractFieldDimension dimension, ContractFieldDifferenceKind kind, string site,
            string category, DataContractSeverity severity, string code) {
            var fact = byLocal[local];
            await Assert.That(fact.Dimension).IsEqualTo(dimension).Because(local);
            await Assert.That(fact.Kind).IsEqualTo(kind).Because(local);
            await Assert.That(fact.Site).IsEqualTo(site).Because(local);
            await Assert.That(fact.Category).IsEqualTo(category).Because(local);
            await Assert.That(fact.Severity).IsEqualTo(severity).Because(local);
            await Assert.That(fact.Code).IsEqualTo(code).Because(local);
            await Assert.That(fact.Message).Contains(local).Because(local);
            await Assert.That(fact.Message).Contains(fact.Remote.Origin.Identity).Because(local);
        }

        await Expect("Ns.Type.Widen", ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeWidening,
            "csharp.oracle", "csharp.oracle.type", DataContractSeverity.Hint, "DCT0001");
        await Expect("Ns.Type.Narrow", ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeNarrowing,
            "csharp.oracle", "csharp.oracle.type", DataContractSeverity.Information, "DCT0001");
        await Expect("Ns.Type.Cross", ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeCrossFamily,
            "csharp.oracle", "csharp.oracle.type", DataContractSeverity.Information, "DCT0001");
        await Expect("Ns.Type.LenNarrow", ContractFieldDimension.LengthPrecisionScale,
            ContractFieldDifferenceKind.LengthNarrowing, "csharp.oracle", "csharp.oracle.length",
            DataContractSeverity.Information, "DCT0002");
        await Expect("Ns.Type.LenWide", ContractFieldDimension.LengthPrecisionScale,
            ContractFieldDifferenceKind.LengthWidening, "csharp.oracle", "csharp.oracle.length",
            DataContractSeverity.Hint, "DCT0002");
        await Expect("Ns.Type.Unit", ContractFieldDimension.LengthPrecisionScale,
            ContractFieldDifferenceKind.LengthUnitMismatch, "csharp.oracle", "csharp.oracle.length",
            DataContractSeverity.Information, "DCT0002");
        await Expect("Ns.Type.NullContra", ContractFieldDimension.Nullability,
            ContractFieldDifferenceKind.NullabilityContradiction, "csharp.oracle", "csharp.oracle.nullability",
            DataContractSeverity.Information, "DCT0003");
        await Expect("Ns.Type.NullAnn", ContractFieldDimension.Nullability,
            ContractFieldDifferenceKind.NullabilityAnnotationOnly, "csharp.oracle", "csharp.oracle.nullability",
            DataContractSeverity.Hint, "DCT0003");
        await Assert.That(byLocal.ContainsKey("Ns.Type.Agree")).IsFalse();
        await Assert.That(byLocal.ContainsKey("Ns.Type.AgreeInt")).IsFalse();
    }

    [Test]
    public async Task Join_PercentTypeMismatchAndExplicitNotNullAnchoredDeclaration() {
        var labelColumn = new ContractColumnRef("ODPT", "T", "LABEL");
        var noteColumn = new ContractColumnRef("ODPT", "T", "NOTE");
        var providerSpanLabel = PlSqlSpan(10);
        var providerSpanNote = PlSqlSpan(12);
        var consumer = Result(Package("csharp", documents: "src/T.cs"), [
            PropertyFact("Ns.Type.Label", CSharp("String", ContractScalarFamily.Text),
                new ContractBounds(20, ContractLengthUnit.Char), ContractNullability.Nullable, 2),
            PropertyFact("Ns.Type.Note", CSharp("String", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Char), ContractNullability.Nullable, 3),
        ]);
        var provider = Result(Package("plsql", root: "/work/prov", documents: "src/P.sql"), [
            ColumnFact("T", "LABEL", Oracle("VARCHAR2", ContractScalarFamily.Text),
                new ContractBounds(20, ContractLengthUnit.Char), ContractNullability.Nullable),
            ColumnFact("T", "NOTE", Oracle("VARCHAR2", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Char), ContractNullability.Nullable),
            FieldFact(Anchored("PKG.LBL", "LBL", Oracle("VARCHAR2", ContractScalarFamily.Text),
                new ContractBounds(30, ContractLengthUnit.Char), ContractNullability.NotNull,
                labelColumn, "ODPT.T.LABEL", explicitNotNull: true), providerSpanLabel, "plsql"),
            FieldFact(Anchored("PKG.NOTE", "NOTE", Oracle("VARCHAR2", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Char), ContractNullability.NotNull,
                noteColumn, "ODPT.T.NOTE", explicitNotNull: true), providerSpanNote, "plsql"),
        ]);
        var map = DataContractMap.Parse(MapJson(
            ContractEntry("Ns.Type.Label", "odpt.t.label"),
            ContractEntry("Ns.Type.Note", "odpt.t.note")));
        var joined = DataContractJoin.Join(new DataContractJoinRequest(consumer, [provider], map));

        await Assert.That(joined.Coverage).IsEmpty();
        await Assert.That(joined.Facts.Count).IsEqualTo(2);

        var widening = joined.Facts.Single(static fact => fact.Local.Origin.Identity == "Ns.Type.Label"
            && fact.Kind == ContractFieldDifferenceKind.LengthWidening);
        await Assert.That(widening.Dimension).IsEqualTo(ContractFieldDimension.LengthPrecisionScale);
        await Assert.That(widening.Site).IsEqualTo("csharp.plsql");
        await Assert.That(widening.Category).IsEqualTo("csharp.plsql.length");
        await Assert.That(widening.Code).IsEqualTo("DCT0002");
        await Assert.That(widening.Severity).IsEqualTo(DataContractSeverity.Hint);
        await Assert.That(widening.Span).IsEqualTo(CSharpSpan(2));
        await Assert.That(widening.Member).IsEqualTo("Ns.Type.Label");
        await Assert.That(widening.Remote.Origin.Identity).IsEqualTo("PKG.LBL");
        await Assert.That(widening.Provider).IsNull();
        await Assert.That(widening.Counterpart).IsNotNull();
        await Assert.That(widening.Counterpart!.Language).IsEqualTo("plsql");
        await Assert.That(widening.Counterpart.PackageId).IsEqualTo("Demo");
        await Assert.That(widening.Counterpart.Root).IsEqualTo("/work/prov");
        await Assert.That(widening.Counterpart.Role).IsEqualTo(ContractFieldRole.Variable);
        await Assert.That(widening.Counterpart.Identity).IsEqualTo("PKG.LBL");
        await Assert.That(widening.Counterpart.Member).IsEqualTo("PKG.LBL");
        await Assert.That(widening.Counterpart.Document).IsEqualTo("src/P.sql");
        await Assert.That(widening.Counterpart.Span).IsEqualTo(providerSpanLabel);

        var percentType = joined.Facts.Single(static fact => fact.Dimension == ContractFieldDimension.PercentType);
        await Assert.That(percentType.Kind).IsEqualTo(ContractFieldDifferenceKind.PercentTypeMismatch);
        await Assert.That(percentType.Site).IsEqualTo("plsql.oracle");
        await Assert.That(percentType.Category).IsEqualTo("plsql.oracle.percent-type");
        await Assert.That(percentType.Code).IsEqualTo("DCT0004");
        await Assert.That(percentType.Severity).IsEqualTo(DataContractSeverity.Information);
        await Assert.That(percentType.Span).IsEqualTo(CSharpSpan(2));
        await Assert.That(percentType.Language).IsEqualTo("csharp");
        await Assert.That(percentType.Member).IsEqualTo("Ns.Type.Label");
        await Assert.That(percentType.Local.Origin.Identity).IsEqualTo("PKG.LBL");
        await Assert.That(percentType.Remote.Origin.Identity).IsEqualTo("ODPT.T.LABEL");
        await Assert.That(percentType.Counterpart).IsNotNull();
        await Assert.That(percentType.Counterpart!.Language).IsEqualTo("plsql");
        await Assert.That(percentType.Counterpart.PackageId).IsEqualTo("Demo");
        await Assert.That(percentType.Counterpart.Root).IsEqualTo("/work/prov");
        await Assert.That(percentType.Counterpart.Role).IsEqualTo(ContractFieldRole.Variable);
        await Assert.That(percentType.Counterpart.Identity).IsEqualTo("PKG.LBL");
        await Assert.That(percentType.Counterpart.Document).IsEqualTo("src/P.sql");
        await Assert.That(percentType.Counterpart.Span).IsEqualTo(providerSpanLabel);
        await Assert.That(percentType.Provider).IsNotNull();
        await Assert.That(percentType.Provider!.Language).IsEqualTo("plsql");
        await Assert.That(percentType.Provider.PackageId).IsEqualTo("Demo");
        await Assert.That(percentType.Provider.Root).IsEqualTo("/work/prov");
        await Assert.That(percentType.Provider.Role).IsEqualTo(ContractFieldRole.Variable);
        await Assert.That(percentType.Provider.Identity).IsEqualTo("PKG.LBL");
        await Assert.That(percentType.Provider.Document).IsEqualTo("src/P.sql");
        await Assert.That(percentType.Provider.Span).IsEqualTo(providerSpanLabel);

        // The explicit NOT NULL on PKG.NOTE is legal against the nullable column and never a disagreement.
        await Assert.That(joined.Facts.Any(static fact => fact.Local.Origin.Identity == "PKG.NOTE"
            || fact.Remote.Origin.Identity == "PKG.NOTE"
            || fact.Local.Origin.Identity == "Ns.Type.Note" && fact.Dimension == ContractFieldDimension.Nullability)).IsFalse();
        await Assert.That(joined.Coverage.Any(static entry => entry.Code == "unmapped-percent-type")).IsFalse();
    }

    [Test]
    public async Task Join_UnknownAndAmbiguousLocalThrows_RemoteErrorsBecomeCoverage() {
        var known = PropertyFact("Ns.Type.Known", CSharp("String", ContractScalarFamily.Text), null,
            ContractNullability.NotNull, 1);
        var consumer = Result(Package("csharp", documents: "src/T.cs"), [known]);
        var provider = Result(Package("plsql", documents: "src/P.sql"), [
            ColumnFact("T", "ID", Oracle("VARCHAR2", ContractScalarFamily.Text)),
        ]);

        var unknownLocal = DataContractMap.Parse(MapJson(ContractEntry("Ns.Type.Missing", "odpt.t.id")));
        await Assert.That(() => DataContractJoin.Join(new DataContractJoinRequest(consumer, [provider], unknownLocal)))
            .Throws<DataContractMapException>();

        var unknownColumn = DataContractMap.Parse(MapJson(ContractEntry("Ns.Type.Known", "odpt.t.missing")));
        var missingSchema = DataContractJoin.Join(new DataContractJoinRequest(consumer, [provider], unknownColumn,
            SchemaProvided: false));
        await Assert.That(missingSchema.Facts).IsEmpty();
        var notProvided = missingSchema.Coverage.Single();
        await Assert.That(notProvided.Construct).IsEqualTo("contract-map");
        await Assert.That(notProvided.Code).IsEqualTo("schema-not-provided");
        await Assert.That(notProvided.Span).IsEqualTo(CSharpSpan(1));
        await Assert.That(notProvided.Member).IsEqualTo("Ns.Type.Known");

        var withSchema = DataContractJoin.Join(new DataContractJoinRequest(consumer, [provider], unknownColumn,
            SchemaProvided: true));
        await Assert.That(withSchema.Coverage.Single().Code).IsEqualTo("unknown-target");

        var unknownPlsql = DataContractMap.Parse(MapJson(ContractEntry("Ns.Type.Known", null, "pkg.missing")));
        var noPlsql = DataContractJoin.Join(new DataContractJoinRequest(consumer, [provider], unknownPlsql));
        await Assert.That(noPlsql.Facts).IsEmpty();
        await Assert.That(noPlsql.Coverage.Single().Code).IsEqualTo("unknown-plsql-endpoint");
        await Assert.That(noPlsql.Coverage.Single().Member).IsEqualTo("Ns.Type.Known");

        var ambiguousLocalConsumer = Result(Package("csharp", documents: "src/T.cs"), [
            known,
            FieldFact(Property("Ns.Type.Known", CSharp("Int32", ContractScalarFamily.Integer), null,
                ContractNullability.NotNull), CSharpSpan(2), "csharp"),
        ]);
        await Assert.That(() => DataContractJoin.Join(new DataContractJoinRequest(
                ambiguousLocalConsumer, [provider], unknownColumn))).Throws<DataContractMapException>();

        var ambiguousRemoteProvider = Result(Package("plsql", documents: "src/P.sql"), [
            ColumnFact("T", "ID", Oracle("VARCHAR2", ContractScalarFamily.Text), nullability: ContractNullability.Nullable),
            ColumnFact("T", "ID", Oracle("NUMBER", ContractScalarFamily.Decimal)),
        ]);
        var ambiguousRemote = DataContractMap.Parse(MapJson(ContractEntry("Ns.Type.Known", "odpt.t.id")));
        var ambiguous = DataContractJoin.Join(new DataContractJoinRequest(
            consumer, [ambiguousRemoteProvider], ambiguousRemote));
        await Assert.That(ambiguous.Facts).IsEmpty();
        var entry = ambiguous.Coverage.Single();
        await Assert.That(entry.Construct).IsEqualTo("contract-map");
        await Assert.That(entry.Code).IsEqualTo("ambiguous-endpoint");
        await Assert.That(entry.Span).IsEqualTo(CSharpSpan(1));
        await Assert.That(entry.Member).IsEqualTo("Ns.Type.Known");
    }

    [Test]
    public async Task Join_UnsupportedUnknownTypeAndUnknownBoundsBecomeCoverage() {
        var consumer = Result(Package("csharp", documents: "src/T.cs"), [
            PropertyFact("Ns.Type.LocalUnsupported", CSharp("Other", ContractScalarFamily.Other), null,
                ContractNullability.NotNull, 1, supported: false, gapCode: "unsupported-csharp-type"),
            PropertyFact("Ns.Type.RemoteUnsupported", CSharp("Int32", ContractScalarFamily.Integer), null,
                ContractNullability.NotNull, 2),
            PropertyFact("Ns.Type.TypeUnknown", CSharp("Object", ContractScalarFamily.Other), null,
                ContractNullability.NotNull, 3),
            PropertyFact("Ns.Type.LengthUnknown", CSharp("String", ContractScalarFamily.Text), null,
                ContractNullability.NotNull, 4),
            PropertyFact("Ns.Type.NumericLengthUnknown", CSharp("Decimal", ContractScalarFamily.Decimal), null,
                ContractNullability.NotNull, 5),
            PropertyFact("Ns.Type.NullabilityUnknownLocal", CSharp("Int32", ContractScalarFamily.Integer), null,
                ContractNullability.Unknown, 6),
            PropertyFact("Ns.Type.NullabilityUnknownRemote", CSharp("Int32", ContractScalarFamily.Integer), null,
                ContractNullability.NotNull, 7),
            PropertyFact("Ns.Type.Agreement", CSharp("String", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Char), ContractNullability.NotNull, 8),
        ]);
        var provider = Result(Package("plsql", documents: "src/P.sql"), [
            ColumnFact("T", "C1", Oracle("NUMBER", ContractScalarFamily.Decimal)),
            ColumnFact("T", "C2", Oracle("OTHER", ContractScalarFamily.Other), supported: false, gapCode: "unknown-column-type"),
            ColumnFact("T", "C3", Oracle("NUMBER", ContractScalarFamily.Decimal)),
            ColumnFact("T", "C4", Oracle("VARCHAR2", ContractScalarFamily.Text),
                new ContractBounds(20, ContractLengthUnit.Char)),
            ColumnFact("T", "C5", Oracle("NUMBER", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 2)),
            ColumnFact("T", "C6", Oracle("NUMBER", ContractScalarFamily.Decimal)),
            ColumnFact("T", "C7", Oracle("NUMBER", ContractScalarFamily.Decimal), nullability: ContractNullability.Unknown),
            ColumnFact("T", "C8", Oracle("VARCHAR2", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Char)),
        ]);
        var map = DataContractMap.Parse(MapJson(
            ContractEntry("Ns.Type.LocalUnsupported", "odpt.t.c1"),
            ContractEntry("Ns.Type.RemoteUnsupported", "odpt.t.c2"),
            ContractEntry("Ns.Type.TypeUnknown", "odpt.t.c3"),
            ContractEntry("Ns.Type.LengthUnknown", "odpt.t.c4"),
            ContractEntry("Ns.Type.NumericLengthUnknown", "odpt.t.c5"),
            ContractEntry("Ns.Type.NullabilityUnknownLocal", "odpt.t.c6"),
            ContractEntry("Ns.Type.NullabilityUnknownRemote", "odpt.t.c7"),
            ContractEntry("Ns.Type.Agreement", "odpt.t.c8")));
        var joined = DataContractJoin.Join(new DataContractJoinRequest(consumer, [provider], map));

        await Assert.That(joined.Facts).IsEmpty();
        await Assert.That(joined.Coverage.Count).IsEqualTo(7);
        async Task Expect(string code, string construct, int line, string member) {
            var entry = joined.Coverage.Single(item => item.Span == CSharpSpan(line));
            await Assert.That(entry.Code).IsEqualTo(code).Because(member);
            await Assert.That(entry.Construct).IsEqualTo(construct).Because(member);
            await Assert.That(entry.Member).IsEqualTo(member).Because(member);
            await Assert.That(entry.Kind).IsEqualTo(CoverageEntryKind.ConstructNotWalked).Because(member);
        }

        async Task ExpectProvider(string code, string construct) {
            var entry = joined.Coverage.Single(item => item.Construct == construct && item.Code == code);
            await Assert.That(entry.Span).IsNull().Because(code);
            await Assert.That(entry.Document).IsNull().Because(code);
            await Assert.That(entry.Member).IsNull().Because(code);
            await Assert.That(entry.Kind).IsEqualTo(CoverageEntryKind.ConstructNotWalked).Because(code);
        }

        await Expect("unsupported-csharp-type", "contract-property", 1, "Ns.Type.LocalUnsupported");
        await ExpectProvider("unknown-column-type", "contract-provider:Demo:contract-column");
        await Expect("type-unknown", "contract-property", 3, "Ns.Type.TypeUnknown");
        await Expect("length-unknown", "contract-property", 4, "Ns.Type.LengthUnknown");
        await Expect("length-unknown", "contract-property", 5, "Ns.Type.NumericLengthUnknown");
        await Expect("nullability-unknown", "contract-property", 6, "Ns.Type.NullabilityUnknownLocal");
        await ExpectProvider("nullability-unknown", "contract-provider:Demo:contract-column");
        await Assert.That(joined.Coverage.Any(static entry => entry.Span == CSharpSpan(8))).IsFalse();
        await Assert.That(joined.SearchedMembers.Select(static member => (member.Document, member.Member)).SequenceEqual([
            ("src/T.cs", "Ns.Type.Agreement"),
            ("src/T.cs", "Ns.Type.LengthUnknown"),
            ("src/T.cs", "Ns.Type.LocalUnsupported"),
            ("src/T.cs", "Ns.Type.NullabilityUnknownLocal"),
            ("src/T.cs", "Ns.Type.NullabilityUnknownRemote"),
            ("src/T.cs", "Ns.Type.NumericLengthUnknown"),
            ("src/T.cs", "Ns.Type.RemoteUnsupported"),
            ("src/T.cs", "Ns.Type.TypeUnknown"),
        ])).IsTrue();
    }

    [Test]
    public async Task Join_UnmappedPropertyAndPercentTypeCoverage() {
        var idColumn = new ContractColumnRef("ODPT", "T", "ID");
        var otherColumn = new ContractColumnRef("ODPT", "T", "OTHER");
        var consumer = Result(Package("csharp", documents: "src/T.cs"), [
            PropertyFact("Ns.Type.Mapped", CSharp("String", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Char), ContractNullability.NotNull, 1),
            PropertyFact("Ns.Type.Unmapped", CSharp("String", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Char), ContractNullability.NotNull, 2),
        ]);
        var provider = Result(Package("plsql", documents: "src/P.sql"), [
            ColumnFact("T", "ID", Oracle("VARCHAR2", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Char)),
            FieldFact(Anchored("PKG.USED", "USED", Oracle("VARCHAR2", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Char), ContractNullability.NotNull,
                idColumn, "ODPT.T.ID", explicitNotNull: true), PlSqlSpan(4), "plsql"),
            FieldFact(Anchored("PKG.ORPHAN", "ORPHAN", Oracle("VARCHAR2", ContractScalarFamily.Text),
                new ContractBounds(10, ContractLengthUnit.Char), ContractNullability.NotNull,
                otherColumn, "ODPT.T.OTHER", explicitNotNull: true), PlSqlSpan(6), "plsql"),
        ]);
        var map = DataContractMap.Parse(MapJson(ContractEntry("Ns.Type.Mapped", "odpt.t.id")));
        var joined = DataContractJoin.Join(new DataContractJoinRequest(consumer, [provider], map));

        await Assert.That(joined.Facts).IsEmpty();
        await Assert.That(joined.Coverage.Count).IsEqualTo(2);
        var property = joined.Coverage.Single(static entry => entry.Construct == "contract-property");
        await Assert.That(property.Code).IsEqualTo("unmapped-property");
        await Assert.That(property.Span).IsEqualTo(CSharpSpan(2));
        await Assert.That(property.Member).IsEqualTo("Ns.Type.Unmapped");
        await Assert.That(joined.SearchedMembers.Select(static member => (member.Document, member.Member)).SequenceEqual([
            ("src/T.cs", "Ns.Type.Mapped"),
            ("src/T.cs", "Ns.Type.Unmapped"),
        ])).IsTrue();
        var plsql = joined.Coverage.Single(static entry => entry.Construct == "contract-provider:Demo:contract-plsql");
        await Assert.That(plsql.Code).IsEqualTo("unmapped-percent-type");
        await Assert.That(plsql.Span).IsNull();
        await Assert.That(plsql.Document).IsNull();
        await Assert.That(plsql.Member).IsNull();
    }

    [Test]
    public async Task Join_ProviderCSharpProperty_IsNotALocalMapTarget() {
        var consumer = Result(Package("csharp", root: "/work/consumer", documents: "src/T.cs"), [
            PropertyFact("Ns.Consumer.C", CSharp("Int32", ContractScalarFamily.Integer), null,
                ContractNullability.NotNull, 1),
        ]);
        var provider = Result(Package("csharp", root: "/work/provider", documents: "Rec.cs"), [
            new ContractFieldFact("csharp", new SourceSpan("Rec.cs", 3, 5, 3, 20),
                Property("Ns.Provider.P", CSharp("Int32", ContractScalarFamily.Integer), null,
                    ContractNullability.NotNull), Supported: true, GapCode: null),
        ]);
        var columnProvider = Result(Package("plsql", documents: "src/P.sql"), [
            ColumnFact("T", "ID", Oracle("NUMBER", ContractScalarFamily.Decimal)),
        ]);
        var map = DataContractMap.Parse(MapJson(ContractEntry("Ns.Provider.P", "odpt.t.id")));

        await Assert.That(() => DataContractJoin.Join(new DataContractJoinRequest(
                consumer, [provider, columnProvider], map))).Throws<DataContractMapException>();
    }

    [Test]
    public async Task Join_NumericScaleUnknown_BecomesLengthUnknownCoverageWithoutFinding() {
        var consumer = Result(Package("csharp", documents: "src/T.cs"), [
            PropertyFact("Ns.Type.MissingScale", CSharp("Decimal", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10), ContractNullability.NotNull, 1),
            PropertyFact("Ns.Type.ScaleNarrow", CSharp("Decimal", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 2), ContractNullability.NotNull, 2),
            PropertyFact("Ns.Type.ScaleAgree", CSharp("Decimal", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 0), ContractNullability.NotNull, 3),
        ]);
        var provider = Result(Package("plsql", documents: "src/P.sql"), [
            ColumnFact("T", "MISSINGSCALE", Oracle("NUMBER", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 0)),
            ColumnFact("T", "SCALENARROW", Oracle("NUMBER", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 0)),
            ColumnFact("T", "SCALEAGREE", Oracle("NUMBER", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 0)),
        ]);
        var map = DataContractMap.Parse(MapJson(
            ContractEntry("Ns.Type.MissingScale", "odpt.t.missingscale"),
            ContractEntry("Ns.Type.ScaleNarrow", "odpt.t.scalenarrow"),
            ContractEntry("Ns.Type.ScaleAgree", "odpt.t.scaleagree")));

        var joined = DataContractJoin.Join(new DataContractJoinRequest(consumer, [provider], map));

        await Assert.That(joined.Facts.Count).IsEqualTo(1);
        var narrowing = joined.Facts.Single();
        await Assert.That(narrowing.Local.Origin.Identity).IsEqualTo("Ns.Type.ScaleNarrow");
        await Assert.That(narrowing.Dimension).IsEqualTo(ContractFieldDimension.LengthPrecisionScale);
        await Assert.That(narrowing.Kind).IsEqualTo(ContractFieldDifferenceKind.LengthNarrowing);
        await Assert.That(narrowing.Span).IsEqualTo(CSharpSpan(2));
        var coverage = joined.Coverage.Single();
        await Assert.That(coverage.Construct).IsEqualTo("contract-property");
        await Assert.That(coverage.Code).IsEqualTo("length-unknown");
        await Assert.That(coverage.Span).IsEqualTo(CSharpSpan(1));
        await Assert.That(coverage.Member).IsEqualTo("Ns.Type.MissingScale");
        await Assert.That(joined.Coverage.Any(static entry => entry.Span == CSharpSpan(3))).IsFalse();
    }

    [Test]
    public async Task Join_IntegralAgainstOracleNumber_ScaleDrivesTypeLossy_ZeroAndUndeclaredStaySame() {
        var consumer = Result(Package("csharp", documents: "src/T.cs"), [
            PropertyFact("Ns.Type.IntegralScaled", CSharp("Int32", ContractScalarFamily.Integer), null,
                ContractNullability.NotNull, 1),
            PropertyFact("Ns.Type.IntegralZeroScale", CSharp("Int64", ContractScalarFamily.Integer), null,
                ContractNullability.NotNull, 2),
            PropertyFact("Ns.Type.IntegralUndeclared", CSharp("Int32", ContractScalarFamily.Integer), null,
                ContractNullability.NotNull, 3),
            PropertyFact("Ns.Type.DecimalAgree", CSharp("Decimal", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 2), ContractNullability.NotNull, 4),
            PropertyFact("Ns.Type.DecimalWiden", CSharp("Decimal", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 0), ContractNullability.NotNull, 5),
        ]);
        var provider = Result(Package("plsql", documents: "src/P.sql"), [
            ColumnFact("T", "INTEGRALSCALED", Oracle("NUMBER", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 2)),
            ColumnFact("T", "INTEGRALZEROSCALE", Oracle("NUMBER", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 0)),
            ColumnFact("T", "INTEGRALUNDECLARED", Oracle("NUMBER", ContractScalarFamily.Decimal)),
            ColumnFact("T", "DECIMALAGREE", Oracle("NUMBER", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 2)),
            ColumnFact("T", "DECIMALWIDEN", Oracle("NUMBER", ContractScalarFamily.Decimal),
                new ContractBounds(Precision: 10, Scale: 2)),
        ]);
        var map = DataContractMap.Parse(MapJson(
            ContractEntry("Ns.Type.IntegralScaled", "odpt.t.integralscaled"),
            ContractEntry("Ns.Type.IntegralZeroScale", "odpt.t.integralzeroscale"),
            ContractEntry("Ns.Type.IntegralUndeclared", "odpt.t.integralundeclared"),
            ContractEntry("Ns.Type.DecimalAgree", "odpt.t.decimalagree"),
            ContractEntry("Ns.Type.DecimalWiden", "odpt.t.decimalwiden")));

        var joined = DataContractJoin.Join(new DataContractJoinRequest(consumer, [provider], map));

        await Assert.That(joined.Facts.Select(static fact => (
                fact.Local.Origin.Identity, fact.Dimension, fact.Kind, fact.Code, fact.Site, fact.Category,
                fact.Severity, fact.Message.Contains("Ns.Type.IntegralScaled", StringComparison.Ordinal)))
            .SequenceEqual([
                ("Ns.Type.IntegralScaled", ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeLossy,
                    "DCT0001", "csharp.oracle", "csharp.oracle.type", DataContractSeverity.Information, true),
                ("Ns.Type.DecimalWiden", ContractFieldDimension.LengthPrecisionScale,
                    ContractFieldDifferenceKind.LengthWidening, "DCT0002", "csharp.oracle", "csharp.oracle.length",
                    DataContractSeverity.Hint, false),
            ])).IsTrue();
        var coverage = joined.Coverage.Select(static entry => (
            entry.Construct, entry.Code, entry.Span, entry.Member)).ToList();
        await Assert.That(coverage.SequenceEqual([
            ("contract-property", "length-unknown", CSharpSpan(1), "Ns.Type.IntegralScaled"),
            ("contract-property", "length-unknown", CSharpSpan(2), "Ns.Type.IntegralZeroScale"),
        ])).IsTrue().Because("CLR capacities stay unknown; a declared precision on the Oracle side leaves local length unknown");
    }

    [Test]
    public async Task Join_GenericContainingTypeProperty_IsUnsupportedCoverageNotSilentUnmapped() {
        var consumer = Result(Package("csharp", documents: "src/T.cs"), [
            PropertyFact("Box<T>.Count", CSharp("Int32", ContractScalarFamily.Integer), null,
                ContractNullability.NotNull, 1, supported: false, gapCode: "generic-containing-type"),
            PropertyFact("Ns.Type.Id", CSharp("Int64", ContractScalarFamily.Integer), null,
                ContractNullability.NotNull, 2),
            PropertyFact("Ns.Type.Unsupported", CSharp("Other", ContractScalarFamily.Other), null,
                ContractNullability.NotNull, 3, supported: false, gapCode: "unsupported-csharp-type"),
        ]);
        var provider = Result(Package("plsql", documents: "src/P.sql"), [
            ColumnFact("T", "ID", Oracle("NUMBER", ContractScalarFamily.Decimal)),
        ]);
        var map = DataContractMap.Parse(MapJson(ContractEntry("Ns.Type.Id", "odpt.t.id")));

        var joined = DataContractJoin.Join(new DataContractJoinRequest(consumer, [provider], map));

        await Assert.That(joined.Facts).IsEmpty();
        await Assert.That(joined.Coverage.Select(static entry => (
                entry.Construct, entry.Code, entry.Span, entry.Member)).SequenceEqual([
            ("contract-property", "generic-containing-type", CSharpSpan(1), "Box<T>.Count"),
            ("contract-property", "unmapped-property", CSharpSpan(3), "Ns.Type.Unsupported"),
        ])).IsTrue().Because("only the generic identity ledgers its gap; other unmapped properties stay unmapped-property");
        await Assert.That(joined.SearchedMembers.Select(static member => (member.Document, member.Member)).SequenceEqual([
            ("src/T.cs", "Box<T>.Count"),
            ("src/T.cs", "Ns.Type.Id"),
            ("src/T.cs", "Ns.Type.Unsupported"),
        ])).IsTrue();
    }

    [Test]
    public async Task Join_TargetRoleMismatch_IsNotPairedAndBecomesCoverage() {
        var idColumn = new ContractColumnRef("ODPT", "T", "ID");
        var consumer = Result(Package("csharp", documents: "src/T.cs"), [
            PropertyFact("Ns.Type.ColumnToPlsql", CSharp("Decimal", ContractScalarFamily.Decimal), null,
                ContractNullability.NotNull, 1),
            PropertyFact("Ns.Type.PlsqlToColumn", CSharp("Decimal", ContractScalarFamily.Decimal), null,
                ContractNullability.NotNull, 2),
            PropertyFact("Ns.Type.ColumnMapped", CSharp("Decimal", ContractScalarFamily.Decimal), null,
                ContractNullability.NotNull, 3),
        ]);
        var provider = Result(Package("plsql", documents: "src/P.sql"), [
            ColumnFact("T", "ID", Oracle("NUMBER", ContractScalarFamily.Decimal)),
            FieldFact(Anchored("PKG.PROC.V", "V", Oracle("NUMBER", ContractScalarFamily.Decimal), null,
                ContractNullability.Unknown, idColumn, "ODPT.T.ID", explicitNotNull: false), PlSqlSpan(3), "plsql"),
        ]);
        var map = DataContractMap.Parse(MapJson(
            ContractEntry("Ns.Type.ColumnToPlsql", "pkg.proc.v"),
            ContractEntry("Ns.Type.PlsqlToColumn", null, "odpt.t.id"),
            ContractEntry("Ns.Type.ColumnMapped", "odpt.t.id")));

        var joined = DataContractJoin.Join(new DataContractJoinRequest(
            consumer, [provider], map, SchemaProvided: true));

        await Assert.That(joined.Facts).IsEmpty();
        await Assert.That(joined.Coverage.Count).IsEqualTo(2);
        var columnMismatch = joined.Coverage.Single(static entry => entry.Code == "unknown-target");
        await Assert.That(columnMismatch.Construct).IsEqualTo("contract-map");
        await Assert.That(columnMismatch.Span).IsEqualTo(CSharpSpan(1));
        await Assert.That(columnMismatch.Member).IsEqualTo("Ns.Type.ColumnToPlsql");
        var plsqlMismatch = joined.Coverage.Single(static entry => entry.Code == "unknown-plsql-endpoint");
        await Assert.That(plsqlMismatch.Construct).IsEqualTo("contract-map");
        await Assert.That(plsqlMismatch.Span).IsEqualTo(CSharpSpan(2));
        await Assert.That(plsqlMismatch.Member).IsEqualTo("Ns.Type.PlsqlToColumn");
    }

    [Test]
    public async Task Join_IsDeterministicAcrossRootRevisionAndInputOrder() {
        (IngestResult Consumer, IngestResult[] Providers) Build(string root, string revision, bool reverse) {
            var labelColumn = new ContractColumnRef("ODPT", "T", "LABEL");
            ContractFieldFact[] consumerFields = [
                PropertyFact("Ns.Type.C1", CSharp("String", ContractScalarFamily.Text), null,
                    ContractNullability.NotNull, 1),
                PropertyFact("Ns.Type.Label", CSharp("String", ContractScalarFamily.Text),
                    new ContractBounds(20, ContractLengthUnit.Char), ContractNullability.Nullable, 2),
                PropertyFact("Ns.Type.Other", CSharp("Int32", ContractScalarFamily.Integer), null,
                    ContractNullability.NotNull, 3),
            ];
            ContractFieldFact[] provider1Fields = [
                ColumnFact("T", "C1", Oracle("NUMBER", ContractScalarFamily.Decimal)),
                ColumnFact("T", "LABEL", Oracle("VARCHAR2", ContractScalarFamily.Text),
                    new ContractBounds(20, ContractLengthUnit.Char), ContractNullability.Nullable),
                FieldFact(Anchored("PKG.LBL", "LBL", Oracle("VARCHAR2", ContractScalarFamily.Text),
                    new ContractBounds(30, ContractLengthUnit.Char), ContractNullability.NotNull,
                    labelColumn, "ODPT.T.LABEL", explicitNotNull: true), PlSqlSpan(8), "plsql"),
            ];
            ContractFieldFact[] provider2Fields = [
                ColumnFact("T", "OTHER", Oracle("VARCHAR2", ContractScalarFamily.Text)),
            ];
            if (reverse) {
                Array.Reverse(consumerFields);
                Array.Reverse(provider1Fields);
            }
            var consumer = Result(Package("csharp", root, revision, "src/T.cs"), consumerFields);
            var provider1 = Result(Package("plsql", root + "/prov1", revision + "p", "src/P.sql"), provider1Fields);
            var provider2 = Result(Package("plsql", root + "/prov2", revision + "p", "src/P.sql"), provider2Fields);
            IngestResult[] providers = reverse ? [provider2, provider1] : [provider1, provider2];
            return (consumer, providers);
        }

        const string mapJson = """
            {"version":1,"contracts":[
            {"csharp":"Ns.Type.C1","column":"odpt.t.c1"},
            {"csharp":"Ns.Type.Label","column":"odpt.t.label"},
            {"csharp":"Ns.Type.Other","column":"odpt.t.other"}]}
            """;
        var (consumerA, providersA) = Build("/root/a", "r1", reverse: false);
        var (consumerB, providersB) = Build("/other/b", "r2", reverse: true);
        var map = DataContractMap.Parse(mapJson);
        var first = DataContractJoin.Join(new DataContractJoinRequest(consumerA, providersA, map));
        var second = DataContractJoin.Join(new DataContractJoinRequest(consumerB, providersB, map));

        await Assert.That(first.Facts.Count).IsGreaterThan(2);
        await Assert.That(second.Facts.Select(static fact => (
                fact.Id, fact.Dimension, fact.Kind, fact.Site, fact.Category, fact.Severity, fact.Code,
                fact.Local.Origin.Identity, fact.Remote.Origin.Identity, fact.Occurrence))
            .SequenceEqual(first.Facts.Select(static fact => (
                fact.Id, fact.Dimension, fact.Kind, fact.Site, fact.Category, fact.Severity, fact.Code,
                fact.Local.Origin.Identity, fact.Remote.Origin.Identity, fact.Occurrence)))).IsTrue();
        await Assert.That(second.Findings.Select(static finding => finding.Id)
            .SequenceEqual(first.Findings.Select(static finding => finding.Id))).IsTrue();
        await Assert.That(second.Coverage.SequenceEqual(first.Coverage)).IsTrue();

        var mergedA = Result(Package("csharp", "/root/a", "r1", "src/T.cs"),
            dataContracts: first.Facts, findings: first.Findings);
        var mergedB = Result(Package("csharp", "/other/b", "r2", "src/T.cs"),
            dataContracts: second.Facts, findings: second.Findings);
        await Assert.That(mergedA.DataContracts.Count).IsEqualTo(first.Facts.Count);
        await Assert.That(mergedB.DataContracts.Select(static fact => fact.Id)
            .SequenceEqual(mergedA.DataContracts.Select(static fact => fact.Id))).IsTrue();
        await Assert.That(mergedB.Findings.Select(static finding => finding.Id)
            .SequenceEqual(mergedA.Findings.Select(static finding => finding.Id))).IsTrue();
        await Assert.That(mergedA.DataContracts.Select(static fact => fact.Occurrence).All(static value => value == 0)).IsTrue();
    }
}
