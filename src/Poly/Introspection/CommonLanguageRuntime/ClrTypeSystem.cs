using System.Collections.Frozen;

using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Introspection;

/// <summary>
/// The neutral CLR type system: it owns the process-wide CLR definitions and the AST-backed collection
/// definitions over them (<c>List&lt;int&gt;</c>). A language system layers its rules over it (#998 T12c,
/// owner ruling 2026-12-17); the CLR system itself states only what the CLR owns: identity, the nullable form,
/// sequence elements, declared conversions and operators, and the CLR host's own assignability.
/// </summary>
public sealed class ClrTypeSystem : ITypeSystem {
    private static readonly FrozenDictionary<Type, string> Spellings = new Dictionary<Type, string> {
        [typeof(bool)] = "bool",
        [typeof(sbyte)] = "sbyte",
        [typeof(short)] = "short",
        [typeof(int)] = "int",
        [typeof(long)] = "long",
        [typeof(byte)] = "byte",
        [typeof(ushort)] = "ushort",
        [typeof(uint)] = "uint",
        [typeof(ulong)] = "ulong",
        [typeof(float)] = "float",
        [typeof(double)] = "double",
        [typeof(decimal)] = "decimal",
        [typeof(string)] = "string",
        [typeof(char)] = "char",
        [typeof(object)] = "object",
        [typeof(nint)] = "nint",
        [typeof(nuint)] = "nuint",
        [typeof(byte[])] = "byte[]",
        [typeof(DateTime)] = "DateTime",
        [typeof(DateOnly)] = "DateOnly",
        [typeof(TimeOnly)] = "TimeOnly",
        [typeof(TimeSpan)] = "TimeSpan",
        [typeof(Guid)] = "Guid",
        [typeof(DateTimeOffset)] = "DateTimeOffset",
    }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, Type> Types = new Dictionary<string, Type>(StringComparer.Ordinal) {
        ["bool"] = typeof(bool),
        ["sbyte"] = typeof(sbyte),
        ["short"] = typeof(short),
        ["int"] = typeof(int),
        ["long"] = typeof(long),
        ["byte"] = typeof(byte),
        ["ushort"] = typeof(ushort),
        ["uint"] = typeof(uint),
        ["ulong"] = typeof(ulong),
        ["float"] = typeof(float),
        ["double"] = typeof(double),
        ["decimal"] = typeof(decimal),
        ["string"] = typeof(string),
        ["char"] = typeof(char),
        ["object"] = typeof(object),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static ClrTypeSystem Shared { get; } = new();

    internal ClrTypeDefinitionRegistry Registry { get; }

    private ClrTypeSystem() {
        Registry = new ClrTypeDefinitionRegistry(this);
    }

    public ITypeSystem? Target => null;

    public IReadOnlyList<ITypeSource> Sources => [Registry];

    public ITypeDefinition? Resolve(string qualifiedName) => Registry.GetTypeDefinition(qualifiedName);

    public ITypeDefinition? Bind(string word) =>
        Types.TryGetValue(word, out var type) ? Registry.GetTypeDefinition(type) : null;

    public string? Spell(ITypeDefinition definition) =>
        definition is ClrTypeDefinition clr ? Spell(clr.RuntimeType) : null;

    internal static string? Spell(Type type) => Spellings.GetValueOrDefault(type);

    internal static Type? TypeOf(string word) => Types.GetValueOrDefault(word);

    public bool IsSame(ITypeDefinition a, ITypeDefinition b) {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (ReferenceEquals(a, b))
            return true;
        if (a is IClrCollectionTypeDefinition left && b is IClrCollectionTypeDefinition right)
            return string.Equals(left.CollectionShape, right.CollectionShape, StringComparison.Ordinal)
                && (left.ElementType is IClrCollectionTypeDefinition || right.ElementType is IClrCollectionTypeDefinition
                    ? TypeDefinitionExtensions.IsSameType(left.ElementType, right.ElementType)
                    : string.Equals(left.ElementType.Name, right.ElementType.Name, StringComparison.Ordinal)
                      && string.Equals(left.ElementType.Namespace, right.ElementType.Namespace, StringComparison.Ordinal));
        return false;
    }

    public ITypeDefinition? NullableOf(ITypeDefinition definition) =>
        definition is ClrTypeDefinition clr ? clr.NullableOf : null;

    public ITypeDefinition? ElementType(ITypeDefinition definition) {
        ArgumentNullException.ThrowIfNull(definition);
        return definition switch {
            IClrCollectionTypeDefinition collection => collection.ElementType,
            ClrTypeDefinition clr when clr.IsCollectionShape => clr.SequenceElementType,
            _ => null,
        };
    }

    public bool IsAssignableWithoutConversion(ITypeDefinition destination, ITypeDefinition source) =>
        destination is ClrTypeDefinition clr
            ? clr.AssignsWithoutConversion(source)
            : TypeDefinitionExtensions.IsAssignableByHierarchy(destination, source);

    public ITypeConversion? Conversion(ITypeDefinition source, ITypeDefinition destination) {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        return destination is ClrTypeDefinition clr
            ? clr.FindDeclaredConversion(source, ConversionOperatorKind.Implicit)
              ?? clr.FindDeclaredConversion(source, ConversionOperatorKind.Explicit)
            : null;
    }

    public ITypeOperator? Operator(OperatorKind kind, ITypeDefinition left, ITypeDefinition? right) {
        ArgumentNullException.ThrowIfNull(left);
        var arity = OperatorShape.ArityOf(kind);
        if (arity == 2 && right is null)
            return null;
        ITypeOperator? match = null;
        foreach (var candidate in left.Operators.Concat(right?.Operators ?? [])) {
            if (candidate.Kind != kind)
                continue;
            var parameters = candidate.Parameters.ToArray();
            if (parameters.Length != arity)
                continue;
            if (!TypeDefinitionExtensions.IsSameType(parameters[0].ParameterTypeDefinition, left))
                continue;
            if (arity == 2 && !TypeDefinitionExtensions.IsSameType(parameters[1].ParameterTypeDefinition, right!))
                continue;
            if (match is not null)
                return null;
            match = candidate;
        }
        return match;
    }

    public TRule? Rule<TRule>() where TRule : class, ITypeSystemRule => null;
}

/// <summary>A synthetic collection definition the neutral CLR type system owns when its element is a CLR definition.
/// The name is neutral so Introspection can compare two without naming an AST type.</summary>
public interface IClrCollectionTypeDefinition {
    /// <summary>The collection kind key: two collections are the same only with the same shape.</summary>
    string CollectionShape { get; }

    /// <summary>The element definition the collection holds.</summary>
    ITypeDefinition ElementType { get; }
}
