using Poly.Extensions.CSharp;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Interpretation.Analysis;

/// <summary>
/// Every C# verdict of the one conversion rule table, against a baseline captured before the table learned that a
/// platform may state an implicit conversion whose reverse is assignable. It tests the internal table because no public
/// surface answers for a pair in isolation, and a verdict that changes for one pair changes C# programs silently.
/// </summary>
public class ConversionVerdictParityTests {
    private enum Color { Red }
    private readonly record struct Point(int X);
    private interface IShape;
    private sealed class Square : IShape;

    private static readonly (string Name, Type Type)[] ValueTypes = [
        ("bool", typeof(bool)), ("char", typeof(char)), ("sbyte", typeof(sbyte)), ("byte", typeof(byte)),
        ("short", typeof(short)), ("ushort", typeof(ushort)), ("int", typeof(int)), ("uint", typeof(uint)),
        ("long", typeof(long)), ("ulong", typeof(ulong)), ("nint", typeof(nint)), ("nuint", typeof(nuint)),
        ("float", typeof(float)), ("double", typeof(double)), ("decimal", typeof(decimal)),
        ("enum", typeof(Color)), ("struct", typeof(Point)),
    ];

    private static readonly (string Name, Type Type)[] Types = [
        .. ValueTypes,
        ("object", typeof(object)), ("string", typeof(string)), ("interface", typeof(IShape)), ("class", typeof(Square)),
        .. ValueTypes.Select(static pair => ($"{pair.Name}?", typeof(Nullable<>).MakeGenericType(pair.Type))),
    ];

    // One line per source and mode; a target it does not name has no conversion. "K<I>" is kind K over inner kind I, and
    // "K:m" the declared method.
    private const string Baseline = """
        bool implicit: Identity(bool); ReferenceOrBoxing(object); NullableLift(bool?)
        bool explicit: Identity(bool); ReferenceOrBoxing(object); NullableLift(bool?)
        char implicit: Identity(char); Numeric(ushort int uint long ulong float double); NativeInteger(nint nuint); Declared:op_Implicit(decimal); ReferenceOrBoxing(object); NullableLift(char?); NullableLifted<Numeric>(ushort? int? uint? long? ulong? float? double?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?)
        char explicit: Identity(char); Numeric(sbyte byte short ushort int uint long ulong float double); NativeInteger(nint nuint); Declared:op_Implicit(decimal); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLift(char?); NullableLifted<Numeric>(sbyte? byte? short? ushort? int? uint? long? ulong? float? double?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        sbyte implicit: Identity(sbyte); Numeric(short int long float double); NativeInteger(nint); Declared:op_Implicit(decimal); ReferenceOrBoxing(object); NullableLift(sbyte?); NullableLifted<Numeric>(short? int? long? float? double?); NullableLifted<NativeInteger>(nint?); NullableLifted<Declared>:op_Implicit(decimal?)
        sbyte explicit: Numeric(char byte short ushort int uint long ulong float double); Identity(sbyte); NativeInteger(nint nuint); Declared:op_Implicit(decimal); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? byte? short? ushort? int? uint? long? ulong? float? double?); NullableLift(sbyte?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        byte implicit: Identity(byte); Numeric(short ushort int uint long ulong float double); NativeInteger(nint nuint); Declared:op_Implicit(decimal); ReferenceOrBoxing(object); NullableLift(byte?); NullableLifted<Numeric>(short? ushort? int? uint? long? ulong? float? double?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?)
        byte explicit: Numeric(char sbyte short ushort int uint long ulong float double); Identity(byte); NativeInteger(nint nuint); Declared:op_Implicit(decimal); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? short? ushort? int? uint? long? ulong? float? double?); NullableLift(byte?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        short implicit: Identity(short); Numeric(int long float double); NativeInteger(nint); Declared:op_Implicit(decimal); ReferenceOrBoxing(object); NullableLift(short?); NullableLifted<Numeric>(int? long? float? double?); NullableLifted<NativeInteger>(nint?); NullableLifted<Declared>:op_Implicit(decimal?)
        short explicit: Numeric(char sbyte byte ushort int uint long ulong float double); Identity(short); NativeInteger(nint nuint); Declared:op_Implicit(decimal); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? ushort? int? uint? long? ulong? float? double?); NullableLift(short?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        ushort implicit: Identity(ushort); Numeric(int uint long ulong float double); NativeInteger(nint nuint); Declared:op_Implicit(decimal); ReferenceOrBoxing(object); NullableLift(ushort?); NullableLifted<Numeric>(int? uint? long? ulong? float? double?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?)
        ushort explicit: Numeric(char sbyte byte short int uint long ulong float double); Identity(ushort); NativeInteger(nint nuint); Declared:op_Implicit(decimal); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? int? uint? long? ulong? float? double?); NullableLift(ushort?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        int implicit: Identity(int); Numeric(long float double); NativeInteger(nint); Declared:op_Implicit(decimal); ReferenceOrBoxing(object); NullableLift(int?); NullableLifted<Numeric>(long? float? double?); NullableLifted<NativeInteger>(nint?); NullableLifted<Declared>:op_Implicit(decimal?)
        int explicit: Numeric(char sbyte byte short ushort uint long ulong float double); Identity(int); NativeInteger(nint nuint); Declared:op_Implicit(decimal); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? ushort? uint? long? ulong? float? double?); NullableLift(int?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        uint implicit: Identity(uint); Numeric(long ulong float double); NativeInteger(nuint); Declared:op_Implicit(decimal); ReferenceOrBoxing(object); NullableLift(uint?); NullableLifted<Numeric>(long? ulong? float? double?); NullableLifted<NativeInteger>(nuint?); NullableLifted<Declared>:op_Implicit(decimal?)
        uint explicit: Numeric(char sbyte byte short ushort int long ulong float double); Identity(uint); NativeInteger(nint nuint); Declared:op_Implicit(decimal); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? ushort? int? long? ulong? float? double?); NullableLift(uint?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        long implicit: Identity(long); Numeric(float double); Declared:op_Implicit(decimal); ReferenceOrBoxing(object); NullableLift(long?); NullableLifted<Numeric>(float? double?); NullableLifted<Declared>:op_Implicit(decimal?)
        long explicit: Numeric(char sbyte byte short ushort int uint ulong float double); Identity(long); NativeInteger(nint nuint); Declared:op_Implicit(decimal); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? ushort? int? uint? ulong? float? double?); NullableLift(long?); NullableLifted<Declared>:op_Explicit(nint?); NullableLifted<NativeInteger>(nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        ulong implicit: Identity(ulong); Numeric(float double); Declared:op_Implicit(decimal); ReferenceOrBoxing(object); NullableLift(ulong?); NullableLifted<Numeric>(float? double?); NullableLifted<Declared>:op_Implicit(decimal?)
        ulong explicit: Numeric(char sbyte byte short ushort int uint long float double); Identity(ulong); NativeInteger(nint nuint); Declared:op_Implicit(decimal); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? ushort? int? uint? long? float? double?); NullableLift(ulong?); NullableLifted<NativeInteger>(nint?); NullableLifted<Declared>:op_Explicit(nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        nint implicit: NativeInteger(long float double decimal); Identity(nint); ReferenceOrBoxing(object); NullableLifted<NativeInteger>(long? float? double? decimal?); NullableLift(nint?)
        nint explicit: NativeInteger(char sbyte byte short ushort int uint long ulong nuint float double decimal); Identity(nint); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<NativeInteger>(char? sbyte? byte? short? ushort? uint? long? ulong? nuint? float? double? decimal?); NullableLifted<Declared>:op_Explicit(int?); NullableLift(nint?); NullableLifted<EnumNumeric>(enum?)
        nuint implicit: NativeInteger(ulong float double decimal); Identity(nuint); ReferenceOrBoxing(object); NullableLifted<NativeInteger>(ulong? float? double? decimal?); NullableLift(nuint?)
        nuint explicit: NativeInteger(char sbyte byte short ushort int uint long ulong nint float double decimal); Identity(nuint); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<NativeInteger>(char? sbyte? byte? short? ushort? int? long? ulong? nint? float? double? decimal?); NullableLifted<Declared>:op_Explicit(uint?); NullableLift(nuint?); NullableLifted<EnumNumeric>(enum?)
        float implicit: Identity(float); Numeric(double); ReferenceOrBoxing(object); NullableLift(float?); NullableLifted<Numeric>(double?)
        float explicit: Numeric(char sbyte byte short ushort int uint long ulong double); NativeInteger(nint nuint); Identity(float); Declared:op_Explicit(decimal); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? ushort? int? uint? long? ulong? double?); NullableLifted<NativeInteger>(nint? nuint?); NullableLift(float?); NullableLifted<Declared>:op_Explicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        double implicit: Identity(double); ReferenceOrBoxing(object); NullableLift(double?)
        double explicit: Numeric(char sbyte byte short ushort int uint long ulong float); NativeInteger(nint nuint); Identity(double); Declared:op_Explicit(decimal); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? ushort? int? uint? long? ulong? float?); NullableLifted<NativeInteger>(nint? nuint?); NullableLift(double?); NullableLifted<Declared>:op_Explicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        decimal implicit: Identity(decimal); ReferenceOrBoxing(object); NullableLift(decimal?)
        decimal explicit: Declared:op_Explicit(char sbyte byte short ushort int uint long ulong float double); NativeInteger(nint nuint); Identity(decimal); EnumNumeric(enum); ReferenceOrBoxing(object); NullableLifted<Declared>:op_Explicit(char? sbyte? byte? short? ushort? int? uint? long? ulong? float? double?); NullableLifted<NativeInteger>(nint? nuint?); NullableLift(decimal?); NullableLifted<EnumNumeric>(enum?)
        enum implicit: Identity(enum); ReferenceOrBoxing(object); NullableLift(enum?)
        enum explicit: EnumNumeric(char sbyte byte short ushort int uint long ulong nint nuint float double decimal); Identity(enum); ReferenceOrBoxing(object); NullableLifted<EnumNumeric>(char? sbyte? byte? short? ushort? int? uint? long? ulong? nint? nuint? float? double? decimal?); NullableLift(enum?)
        struct implicit: Identity(struct); ReferenceOrBoxing(object); NullableLift(struct?)
        struct explicit: Identity(struct); ReferenceOrBoxing(object); NullableLift(struct?)
        object implicit: Identity(object)
        object explicit: ExplicitReference(bool char sbyte byte short ushort int uint long ulong nint nuint float double decimal enum struct string interface class bool? char? sbyte? byte? short? ushort? int? uint? long? ulong? nint? nuint? float? double? decimal? enum? struct?); Identity(object)
        string implicit: ReferenceOrBoxing(object); Identity(string)
        string explicit: ReferenceOrBoxing(object); Identity(string)
        interface implicit: ReferenceOrBoxing(object); Identity(interface)
        interface explicit: ReferenceOrBoxing(object); Identity(interface); ExplicitReference(class)
        class implicit: ReferenceOrBoxing(object interface); Identity(class)
        class explicit: ReferenceOrBoxing(object interface); Identity(class)
        bool? implicit: ReferenceOrBoxing(object); Identity(bool?)
        bool? explicit: NullableUnwrap<Identity>(bool); ReferenceOrBoxing(object); Identity(bool?)
        char? implicit: ReferenceOrBoxing(object); Identity(char?); NullableLifted<Numeric>(ushort? int? uint? long? ulong? float? double?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?)
        char? explicit: NullableUnwrap<Identity>(char); NullableUnwrap<Numeric>(sbyte byte short ushort int uint long ulong float double); NullableUnwrap<NativeInteger>(nint nuint); NullableUnwrap<Declared>:op_Implicit(decimal); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); Identity(char?); NullableLifted<Numeric>(sbyte? byte? short? ushort? int? uint? long? ulong? float? double?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        sbyte? implicit: ReferenceOrBoxing(object); Identity(sbyte?); NullableLifted<Numeric>(short? int? long? float? double?); NullableLifted<NativeInteger>(nint?); NullableLifted<Declared>:op_Implicit(decimal?)
        sbyte? explicit: NullableUnwrap<Numeric>(char byte short ushort int uint long ulong float double); NullableUnwrap<Identity>(sbyte); NullableUnwrap<NativeInteger>(nint nuint); NullableUnwrap<Declared>:op_Implicit(decimal); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? byte? short? ushort? int? uint? long? ulong? float? double?); Identity(sbyte?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        byte? implicit: ReferenceOrBoxing(object); Identity(byte?); NullableLifted<Numeric>(short? ushort? int? uint? long? ulong? float? double?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?)
        byte? explicit: NullableUnwrap<Numeric>(char sbyte short ushort int uint long ulong float double); NullableUnwrap<Identity>(byte); NullableUnwrap<NativeInteger>(nint nuint); NullableUnwrap<Declared>:op_Implicit(decimal); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? short? ushort? int? uint? long? ulong? float? double?); Identity(byte?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        short? implicit: ReferenceOrBoxing(object); Identity(short?); NullableLifted<Numeric>(int? long? float? double?); NullableLifted<NativeInteger>(nint?); NullableLifted<Declared>:op_Implicit(decimal?)
        short? explicit: NullableUnwrap<Numeric>(char sbyte byte ushort int uint long ulong float double); NullableUnwrap<Identity>(short); NullableUnwrap<NativeInteger>(nint nuint); NullableUnwrap<Declared>:op_Implicit(decimal); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? ushort? int? uint? long? ulong? float? double?); Identity(short?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        ushort? implicit: ReferenceOrBoxing(object); Identity(ushort?); NullableLifted<Numeric>(int? uint? long? ulong? float? double?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?)
        ushort? explicit: NullableUnwrap<Numeric>(char sbyte byte short int uint long ulong float double); NullableUnwrap<Identity>(ushort); NullableUnwrap<NativeInteger>(nint nuint); NullableUnwrap<Declared>:op_Implicit(decimal); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? int? uint? long? ulong? float? double?); Identity(ushort?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        int? implicit: ReferenceOrBoxing(object); Identity(int?); NullableLifted<Numeric>(long? float? double?); NullableLifted<NativeInteger>(nint?); NullableLifted<Declared>:op_Implicit(decimal?)
        int? explicit: NullableUnwrap<Numeric>(char sbyte byte short ushort uint long ulong float double); NullableUnwrap<Identity>(int); NullableUnwrap<NativeInteger>(nint nuint); NullableUnwrap<Declared>:op_Implicit(decimal); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? ushort? uint? long? ulong? float? double?); Identity(int?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        uint? implicit: ReferenceOrBoxing(object); Identity(uint?); NullableLifted<Numeric>(long? ulong? float? double?); NullableLifted<NativeInteger>(nuint?); NullableLifted<Declared>:op_Implicit(decimal?)
        uint? explicit: NullableUnwrap<Numeric>(char sbyte byte short ushort int long ulong float double); NullableUnwrap<Identity>(uint); NullableUnwrap<NativeInteger>(nint nuint); NullableUnwrap<Declared>:op_Implicit(decimal); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? ushort? int? long? ulong? float? double?); Identity(uint?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        long? implicit: ReferenceOrBoxing(object); Identity(long?); NullableLifted<Numeric>(float? double?); NullableLifted<Declared>:op_Implicit(decimal?)
        long? explicit: NullableUnwrap<Numeric>(char sbyte byte short ushort int uint ulong float double); NullableUnwrap<Identity>(long); NullableUnwrap<NativeInteger>(nint nuint); NullableUnwrap<Declared>:op_Implicit(decimal); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? ushort? int? uint? ulong? float? double?); Identity(long?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        ulong? implicit: ReferenceOrBoxing(object); Identity(ulong?); NullableLifted<Numeric>(float? double?); NullableLifted<Declared>:op_Implicit(decimal?)
        ulong? explicit: NullableUnwrap<Numeric>(char sbyte byte short ushort int uint long float double); NullableUnwrap<Identity>(ulong); NullableUnwrap<NativeInteger>(nint nuint); NullableUnwrap<Declared>:op_Implicit(decimal); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? ushort? int? uint? long? float? double?); Identity(ulong?); NullableLifted<NativeInteger>(nint? nuint?); NullableLifted<Declared>:op_Implicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        nint? implicit: ReferenceOrBoxing(object); NullableLifted<NativeInteger>(long? float? double? decimal?); Identity(nint?)
        nint? explicit: NullableUnwrap<NativeInteger>(char sbyte byte short ushort int uint long ulong nuint float double decimal); NullableUnwrap<Identity>(nint); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<NativeInteger>(char? sbyte? byte? short? ushort? int? uint? long? ulong? nuint? float? double? decimal?); Identity(nint?); NullableLifted<EnumNumeric>(enum?)
        nuint? implicit: ReferenceOrBoxing(object); NullableLifted<NativeInteger>(ulong? float? double? decimal?); Identity(nuint?)
        nuint? explicit: NullableUnwrap<NativeInteger>(char sbyte byte short ushort int uint long ulong nint float double decimal); NullableUnwrap<Identity>(nuint); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<NativeInteger>(char? sbyte? byte? short? ushort? int? uint? long? ulong? nint? float? double? decimal?); Identity(nuint?); NullableLifted<EnumNumeric>(enum?)
        float? implicit: ReferenceOrBoxing(object); Identity(float?); NullableLifted<Numeric>(double?)
        float? explicit: NullableUnwrap<Numeric>(char sbyte byte short ushort int uint long ulong double); NullableUnwrap<NativeInteger>(nint nuint); NullableUnwrap<Identity>(float); NullableUnwrap<Declared>:op_Explicit(decimal); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? ushort? int? uint? long? ulong? double?); NullableLifted<NativeInteger>(nint? nuint?); Identity(float?); NullableLifted<Declared>:op_Explicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        double? implicit: ReferenceOrBoxing(object); Identity(double?)
        double? explicit: NullableUnwrap<Numeric>(char sbyte byte short ushort int uint long ulong float); NullableUnwrap<NativeInteger>(nint nuint); NullableUnwrap<Identity>(double); NullableUnwrap<Declared>:op_Explicit(decimal); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<Numeric>(char? sbyte? byte? short? ushort? int? uint? long? ulong? float?); NullableLifted<NativeInteger>(nint? nuint?); Identity(double?); NullableLifted<Declared>:op_Explicit(decimal?); NullableLifted<EnumNumeric>(enum?)
        decimal? implicit: ReferenceOrBoxing(object); Identity(decimal?)
        decimal? explicit: NullableUnwrap<Declared>:op_Explicit(char sbyte byte short ushort int uint long ulong float double); NullableUnwrap<NativeInteger>(nint nuint); NullableUnwrap<Identity>(decimal); NullableUnwrap<EnumNumeric>(enum); ReferenceOrBoxing(object); NullableLifted<Declared>:op_Explicit(char? sbyte? byte? short? ushort? int? uint? long? ulong? float? double?); NullableLifted<NativeInteger>(nint? nuint?); Identity(decimal?); NullableLifted<EnumNumeric>(enum?)
        enum? implicit: ReferenceOrBoxing(object); Identity(enum?)
        enum? explicit: NullableUnwrap<EnumNumeric>(char sbyte byte short ushort int uint long ulong nint nuint float double decimal); NullableUnwrap<Identity>(enum); ReferenceOrBoxing(object); NullableLifted<EnumNumeric>(char? sbyte? byte? short? ushort? int? uint? long? ulong? nint? nuint? float? double? decimal?); Identity(enum?)
        struct? implicit: ReferenceOrBoxing(object); Identity(struct?)
        struct? explicit: NullableUnwrap<Identity>(struct); ReferenceOrBoxing(object); Identity(struct?)
        """;

    [Test]
    public async Task Classify_EveryPairOfClrTypes_KeepsItsVerdict() {
        var definitions = Types.Select(static pair =>
            (pair.Name, Definition: (ITypeDefinition)ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(pair.Type))).ToArray();
        var lines = new List<string>();
        foreach (var (source, from) in definitions) {
            foreach (var explicitAllowed in new[] { false, true }) {
                var verdicts = definitions
                    .Select(target => (target.Name, Verdict: Spell(
                        ConversionRules.Classify(CSharpTypeSystem.Shared, from, target.Definition, explicitAllowed))))
                    .Where(static pair => pair.Verdict is not null)
                    .GroupBy(static pair => pair.Verdict, static pair => pair.Name)
                    .Select(static group => $"{group.Key}({string.Join(' ', group)})");
                lines.Add($"{source} {(explicitAllowed ? "explicit" : "implicit")}: {string.Join("; ", verdicts)}");
            }
        }
        await Assert.That(string.Join('\n', lines)).IsEqualTo(Baseline.ReplaceLineEndings("\n"));
    }

    private static string? Spell(ConversionClassification verdict) {
        if (!verdict.Exists)
            return null;
        var kind = verdict.Inner is ConversionKind.None ? $"{verdict.Kind}" : $"{verdict.Kind}<{verdict.Inner}>";
        return verdict.Method is { } method ? $"{kind}:{method.Name}" : kind;
    }
}
