using System.Collections.Frozen;

using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql;

/// <summary>
/// Oracle PL/SQL's scalar types, the words that name them, and which converts to which implicitly. It is a base system:
/// a definition of another system is never one of its types and converts to none of them. It has no nullable forms,
/// because every PL/SQL scalar but SIMPLE_INTEGER holds NULL.
/// </summary>
public sealed class OracleTypeSystem : ITypeSystem, ITypeShapeRules {
    public static OracleTypeSystem Shared { get; } = new();

    private readonly TypeSystemRules _rules = new();
    private readonly FrozenDictionary<string, OracleType> _definitions;
    private readonly FrozenDictionary<string, OracleType> _words;

    private OracleTypeSystem() {
        OracleType[] unconstrained = [
            .. Enum.GetValues<OracleCharacterKind>().Select(static kind => new OracleCharacterType(kind)),
            new OracleNumberType(),
            .. Enum.GetValues<OracleTimeZone>().Select(static zone => new OracleTimestampType(zone)),
            new OracleYearToMonthType(),
            new OracleDayToSecondType(),
            new OracleRawType(),
            .. Enum.GetValues<OracleSimpleKind>().Select(static kind => new OracleSimpleType(kind)),
        ];
        _definitions = unconstrained.ToFrozenDictionary(static type => type.Name, StringComparer.OrdinalIgnoreCase);

        var varchar2 = _definitions["VARCHAR2"];
        var integer = new OracleNumberType(38, 0);
        _words = new Dictionary<string, OracleType>(_definitions, StringComparer.OrdinalIgnoreCase) {
            ["VARCHAR"] = varchar2,
            ["STRING"] = varchar2,
            ["CHARACTER"] = _definitions["CHAR"],
            ["BINARY_INTEGER"] = _definitions["PLS_INTEGER"],
            ["INTEGER"] = integer,
            ["INT"] = integer,
            ["SMALLINT"] = integer,
            ["DECIMAL"] = integer,
            ["DEC"] = integer,
            ["NUMERIC"] = integer,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        Sources = [new Definitions(unconstrained)];
        _rules.Add<IConversionCategoryRule>(new OracleConversionCategoryRule());
    }

    public ITypeSystem? Target => null;

    /// <summary>One source: every type without its parameters.</summary>
    public IReadOnlyList<ITypeSource> Sources { get; }

    public ITypeDefinition? Resolve(string qualifiedName) {
        ArgumentNullException.ThrowIfNull(qualifiedName);
        return _definitions.GetValueOrDefault(qualifiedName);
    }

    /// <summary>The type a word names without parameters, in any case and spacing. A word Oracle defines and this system
    /// does not model (FLOAT, NATURAL) is null, never an approximation.</summary>
    public ITypeDefinition? Bind(string word) {
        ArgumentNullException.ThrowIfNull(word);
        return _words.GetValueOrDefault(string.Join(' ', word.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    }

    public string? Spell(ITypeDefinition definition) => (definition as OracleType)?.Name;

    /// <summary>The same facts, but an anchor only as the same object: its scope decides what it means.</summary>
    public bool IsSame(ITypeDefinition a, ITypeDefinition b) =>
        ReferenceEquals(a, b) || (a is OracleType and not OracleAnchorType && a.Equals(b));

    public ITypeDefinition? NullableOf(ITypeDefinition definition) => null;

    public ITypeDefinition? ElementType(ITypeDefinition definition) => null;

    /// <summary>The same type, or a constraint of it that admits every source value.</summary>
    public bool IsAssignableWithoutConversion(ITypeDefinition destination, ITypeDefinition source) =>
        IsSame(source, destination) || OracleConversions.Find(source, destination) is { IsSubtype: true };

    /// <summary>The implicit conversion PL/SQL applies, or null: also null for a pair that is assignable without one.</summary>
    public ITypeConversion? Conversion(ITypeDefinition source, ITypeDefinition destination) =>
        OracleConversions.Find(source, destination) is { IsSubtype: false } ? new ImplicitConversion(source, destination) : null;

    /// <summary>Null: this system states no operators yet, so an analysis of one fails closed. DATE + NUMBER is
    /// arithmetic, not a conversion of either operand.</summary>
    public ITypeOperator? Operator(OperatorKind kind, ITypeDefinition left, ITypeDefinition? right) => null;

    public TRule? Rule<TRule>() where TRule : class, ITypeSystemRule => _rules.Find<TRule>() ?? this as TRule;

    /// <summary>The shape that makes a pair of types numeric. It says nothing about precision. A PL/SQL integer is a
    /// decimal number here, not an Int32: PL/SQL rounds into it and divides it exactly, where an integral shape would
    /// fold a constant by truncation.</summary>
    public PrimitiveShape? ShapeOf(ITypeDefinition definition) => definition switch {
        OracleNumberType
            or OracleSimpleType { Kind: OracleSimpleKind.PlsInteger or OracleSimpleKind.SimpleInteger } => PrimitiveShape.Decimal,
        OracleSimpleType { Kind: OracleSimpleKind.BinaryFloat } => PrimitiveShape.Float32,
        OracleSimpleType { Kind: OracleSimpleKind.BinaryDouble } => PrimitiveShape.Float64,
        OracleSimpleType { Kind: OracleSimpleKind.Boolean } => PrimitiveShape.Boolean,
        _ => null,
    };

    public bool IsEnumType(ITypeDefinition definition) => false;

    public bool HasValueSemantics(ITypeDefinition definition) => false;

    public string? KeywordOf(ITypeDefinition definition) => Spell(definition);

    private sealed class Definitions(IReadOnlyList<ITypeDefinition> types) : ITypeSource {
        public IEnumerable<ITypeDefinition> TypesIn(string? @namespace) => @namespace is null ? types : [];
    }

    private sealed record ImplicitConversion(ITypeDefinition SourceTypeDefinition, ITypeDefinition ResultTypeDefinition) : ITypeConversion {
        public ConversionOperatorKind Kind => ConversionOperatorKind.Implicit;
        public ITypeMethod? Method => null;
    }
}
