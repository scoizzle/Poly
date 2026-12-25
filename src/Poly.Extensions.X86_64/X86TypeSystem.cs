using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.X86_64;

/// <summary>The category names and sites the x86_64 width conversions use.</summary>
internal static class X86ConversionCategories {
    public const string ZeroExtend = "x86.zero-extend";
    public const string SignExtend = "x86.sign-extend";
    public const string Truncate = "x86.truncate";
    public const string PartialRegisterWrite = "x86.partial-register-write";
    public const string AddressSizeTruncation = "x86.address-size-truncation";
    public const string AccumulatorWiden = "x86.accumulator-widen";
}

internal static class X86Sites {
    public const string RegisterWrite = "x86.register-write";
    public const string PartialRegisterWrite = "x86.partial-register-write";
    public const string Instruction = "x86.instruction";
    public const string Address = "x86.address";
    public const string Accumulator = "x86.accumulator";
}

/// <summary>One x86 register-width type: r8/r8h/r16/r32/r64, signed views i8/i16/i32/i64, and accumulator widths a8..a128.</summary>
internal sealed class X86Type(string name, X86TypeSystem system) : ITypeDefinition {
    public string Name { get; } = name;
    public ITypeSystem System { get; } = system;
    public string? Namespace => null;
    public ITypeDefinition? BaseType => null;
    public IEnumerable<ITypeDefinition> Interfaces => [];
    public IEnumerable<IParameter> GenericParameters => [];
    public IEnumerable<ITypeMember> Members => [];
    public IEnumerable<ITypeOperator> Operators => [];
    public IEnumerable<ITypeConversion> Conversions => [];
}

/// <summary>
/// x86_64's register-width types and the width conversion every supported pair has. It classifies every non-identity pair
/// as an implicit/declared numeric conversion, and leaves category and traits to <see cref="X86ConversionCategoryRule"/>.
/// </summary>
internal sealed class X86TypeSystem : ITypeSystem, ITypeShapeRules {
    private static readonly string[] Names = [
        "r8", "r8h", "r16", "r32", "r64", "r128",
        "i8", "i16", "i32", "i64",
        "a8", "a16", "a32", "a64", "a128",
    ];

    private readonly Dictionary<string, X86Type> _types;
    private readonly TypeSystemRules _rules = new();
    private readonly ITypeSource _source;

    public static X86TypeSystem Shared { get; } = new();

    private X86TypeSystem() {
        _types = Names.ToDictionary(static name => name, name => new X86Type(name, this), StringComparer.Ordinal);
        _source = new Source([.. _types.Values]);
        Sources = [_source];
        _rules.Add<IConversionCategoryRule>(new X86ConversionCategoryRule());
    }

    public ITypeSystem? Target => null;
    public IReadOnlyList<ITypeSource> Sources { get; }

    public X86Type Type(string name) => _types[name];

    public ITypeDefinition? Resolve(string qualifiedName) => _types.GetValueOrDefault(qualifiedName);
    public ITypeDefinition? Bind(string word) => _types.GetValueOrDefault(word);
    public string? Spell(ITypeDefinition definition) => definition is X86Type type ? type.Name : null;

    public bool IsSame(ITypeDefinition a, ITypeDefinition b) =>
        ReferenceEquals(a, b) || (a is X86Type left && b is X86Type right && left.Name == right.Name);

    public ITypeDefinition? NullableOf(ITypeDefinition definition) => null;
    public ITypeDefinition? ElementType(ITypeDefinition definition) => null;

    public bool IsAssignableWithoutConversion(ITypeDefinition destination, ITypeDefinition source) =>
        IsSame(destination, source);

    public ITypeConversion? Conversion(ITypeDefinition source, ITypeDefinition destination) =>
        source is X86Type && destination is X86Type && !IsSame(source, destination)
            ? new ImplicitConversion(source, destination)
            : null;

    public ITypeOperator? Operator(OperatorKind kind, ITypeDefinition left, ITypeDefinition? right) => null;

    public TRule? Rule<TRule>() where TRule : class, ITypeSystemRule => _rules.Find<TRule>() ?? this as TRule;

    public PrimitiveShape? ShapeOf(ITypeDefinition definition) =>
        definition is X86Type ? PrimitiveShape.Int64 : null;

    public bool IsEnumType(ITypeDefinition definition) => false;
    public bool HasValueSemantics(ITypeDefinition definition) => false;
    public string? KeywordOf(ITypeDefinition definition) => Spell(definition);

    private sealed class Source(IReadOnlyList<ITypeDefinition> types) : ITypeSource {
        public IEnumerable<ITypeDefinition> TypesIn(string? @namespace) => @namespace is null ? types : [];
    }

    private sealed record ImplicitConversion(ITypeDefinition SourceTypeDefinition, ITypeDefinition ResultTypeDefinition) : ITypeConversion {
        public ConversionOperatorKind Kind => ConversionOperatorKind.Implicit;
        public ITypeMethod? Method => null;
    }
}

/// <summary>Names the x86 width conversion from the pair and whether the site is implicit; traits state what is lost.</summary>
internal sealed class X86ConversionCategoryRule : IConversionCategoryRule {
    public (string Category, ConversionTraits Traits) Categorize(ConversionMetadata conversion, ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(conversion);
        ArgumentNullException.ThrowIfNull(system);
        var source = conversion.SourceType.Name;
        var target = conversion.TargetType.Name;
        if (source.StartsWith('a') && target.StartsWith('a'))
            return (X86ConversionCategories.AccumulatorWiden, ConversionTraits.None);
        if (conversion.IsImplicit) {
            if (source == "r32" && target == "r64")
                return (X86ConversionCategories.ZeroExtend, ConversionTraits.None);
            if (source == "r64" && target == "r32")
                return (X86ConversionCategories.AddressSizeTruncation, ConversionTraits.Lossy);
            if (source is "r8" or "r8h" or "r16" && target == "r64")
                return (X86ConversionCategories.PartialRegisterWrite, ConversionTraits.Lossy);
        }
        else {
            if (source is "r8" or "r16" or "r32" && target is "r16" or "r32" or "r64" && Width(target) > Width(source))
                return (X86ConversionCategories.ZeroExtend, ConversionTraits.None);
            if (source is "i8" or "i16" or "i32" && target is "r16" or "r32" or "r64" && Width(target) > Width(source))
                return (X86ConversionCategories.SignExtend, ConversionTraits.None);
            if (source is "r64" or "r32" or "r16" && target is "r32" or "r16" && Width(target) < Width(source))
                return (X86ConversionCategories.Truncate, ConversionTraits.Lossy);
        }
        throw new InvalidOperationException($"x86_64 has no width conversion from '{source}' to '{target}' (implicit: {conversion.IsImplicit}).");
    }

    private static int Width(string name) => name.ToLowerInvariant() switch {
        "r8" or "r8h" or "i8" or "a8" => 8,
        "r16" or "i16" or "a16" => 16,
        "r32" or "i32" or "a32" => 32,
        "r64" or "i64" or "a64" => 64,
        "r128" or "a128" => 128,
        _ => 0,
    };
}
