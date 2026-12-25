using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Interpretation.Contracts;
using Poly.Introspection;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Interpretation.Contracts;

public class ContractFieldModelTests {
    private static ContractField Field(
        string identity,
        string name = "Value",
        ContractScalarFamily family = ContractScalarFamily.Text,
        string typeName = "String",
        ContractBounds? bounds = null,
        ContractNullability nullability = ContractNullability.Unknown,
        ContractFieldRole role = ContractFieldRole.Property) =>
        new(
            name,
            new ContractScalar("poly", typeName, family),
            bounds ?? new ContractBounds(),
            nullability,
            new ContractFieldOrigin(role, identity));

    private sealed class FakeCompatibility(Func<ContractScalar, ContractScalar, ContractTypeVerdict> compare)
        : IContractTypeCompatibility {
        public ContractTypeVerdict Compare(ContractScalar local, ContractScalar remote) => compare(local, remote);
    }

    private static readonly IContractTypeCompatibility Same =
        new FakeCompatibility((_, _) => ContractTypeVerdict.Same);

    // ── Validation ───────────────────────────────────────────────

    [Test]
    public async Task Model_ValidatesRequiredValuesEnumsAndBounds() {
        await Assert.That(() => new ContractColumnRef(" ", "T", "C")).Throws<ArgumentException>();
        await Assert.That(() => new ContractColumnRef(null, "", "C")).Throws<ArgumentException>();
        await Assert.That(() => new ContractColumnRef(null, "T", " ")).Throws<ArgumentException>();

        await Assert.That(() => new ContractScalar(" ", "String", ContractScalarFamily.Text))
            .Throws<ArgumentException>();
        await Assert.That(() => new ContractScalar("csharp", "", ContractScalarFamily.Text))
            .Throws<ArgumentException>();
        await Assert.That(() => new ContractScalar("csharp", "String", (ContractScalarFamily)99))
            .Throws<ArgumentOutOfRangeException>();

        await Assert.That(() => new ContractBounds(Length: 0, Unit: ContractLengthUnit.Char))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new ContractBounds(Length: -1, Unit: ContractLengthUnit.Byte))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new ContractBounds(Precision: 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new ContractBounds(Scale: -85)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new ContractBounds(Scale: 128)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new ContractBounds(Unit: ContractLengthUnit.Byte)).Throws<ArgumentException>();
        await Assert.That(() => new ContractBounds(Length: 10)).Throws<ArgumentException>();
        await Assert.That(() => new ContractBounds(Length: 10, Unit: (ContractLengthUnit)99))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new ContractBounds(Length: 10, Unit: ContractLengthUnit.Byte).Length)
            .IsEqualTo(10);
        await Assert.That(() => new ContractBounds(Precision: 10, Scale: -84).Scale).IsEqualTo(-84);

        await Assert.That(() => new ContractFieldOrigin((ContractFieldRole)99, "x"))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new ContractFieldOrigin(ContractFieldRole.Property, " "))
            .Throws<ArgumentException>();
        await Assert.That(() => new ContractFieldOrigin(ContractFieldRole.Property, "x", Container: " "))
            .Throws<ArgumentException>();
        await Assert.That(() => new ContractFieldOrigin(ContractFieldRole.Property, "x", AnchorReference: " "))
            .Throws<ArgumentException>();

        var scalar = new ContractScalar("poly", "String", ContractScalarFamily.Text);
        var bounds = new ContractBounds();
        var origin = new ContractFieldOrigin(ContractFieldRole.Property, "x");
        await Assert.That(() => new ContractField(" ", scalar, bounds, ContractNullability.Unknown, origin))
            .Throws<ArgumentException>();
        await Assert.That(() => new ContractField("x", null!, bounds, ContractNullability.Unknown, origin))
            .Throws<ArgumentNullException>();
        await Assert.That(() => new ContractField("x", scalar, null!, ContractNullability.Unknown, origin))
            .Throws<ArgumentNullException>();
        await Assert.That(() => new ContractField("x", scalar, bounds, (ContractNullability)99, origin))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new ContractField("x", scalar, bounds, ContractNullability.NotNull, null!))
            .Throws<ArgumentNullException>();

        await Assert.That(() => new ContractFieldMap("", "Local")).Throws<ArgumentException>();
        await Assert.That(() => new ContractFieldMap("Remote", " ")).Throws<ArgumentException>();
        await Assert.That(new ContractFieldMap("Remote", "Local").LocalFieldName).IsEqualTo("Local");
        var map = new ContractFieldMap("Remote", "Local");
        await Assert.That(() => map with { RemoteFieldName = "" }).Throws<ArgumentException>();
        await Assert.That(() => map with { RemoteFieldName = " " }).Throws<ArgumentException>();
        await Assert.That(() => map with { LocalFieldName = "" }).Throws<ArgumentException>();
        await Assert.That(() => map with { LocalFieldName = " " }).Throws<ArgumentException>();
        var (remoteName, localName) = map with { RemoteFieldName = "Other" };
        await Assert.That((remoteName, localName)).IsEqualTo(("Other", "Local"));
        await Assert.That(map == new ContractFieldMap("Remote", "Local")).IsTrue();
        await Assert.That(map.Equals(new ContractFieldMap("Remote", "Other"))).IsFalse();

        await Assert.That(() => new ContractFieldDifference((ContractFieldDimension)99, ContractFieldDifferenceKind.TypeWidening))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new ContractFieldDifference(ContractFieldDimension.Type, (ContractFieldDifferenceKind)99))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Metadata_ValidatesRequiredValues() {
        var field = Field("local.A");
        var node = new Constant(1);
        await Assert.That(() => new ContractFieldMetadata(null!, null, field, true))
            .Throws<ArgumentNullException>();
        await Assert.That(() => new ContractFieldMetadata(node, " ", field, true))
            .Throws<ArgumentException>();
        await Assert.That(() => new ContractFieldMetadata(node, null, null!, true))
            .Throws<ArgumentNullException>();
        await Assert.That(() => new ContractFieldMetadata(node, null, field, true, " "))
            .Throws<ArgumentException>();
        await Assert.That(() => new ContractFieldCatalogMetadata(null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => new ContractFieldCatalogMetadata([null!]))
            .Throws<ArgumentException>();
    }

    // ── Join ─────────────────────────────────────────────────────

    [Test]
    public async Task Join_ResolvesByExactIdentityAndOrdersPairs() {
        var localA = Field("L.A", name: "SharedName");
        var localB = Field("L.B", name: "Other");
        var remoteX = Field("R.X", name: "SharedName", role: ContractFieldRole.Column);
        var remoteY = Field("R.Y", name: "RemoteY", role: ContractFieldRole.Column);
        var maps = new[] {
            new ContractFieldMap("R.Y", "L.B"),
            new ContractFieldMap("R.X", "L.A"),
            new ContractFieldMap("SharedName", "SharedName"),
        };

        var result = ContractFieldJoin.Join(maps, [localB, localA], [remoteY, remoteX]);

        await Assert.That(result.Pairs.Select(static pair =>
            (pair.Local.Origin.Identity, pair.Remote.Origin.Identity, pair.Map.RemoteFieldName, pair.Map.LocalFieldName))
            .SequenceEqual([
                ("L.A", "R.X", "R.X", "L.A"),
                ("L.B", "R.Y", "R.Y", "L.B"),
            ])).IsTrue();
        await Assert.That(result.Errors.Select(static error => error.Kind).SequenceEqual([
            ContractFieldJoinErrorKind.UnknownLocal,
            ContractFieldJoinErrorKind.UnknownRemote,
        ])).IsTrue();
    }

    [Test]
    public async Task Join_AllowsDistinctMapsSharingLocalOrRemote() {
        var localA = Field("L.A");
        var localB = Field("L.B");
        var remoteX = Field("R.X", role: ContractFieldRole.Column);
        var remoteY = Field("R.Y", role: ContractFieldRole.Column);
        var maps = new[] {
            new ContractFieldMap("R.Y", "L.A"),
            new ContractFieldMap("R.X", "L.A"),
            new ContractFieldMap("R.X", "L.B"),
        };

        var result = ContractFieldJoin.Join(maps, [localA, localB], [remoteX, remoteY]);

        await Assert.That(result.Pairs.Select(static pair =>
            (pair.Local.Origin.Identity, pair.Remote.Origin.Identity)).SequenceEqual([
                ("L.A", "R.X"),
                ("L.A", "R.Y"),
                ("L.B", "R.X"),
            ])).IsTrue();
        await Assert.That(result.Errors).IsEmpty();
    }

    [Test]
    public async Task Join_ReportsUnknownAmbiguousAndDuplicateErrorsInOrder() {
        var localA = Field("L.A");
        var localOnly = Field("L.ONLY");
        var localDupA = Field("L.DUP", name: "D1");
        var localDupB = Field("L.DUP", name: "D2");
        var remoteX = Field("R.X", role: ContractFieldRole.Column);
        var remoteDupA = Field("R.DUP", name: "D1", role: ContractFieldRole.Column);
        var remoteDupB = Field("R.DUP", name: "D2", role: ContractFieldRole.Column);
        var maps = new[] {
            new ContractFieldMap("R.X", "L.DUP"),
            new ContractFieldMap("R.DUP", "L.A"),
            new ContractFieldMap("R.X", "L.Z"),
            new ContractFieldMap("R.X", "L.MISSING"),
            new ContractFieldMap("R.MISSING", "L.A"),
            new ContractFieldMap("R.X", "L.ONLY"),
            new ContractFieldMap("R.X", "L.ONLY"),
        };

        var result = ContractFieldJoin.Join(
            maps,
            [localA, localOnly, localDupA, localDupB],
            [remoteX, remoteDupA, remoteDupB]);

        await Assert.That(result.Pairs).IsEmpty();
        await Assert.That(result.Errors.Select(static error => error.Kind).SequenceEqual([
            ContractFieldJoinErrorKind.UnknownLocal,
            ContractFieldJoinErrorKind.UnknownLocal,
            ContractFieldJoinErrorKind.UnknownRemote,
            ContractFieldJoinErrorKind.AmbiguousLocal,
            ContractFieldJoinErrorKind.AmbiguousRemote,
            ContractFieldJoinErrorKind.DuplicateMap,
        ])).IsTrue();
        await Assert.That(result.Errors[0].Map.LocalFieldName).IsEqualTo("L.MISSING");
        await Assert.That(result.Errors[1].Map.LocalFieldName).IsEqualTo("L.Z");
        await Assert.That(result.Errors[^1].Map.LocalFieldName).IsEqualTo("L.ONLY");
    }

    // ── Comparer ─────────────────────────────────────────────────

    [Test]
    public async Task Compare_MapsTypeVerdictsAndSkipsBoundsForUnknownOrCrossFamily() {
        var local = Field("L");
        var remote = Field("R");
        (ContractTypeVerdict Verdict, ContractFieldDifferenceKind? Expected)[] cases = [
            (ContractTypeVerdict.Unknown, null),
            (ContractTypeVerdict.Same, null),
            (ContractTypeVerdict.Widening, ContractFieldDifferenceKind.TypeWidening),
            (ContractTypeVerdict.Narrowing, ContractFieldDifferenceKind.TypeNarrowing),
            (ContractTypeVerdict.Lossy, ContractFieldDifferenceKind.TypeLossy),
            (ContractTypeVerdict.CrossFamily, ContractFieldDifferenceKind.TypeCrossFamily),
        ];
        foreach (var (verdict, expected) in cases) {
            var compatibility = new FakeCompatibility((_, _) => verdict);
            var differences = ContractFieldComparer.Compare(local, remote, compatibility);
            if (expected is null) {
                await Assert.That(differences).IsEmpty();
            }
            else {
                await Assert.That(differences.Single()).IsEqualTo(
                    new ContractFieldDifference(ContractFieldDimension.Type, expected.Value));
            }
        }

        var boundedLocal = Field("L", bounds: new ContractBounds(Length: 10, Unit: ContractLengthUnit.Char));
        var boundedRemote = Field("R", bounds: new ContractBounds(Length: 20, Unit: ContractLengthUnit.Char));
        foreach (var verdict in new[] { ContractTypeVerdict.Unknown, ContractTypeVerdict.CrossFamily }) {
            var differences = ContractFieldComparer.Compare(
                boundedLocal, boundedRemote, new FakeCompatibility((_, _) => verdict));
            await Assert.That(differences.Any(static difference =>
                difference.Dimension == ContractFieldDimension.LengthPrecisionScale)).IsFalse()
                .Because($"length must be skipped for verdict {verdict}");
            if (verdict == ContractTypeVerdict.Unknown)
                await Assert.That(differences).IsEmpty();
            else
                await Assert.That(differences.Single().Kind)
                    .IsEqualTo(ContractFieldDifferenceKind.TypeCrossFamily);
        }
    }

    [Test]
    public async Task Compare_TextAndBinaryBounds() {
        static ContractBounds B(int? length = null, ContractLengthUnit unit = ContractLengthUnit.None) =>
            new(length, unit);

        var cases = new (ContractBounds Local, ContractBounds Remote, ContractFieldDifferenceKind? Expected)[] {
            (B(50, ContractLengthUnit.Char), B(100, ContractLengthUnit.Char), ContractFieldDifferenceKind.LengthWidening),
            (B(100, ContractLengthUnit.Char), B(50, ContractLengthUnit.Char), ContractFieldDifferenceKind.LengthNarrowing),
            (B(50, ContractLengthUnit.Char), B(50, ContractLengthUnit.Byte), ContractFieldDifferenceKind.LengthUnitMismatch),
            (B(50, ContractLengthUnit.Char), B(), ContractFieldDifferenceKind.LengthWidening),
            (B(), B(50, ContractLengthUnit.Char), null),
            (B(50, ContractLengthUnit.Char), B(50, ContractLengthUnit.Char), null),
        };
        foreach (var family in new[] { ContractScalarFamily.Text, ContractScalarFamily.Binary }) {
            foreach (var (localBounds, remoteBounds, expected) in cases) {
                var local = Field("L", family: family, bounds: localBounds);
                var remote = Field("R", family: family, bounds: remoteBounds);
                var differences = ContractFieldComparer.Compare(local, remote, Same);
                if (expected is null)
                    await Assert.That(differences).IsEmpty().Because($"{family} {localBounds} vs {remoteBounds}");
                else
                    await Assert.That(differences.Single().Kind).IsEqualTo(expected.Value)
                        .Because($"{family} {localBounds} vs {remoteBounds}");
            }
        }
    }

    [Test]
    public async Task Compare_NumericBounds() {
        static ContractBounds B(int? precision = null, int? scale = null) => new(Precision: precision, Scale: scale);

        var cases = new (ContractBounds Local, ContractBounds Remote, ContractFieldDifferenceKind? Expected)[] {
            (B(12, 2), B(10, 2), ContractFieldDifferenceKind.LengthNarrowing),
            (B(8, 2), B(10, 2), ContractFieldDifferenceKind.LengthWidening),
            (B(10, 4), B(10, 2), ContractFieldDifferenceKind.LengthNarrowing),
            (B(10, 0), B(10, 2), ContractFieldDifferenceKind.LengthWidening),
            (B(8, 4), B(10, 2), ContractFieldDifferenceKind.LengthNarrowing),
            (B(10, 2), B(10), null),
            (B(10, 2), B(), ContractFieldDifferenceKind.LengthWidening),
            (B(), B(10, 2), null),
            (B(10, 2), B(10, 2), null),
        };
        foreach (var family in new[] {
                     ContractScalarFamily.Integer, ContractScalarFamily.Decimal, ContractScalarFamily.Float,
                 }) {
            foreach (var (localBounds, remoteBounds, expected) in cases) {
                var local = Field("L", family: family, bounds: localBounds);
                var remote = Field("R", family: family, bounds: remoteBounds);
                var differences = ContractFieldComparer.Compare(local, remote, Same);
                if (expected is null)
                    await Assert.That(differences).IsEmpty().Because($"{family} {localBounds} vs {remoteBounds}");
                else
                    await Assert.That(differences.Single().Kind).IsEqualTo(expected.Value)
                        .Because($"{family} {localBounds} vs {remoteBounds}");
            }
        }
    }

    [Test]
    public async Task Compare_NullabilityAndDimensionOrder() {
        var contradiction = ContractFieldComparer.Compare(
            Field("L", nullability: ContractNullability.Nullable),
            Field("R", nullability: ContractNullability.NotNull),
            Same);
        await Assert.That(contradiction.Single()).IsEqualTo(new ContractFieldDifference(
            ContractFieldDimension.Nullability, ContractFieldDifferenceKind.NullabilityContradiction));

        var annotationOnly = ContractFieldComparer.Compare(
            Field("L", nullability: ContractNullability.NotNull),
            Field("R", nullability: ContractNullability.Nullable),
            Same);
        await Assert.That(annotationOnly.Single()).IsEqualTo(new ContractFieldDifference(
            ContractFieldDimension.Nullability, ContractFieldDifferenceKind.NullabilityAnnotationOnly));

        var unknown = ContractFieldComparer.Compare(
            Field("L", nullability: ContractNullability.Unknown),
            Field("R", nullability: ContractNullability.NotNull),
            Same);
        await Assert.That(unknown).IsEmpty();

        var skipped = ContractFieldComparer.Compare(
            Field("L", nullability: ContractNullability.Nullable),
            Field("R", nullability: ContractNullability.NotNull),
            Same,
            compareNullability: false);
        await Assert.That(skipped).IsEmpty();

        var local = Field("L",
            family: ContractScalarFamily.Text,
            typeName: "String",
            bounds: new ContractBounds(Length: 50, Unit: ContractLengthUnit.Char),
            nullability: ContractNullability.Nullable);
        var remote = Field("R",
            family: ContractScalarFamily.Text,
            typeName: "String",
            bounds: new ContractBounds(Length: 100, Unit: ContractLengthUnit.Char),
            nullability: ContractNullability.NotNull);
        var ordered = ContractFieldComparer.Compare(
            local, remote, new FakeCompatibility((_, _) => ContractTypeVerdict.Narrowing));
        await Assert.That(ordered.SequenceEqual([
            new ContractFieldDifference(ContractFieldDimension.Type, ContractFieldDifferenceKind.TypeNarrowing),
            new ContractFieldDifference(
                ContractFieldDimension.LengthPrecisionScale, ContractFieldDifferenceKind.LengthWidening),
            new ContractFieldDifference(
                ContractFieldDimension.Nullability, ContractFieldDifferenceKind.NullabilityContradiction),
        ])).IsTrue();
        await Assert.That(ordered.Count(static difference =>
            difference.Dimension == ContractFieldDimension.Type)).IsEqualTo(1);
        await Assert.That(ordered.Count(static difference =>
            difference.Dimension == ContractFieldDimension.LengthPrecisionScale)).IsEqualTo(1);
        await Assert.That(ordered.Count(static difference =>
            difference.Dimension == ContractFieldDimension.Nullability)).IsEqualTo(1);
    }

    [Test]
    public async Task ComparePercentType_ComparesTypeAndBoundsButNeverNullability() {
        var local = Field("L",
            bounds: new ContractBounds(Length: 20, Unit: ContractLengthUnit.Char),
            nullability: ContractNullability.Nullable);
        var column = Field("R",
            bounds: new ContractBounds(Length: 20, Unit: ContractLengthUnit.Char),
            nullability: ContractNullability.NotNull,
            role: ContractFieldRole.Column);
        await Assert.That(ContractFieldComparer.ComparePercentType(local, column)).IsNull();

        var differentBounds = Field("R",
            bounds: new ContractBounds(Length: 21, Unit: ContractLengthUnit.Char),
            nullability: ContractNullability.NotNull,
            role: ContractFieldRole.Column);
        await Assert.That(ContractFieldComparer.ComparePercentType(local, differentBounds)).IsEqualTo(
            new ContractFieldDifference(
                ContractFieldDimension.PercentType, ContractFieldDifferenceKind.PercentTypeMismatch));

        var differentName = new ContractField(
            "Value",
            new ContractScalar("poly", "OtherType", ContractScalarFamily.Text),
            column.Bounds,
            column.Nullability,
            column.Origin);
        await Assert.That(ContractFieldComparer.ComparePercentType(local, differentName)).IsNotNull();

        var differentFamily = new ContractField(
            "Value",
            new ContractScalar("poly", "String", ContractScalarFamily.Binary),
            column.Bounds,
            column.Nullability,
            column.Origin);
        await Assert.That(ContractFieldComparer.ComparePercentType(local, differentFamily)).IsNotNull();

        var differentSystem = new ContractField(
            "Value",
            new ContractScalar("oracle", "String", ContractScalarFamily.Text),
            column.Bounds,
            column.Nullability,
            column.Origin);
        await Assert.That(ContractFieldComparer.ComparePercentType(local, differentSystem)).IsNotNull();
    }

    // ── Shared analysis pass ─────────────────────────────────────

    private sealed class FakeContractRules(Func<Node, ContractFieldMetadata?> field) : IContractFieldRules {
        public string Language => "test";
        public ContractFieldMetadata? Field(AnalysisContext context, Node node) => field(node);
    }

    private sealed class PresetMetadataAnalyzer(Node node, ContractFieldMetadata metadata) : INodeAnalyzer {
        public string PassName => "PresetContractFieldMetadata";
        public void Analyze(AnalysisContext context, Node root) => context.SetMetadata(node, metadata);
    }

    [Test]
    public async Task ContractFieldAnalysis_NoRulePublishesEmptyCatalog() {
        var system = new TestTypeSystem();
        var tree = new Block(new Constant(1));
        var analysis = new AnalyzerBuilder()
            .UseContractFieldAnalysis()
            .Build()
            .Analyze(tree, settings: AnalysisSettings.Default.With<ITypeSystem>(system));

        await Assert.That(analysis.GetContractFields()).IsEmpty();
        await Assert.That(analysis.GetModuleMetadata<ContractFieldCatalogMetadata>()).IsNotNull();
        await Assert.That(analysis.GetContractFieldMetadata(tree)).IsNull();
    }

    [Test]
    public async Task ContractFieldAnalysis_WalksOnceCollectsMetadataAndDoesNotOverwrite() {
        var first = new Constant(1);
        var second = new Constant(2);
        var tree = new Block(first, second);
        var preset = new ContractFieldMetadata(first, "docs/a.cs", Field("preset.A"), Supported: true);
        var firstFromRule = new ContractFieldMetadata(first, "docs/a.cs", Field("rule.A"), Supported: true);
        var secondFromRule = new ContractFieldMetadata(
            second, "docs/a.cs", Field("rule.B"), Supported: false, GapCode: "gap");
        var seen = new List<Node>();
        var system = new TestTypeSystem();
        system.Rules.Add<IContractFieldRules>(new FakeContractRules(node => {
            seen.Add(node);
            return node == first ? firstFromRule : node == second ? secondFromRule : null;
        }));

        var analysis = new AnalyzerBuilder()
            .AddAnalyzer(new PresetMetadataAnalyzer(first, preset))
            .UseContractFieldAnalysis()
            .Build()
            .Analyze(tree, settings: AnalysisSettings.Default.With<ITypeSystem>(system));

        await Assert.That(seen.Count).IsEqualTo(3);
        await Assert.That(seen[0]).IsSameReferenceAs(tree);
        await Assert.That(analysis.GetMetadata<ContractFieldMetadata>(first)).IsSameReferenceAs(preset);
        await Assert.That(analysis.GetContractFieldMetadata(second)).IsSameReferenceAs(secondFromRule);
        await Assert.That(analysis.GetContractFieldMetadata(tree)).IsNull();
        await Assert.That(analysis.GetContractFields().Count).IsEqualTo(2);
        await Assert.That(analysis.GetContractFields()[0].Field.Origin.Identity).IsEqualTo("rule.A");
        await Assert.That(analysis.GetContractFields()[1].Supported).IsFalse();
        await Assert.That(analysis.GetContractFields()[1].GapCode).IsEqualTo("gap");
    }

    [Test]
    public async Task SharedPackageAnalysis_RegistersContractFieldAnalysis() {
        var node = new Constant(1);
        var field = new ContractFieldMetadata(node, null, Field("shared.A"), Supported: true);
        var system = new TestTypeSystem();
        system.Rules.Add<IContractFieldRules>(new FakeContractRules(candidate =>
            ReferenceEquals(candidate, node) ? field : null));

        var analysis = SharedPackageAnalysis.Analyze(new Block(node), system);

        await Assert.That(analysis.GetContractFields().Single()).IsSameReferenceAs(field);
        await Assert.That(analysis.GetContractFieldMetadata(node)).IsSameReferenceAs(field);
    }
}
