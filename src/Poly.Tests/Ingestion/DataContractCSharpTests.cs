using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Interpretation.Contracts;

namespace Poly.Tests.Ingestion;

public class DataContractCSharpTests {
    private const string Attributes = """
        [System.AttributeUsage(System.AttributeTargets.Property, AllowMultiple = true)]
        public sealed class MaxLengthAttribute : System.Attribute {
            public MaxLengthAttribute() { }
            public MaxLengthAttribute(int length) { Length = length; }
            public MaxLengthAttribute(string value) { }
            public int Length;
        }
        [System.AttributeUsage(System.AttributeTargets.Property, AllowMultiple = true)]
        public sealed class StringLengthAttribute : System.Attribute {
            public StringLengthAttribute() { }
            public StringLengthAttribute(int maximumLength) { MaximumLength = maximumLength; }
            public int MaximumLength;
            public int MinimumLength;
        }
        [System.AttributeUsage(System.AttributeTargets.Property, AllowMultiple = true)]
        public sealed class PrecisionAttribute : System.Attribute {
            public PrecisionAttribute() { }
            public PrecisionAttribute(int precision) { Precision = precision; }
            public PrecisionAttribute(int precision, int scale) { Precision = precision; Scale = scale; }
            public int Precision;
            public int Scale;
        }
        [System.AttributeUsage(System.AttributeTargets.Property, AllowMultiple = true)]
        public sealed class ScaleAttribute : System.Attribute {
            public ScaleAttribute() { }
            public ScaleAttribute(int scale) { Scale = scale; }
            public int Scale;
        }
        """;

    private static IngestResult Read(string source, params (string Name, string Value)[] options) {
        using var package = new RoslynPackage(("A.cs", source), ("Attrs.cs", Attributes));
        return package.Ingest(options: options);
    }

    private static IngestResult ReadWithSchema(string source) {
        using var package = new RoslynPackage(("A.cs", source), ("Attrs.cs", Attributes));
        return new RoslynCSharpFrontEnd().Ingest(new SourcePackageRequest(
            "Demo", package.Root, package.Documents, references: RoslynPackage.Core,
            schemaReferences: ["schema/missing.sql"]));
    }

    private static ContractFieldFact Field(IngestResult result, string identity) =>
        result.ContractFields.Single(fact => fact.Field.Origin.Identity == identity);

    private static IReadOnlyList<ContractFieldFact> FieldsOf(IngestResult result, string container) =>
        [.. result.ContractFields.Where(fact => fact.Field.Origin.Container == container)];

    [Test]
    public async Task Scalars_MapCanonicalNamesAndFamilies_AndUnsupportedTypesAreOther() {
        var result = Read("""
            using System;
            using System.Collections.Generic;
            public enum Mode { A, B }
            public struct Point { public int X; }
            public class Types {
                public string Text { get; set; } = "";
                public char Letter { get; set; }
                public bool Flag { get; set; }
                public sbyte S8 { get; set; }
                public byte U8 { get; set; }
                public short S16 { get; set; }
                public ushort U16 { get; set; }
                public int S32 { get; set; }
                public uint U32 { get; set; }
                public long S64 { get; set; }
                public ulong U64 { get; set; }
                public float F32 { get; set; }
                public double F64 { get; set; }
                public decimal Money { get; set; }
                public DateTime When { get; set; }
                public DateTimeOffset WhenOffset { get; set; }
                public TimeSpan Duration { get; set; }
                public Guid Key { get; set; }
                public byte[] Bytes { get; set; } = [];
                public object Any { get; set; } = new();
                public int? MaybeCount { get; set; }
                public Mode Kind { get; set; }
                public Point Where { get; set; }
                public List<int> Items { get; set; } = [];
                public int[] Numbers { get; set; } = [];
            }
            """);

        void Expect(string name, string scalar, ContractScalarFamily family) {
            var fact = Field(result, "Types." + name);
            if (fact.Field.Type != new ContractScalar("csharp", scalar, family))
                throw new Exception($"{name}: got {fact.Field.Type}");
            if (!fact.Supported || fact.GapCode is not null)
                throw new Exception($"{name}: unexpected unsupported {fact.Supported}/{fact.GapCode}");
        }
        Expect("Text", "String", ContractScalarFamily.Text);
        Expect("Letter", "Char", ContractScalarFamily.Text);
        Expect("Flag", "Boolean", ContractScalarFamily.Boolean);
        Expect("S8", "SByte", ContractScalarFamily.Integer);
        Expect("U8", "Byte", ContractScalarFamily.Integer);
        Expect("S16", "Int16", ContractScalarFamily.Integer);
        Expect("U16", "UInt16", ContractScalarFamily.Integer);
        Expect("S32", "Int32", ContractScalarFamily.Integer);
        Expect("U32", "UInt32", ContractScalarFamily.Integer);
        Expect("S64", "Int64", ContractScalarFamily.Integer);
        Expect("U64", "UInt64", ContractScalarFamily.Integer);
        Expect("F32", "Single", ContractScalarFamily.Float);
        Expect("F64", "Double", ContractScalarFamily.Float);
        Expect("Money", "Decimal", ContractScalarFamily.Decimal);
        Expect("When", "DateTime", ContractScalarFamily.Timestamp);
        Expect("WhenOffset", "DateTimeOffset", ContractScalarFamily.TimestampWithTimeZone);
        Expect("Duration", "TimeSpan", ContractScalarFamily.Interval);
        Expect("Key", "Guid", ContractScalarFamily.Guid);
        Expect("Bytes", "Byte[]", ContractScalarFamily.Binary);
        Expect("Any", "Object", ContractScalarFamily.Other);
        Expect("MaybeCount", "Int32", ContractScalarFamily.Integer);

        foreach (var name in new[] { "Kind", "Where", "Items", "Numbers" }) {
            var fact = Field(result, "Types." + name);
            await Assert.That(fact.Field.Type).IsEqualTo(new ContractScalar("csharp", "Other", ContractScalarFamily.Other));
            await Assert.That(fact.Supported).IsFalse();
            await Assert.That(fact.GapCode).IsEqualTo("unsupported-csharp-type");
            await Assert.That(fact.Field.Bounds).IsEqualTo(new ContractBounds());
        }
        await Assert.That(result.Coverage.IsComplete).IsTrue();
    }

    [Test]
    public async Task Nullability_ComesFromDeclaredAnnotations_AndObliviousIsUnknown() {
        var result = Read("""
            using System;
            public class Nrt {
                public string NonNull { get; set; } = "";
                public string? Maybe { get; set; }
                public int Value { get; set; }
                public int? NullableValue { get; set; }
            }
            #nullable disable
            public class Oblivious {
                public string Text { get; set; }
                public int Number { get; set; }
            }
            """);
        await Assert.That(Field(result, "Nrt.NonNull").Field.Nullability).IsEqualTo(ContractNullability.NotNull);
        await Assert.That(Field(result, "Nrt.Maybe").Field.Nullability).IsEqualTo(ContractNullability.Nullable);
        await Assert.That(Field(result, "Nrt.Value").Field.Nullability).IsEqualTo(ContractNullability.NotNull);
        await Assert.That(Field(result, "Nrt.NullableValue").Field.Nullability).IsEqualTo(ContractNullability.Nullable);
        await Assert.That(Field(result, "Oblivious.Text").Field.Nullability).IsEqualTo(ContractNullability.Unknown);
        await Assert.That(Field(result, "Oblivious.Number").Field.Nullability).IsEqualTo(ContractNullability.NotNull);

        var disabled = Read("""
            public class Disabled {
                public string Text { get; set; }
                public int Number { get; set; }
            }
            """, (RoslynCSharpFrontEnd.NullableOption, "disable"));
        await Assert.That(Field(disabled, "Disabled.Text").Field.Nullability).IsEqualTo(ContractNullability.Unknown);
        await Assert.That(Field(disabled, "Disabled.Number").Field.Nullability).IsEqualTo(ContractNullability.NotNull);
    }

    [Test]
    public async Task Attributes_StateBoundsFromRecognizedConstructorOrNamedValues() {
        var result = Read("""
            using System;
            public class Bounds {
                [MaxLength(20)] public string Max { get; set; } = "";
                [StringLength(30, MinimumLength = 2)] public string Str { get; set; } = "";
                [MaxLength(16)] public byte[] Bytes { get; set; } = [];
                [MaxLength(5)] public char Ch { get; set; }
                [MaxLength(Length = 12)] public string Named { get; set; } = "";
                [StringLength(MaximumLength = 14, MinimumLength = 3)] public string NamedStr { get; set; } = "";
                [Precision(10), Scale(2)] public decimal Dec { get; set; }
                [Precision(10, 2)] public decimal Pair { get; set; }
                [Precision(15)] public decimal PrecisionOnly { get; set; }
                [Precision(Precision = 16, Scale = 4)] public decimal NamedPair { get; set; }
                [Precision(Precision = 18), Scale(Scale = -3)] public decimal NamedDec { get; set; }
                [Precision(10, 2), Scale(2)] public decimal PairAndScaleAgree { get; set; }
                [MaxLength(7), StringLength(7)] public string Agree { get; set; } = "";
                [MaxLength(8), MaxLength(8)] public string RepeatAgree { get; set; } = "";
                [MaxLength(5, Length = 5)] public string CtorAndNamedAgree { get; set; } = "";
                [Precision(1), Scale(-84)] public decimal LowScale { get; set; }
                [Scale(127)] public decimal HighScale { get; set; }
                [Scale(0)] public decimal ZeroScale { get; set; }
            }
            """);

        void Expect(string name, ContractBounds bounds) {
            var fact = Field(result, "Bounds." + name);
            if (fact.Field.Bounds != bounds)
                throw new Exception($"{name}: got {fact.Field.Bounds}");
            if (!fact.Supported || fact.GapCode is not null)
                throw new Exception($"{name}: unexpected unsupported {fact.Supported}/{fact.GapCode}");
        }
        Expect("Max", new ContractBounds(20, ContractLengthUnit.Char));
        Expect("Str", new ContractBounds(30, ContractLengthUnit.Char));
        Expect("Bytes", new ContractBounds(16, ContractLengthUnit.Byte));
        Expect("Ch", new ContractBounds(5, ContractLengthUnit.Char));
        Expect("Named", new ContractBounds(12, ContractLengthUnit.Char));
        Expect("NamedStr", new ContractBounds(14, ContractLengthUnit.Char));
        Expect("Dec", new ContractBounds(Precision: 10, Scale: 2));
        Expect("Pair", new ContractBounds(Precision: 10, Scale: 2));
        Expect("PrecisionOnly", new ContractBounds(Precision: 15));
        Expect("NamedPair", new ContractBounds(Precision: 16, Scale: 4));
        Expect("NamedDec", new ContractBounds(Precision: 18, Scale: -3));
        Expect("PairAndScaleAgree", new ContractBounds(Precision: 10, Scale: 2));
        Expect("Agree", new ContractBounds(7, ContractLengthUnit.Char));
        Expect("RepeatAgree", new ContractBounds(8, ContractLengthUnit.Char));
        Expect("CtorAndNamedAgree", new ContractBounds(5, ContractLengthUnit.Char));
        Expect("LowScale", new ContractBounds(Precision: 1, Scale: -84));
        Expect("HighScale", new ContractBounds(Scale: 127));
        Expect("ZeroScale", new ContractBounds(Scale: 0));
    }

    [Test]
    public async Task Attributes_ConflictingValuesAreUnsupportedWithNoGuessedBound() {
        var result = Read("""
            public class Conflicts {
                [MaxLength(10), StringLength(20)] public string Both { get; set; } = "";
                [MaxLength(10), MaxLength(20)] public string Repeated { get; set; } = "";
                [Precision(10), Precision(12)] public decimal Precision { get; set; }
                [Precision(10, 2), Scale(3)] public decimal PairAndScale { get; set; }
                [Precision(10, 2), Precision(10, 3)] public decimal PairRepeat { get; set; }
                [Scale(2), Scale(3)] public decimal Scale { get; set; }
                [MaxLength(10), MaxLength(0)] public string InvalidAndConflict { get; set; } = "";
            }
            """);
        foreach (var name in new[] { "Both", "Repeated", "Precision", "PairAndScale", "PairRepeat", "Scale" }) {
            var fact = Field(result, "Conflicts." + name);
            await Assert.That(fact.Supported).IsFalse();
            await Assert.That(fact.GapCode).IsEqualTo("conflicting-annotations");
            await Assert.That(fact.Field.Bounds).IsEqualTo(new ContractBounds());
        }
        var invalidAndConflict = Field(result, "Conflicts.InvalidAndConflict");
        await Assert.That(invalidAndConflict.GapCode).IsEqualTo("invalid-annotation");
    }

    [Test]
    public async Task Attributes_InvalidValuesAreUnsupportedWithInvalidAnnotationGap() {
        var result = Read("""
            public class Invalid {
                [MaxLength(0)] public string Zero { get; set; } = "";
                [MaxLength(-1)] public string Negative { get; set; } = "";
                [MaxLength("x")] public string NotInt { get; set; } = "";
                [MaxLength] public string Missing { get; set; } = "";
                [StringLength(0)] public string ZeroString { get; set; } = "";
                [Precision(0)] public decimal ZeroPrecision { get; set; }
                [Precision(0, 2)] public decimal ZeroPairPrecision { get; set; }
                [Precision(10, 128)] public decimal HighPairScale { get; set; }
                [Precision(10, -85)] public decimal LowPairScale { get; set; }
                [Scale(128)] public decimal HighScale { get; set; }
                [Scale(-85)] public decimal LowScale { get; set; }
                [Precision] public decimal MissingPrecision { get; set; }
                [Precision(Scale = 2)] public decimal MissingPrecisionNamedScale { get; set; }
            }
            """);
        foreach (var name in new[] {
            "Zero", "Negative", "NotInt", "Missing", "ZeroString", "ZeroPrecision",
            "ZeroPairPrecision", "HighPairScale", "LowPairScale",
            "HighScale", "LowScale", "MissingPrecision", "MissingPrecisionNamedScale",
        }) {
            var fact = Field(result, "Invalid." + name);
            await Assert.That(fact.Supported).IsFalse();
            await Assert.That(fact.GapCode).IsEqualTo("invalid-annotation");
            await Assert.That(fact.Field.Bounds).IsEqualTo(new ContractBounds());
        }
    }

    [Test]
    public async Task PlainClrTypes_InferNoLengthOrPrecision() {
        var result = Read("""
            using System;
            public class Plain {
                public string Text { get; set; } = "";
                public int Number { get; set; }
                public decimal Amount { get; set; }
                public byte[] Bytes { get; set; } = [];
                [MaxLength(10)] public string BoundedText { get; set; } = "";
                [Precision(9)] public decimal BoundedAmount { get; set; }
            }
            """);
        foreach (var name in new[] { "Text", "Number", "Amount", "Bytes" }) {
            var fact = Field(result, "Plain." + name);
            await Assert.That(fact.Field.Bounds).IsEqualTo(new ContractBounds());
            await Assert.That(fact.Supported).IsTrue();
        }
        await Assert.That(Field(result, "Plain.BoundedText").Field.Bounds)
            .IsEqualTo(new ContractBounds(10, ContractLengthUnit.Char));
        await Assert.That(Field(result, "Plain.BoundedAmount").Field.Bounds)
            .IsEqualTo(new ContractBounds(Precision: 9));
    }

    [Test]
    public async Task OriginIdentitySpanAndDeterminism_AreStable() {
        const string source = """
            using System;
            namespace Demo.Contracts
            {
                public class Customer
                {
                    public string Name { get; set; } = "";
                    public string this[int index] { get => ""; set { } }
                }
            }
            """;
        var result = Read(source);
        var fields = FieldsOf(result, "Demo.Contracts.Customer");
        await Assert.That(fields.Count).IsEqualTo(1);
        var fact = fields[0];
        await Assert.That(fact.Language).IsEqualTo("csharp");
        await Assert.That(fact.Field.Name).IsEqualTo("Name");
        await Assert.That(fact.Field.Origin.Role).IsEqualTo(ContractFieldRole.Property);
        await Assert.That(fact.Field.Origin.Identity).IsEqualTo("Demo.Contracts.Customer.Name");
        await Assert.That(fact.Field.Origin.Container).IsEqualTo("Demo.Contracts.Customer");
        await Assert.That(fact.Field.Origin.Member).IsEqualTo("Demo.Contracts.Customer.Name");
        await Assert.That(fact.Field.Origin.Column).IsNull();
        await Assert.That(fact.Field.Origin.AnchorReference).IsNull();
        await Assert.That(fact.Field.Origin.ExplicitNotNull).IsFalse();

        var lines = source.Split('\n');
        var declaration = lines[5];
        var start = declaration.IndexOf("public", StringComparison.Ordinal);
        var text = declaration[start..].TrimEnd('\r');
        await Assert.That(fact.Span).IsEqualTo(new SourceSpan("A.cs", 6, start + 1, 6, start + 1 + text.Length));

        using var second = new RoslynPackage(("A.cs", source), ("Attrs.cs", Attributes));
        var again = new RoslynCSharpFrontEnd().Ingest(new SourcePackageRequest(
            "Other", second.Root, second.Documents, revision: "different", references: RoslynPackage.Core));
        var againFact = FieldsOf(again, "Demo.Contracts.Customer").Single();
        await Assert.That(againFact.Id).IsEqualTo(fact.Id);
        await Assert.That(againFact.Span).IsEqualTo(fact.Span);
        await Assert.That(againFact.Field).IsEqualTo(fact.Field);
    }

    [Test]
    public async Task GenericContainingTypes_MarkPropertiesUnsupportedWithGap_AndPlainPropertiesStaySupported() {
        var result = Read("""
            public class Box<T> {
                public T Value { get; set; } = default!;
                public int Count { get; set; }
            }
            public struct Pair<T> {
                public long Id { get; set; }
            }
            public class Outer<T> {
                public class Inner {
                    public string Name { get; set; } = "";
                }
                public class Deep<U> {
                    public int Size { get; set; }
                }
            }
            public class Plain<T> {
            }
            public class Supported {
                public int Count { get; set; }
            }
            """);

        var boxCount = Field(result, "Box<T>.Count");
        await Assert.That(boxCount.Supported).IsFalse();
        await Assert.That(boxCount.GapCode).IsEqualTo("generic-containing-type");
        await Assert.That(boxCount.Field.Origin.Container).IsEqualTo("Box<T>");
        await Assert.That(boxCount.Field.Origin.Member).IsEqualTo("Box<T>.Count");
        await Assert.That(boxCount.Field.Type).IsEqualTo(new ContractScalar("csharp", "Int32", ContractScalarFamily.Integer));

        var boxValue = Field(result, "Box<T>.Value");
        await Assert.That(boxValue.Supported).IsFalse();
        await Assert.That(boxValue.GapCode).IsEqualTo("generic-containing-type");

        var pairId = Field(result, "Pair<T>.Id");
        await Assert.That(pairId.Supported).IsFalse();
        await Assert.That(pairId.GapCode).IsEqualTo("generic-containing-type");
        await Assert.That(pairId.Field.Origin.Container).IsEqualTo("Pair<T>");

        var nestedName = Field(result, "Outer<T>.Inner.Name");
        await Assert.That(nestedName.Supported).IsFalse();
        await Assert.That(nestedName.GapCode).IsEqualTo("generic-containing-type");
        await Assert.That(nestedName.Field.Origin.Container).IsEqualTo("Outer<T>.Inner");

        var deepSize = Field(result, "Outer<T>.Deep<U>.Size");
        await Assert.That(deepSize.Supported).IsFalse();
        await Assert.That(deepSize.GapCode).IsEqualTo("generic-containing-type");
        await Assert.That(deepSize.Field.Origin.Container).IsEqualTo("Outer<T>.Deep<U>");

        var supported = Field(result, "Supported.Count");
        await Assert.That(supported.Supported).IsTrue();
        await Assert.That(supported.GapCode).IsNull();
    }

    [Test]
    public async Task OrdinaryProperties_AddNoCoverageFindingsOrDataContracts_AndSchemaReferencesAreIgnored() {
        const string source = """
            public class P {
                public string Name { get; set; } = "";
                public int Count { get; set; }
                public long Widen(int x) => x;
            }
            """;
        var result = Read(source);
        await Assert.That(FieldsOf(result, "P").Count).IsEqualTo(2);
        await Assert.That(result.Coverage.IsComplete).IsTrue();
        await Assert.That(result.Findings).IsEmpty();
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(result.DataContracts).IsEmpty();
        await Assert.That(result.Conversions.Count).IsEqualTo(1);

        var withSchema = ReadWithSchema(source);
        await Assert.That(withSchema.Coverage.IsComplete).IsTrue();
        await Assert.That(withSchema.Findings).IsEmpty();
        await Assert.That(FieldsOf(withSchema, "P").Count).IsEqualTo(2);
        await Assert.That(string.Join("\n", FieldsOf(withSchema, "P").Select(static fact => fact.Id)))
            .IsEqualTo(string.Join("\n", FieldsOf(result, "P").Select(static fact => fact.Id)));
    }
}
