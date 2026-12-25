using Poly.Introspection;

namespace Poly.Introspection.CommonLanguageRuntime;

/// <summary>
/// A CLR generic type whose arguments include an analysis generic parameter marker (for example <c>List&lt;T&gt;</c>
/// in an open generic method signature). Its runtime shape is the erased CLR definition the VM runs, while
/// <see cref="TypeArguments"/> keeps the analysis arguments so shared analysis can unify and substitute them.
/// </summary>
public sealed class ClrGenericTypePattern : ITypeDefinition, IClrTypeDefinition {
    /// <summary>A pattern over <paramref name="openDefinition"/> and <paramref name="typeArguments"/> erased to
    /// <paramref name="erased"/>.</summary>
    public ClrGenericTypePattern(
        ITypeDefinition openDefinition,
        IReadOnlyList<ITypeDefinition> typeArguments,
        ClrTypeDefinition erased) {
        ArgumentNullException.ThrowIfNull(openDefinition);
        ArgumentNullException.ThrowIfNull(typeArguments);
        ArgumentNullException.ThrowIfNull(erased);
        OpenDefinition = openDefinition;
        TypeArguments = typeArguments;
        Erased = erased;
    }

    /// <summary>The open CLR generic definition this pattern closes over analysis type arguments.</summary>
    public ITypeDefinition OpenDefinition { get; }

    /// <summary>The analysis type arguments in declaration order (a generic parameter marker stays a marker).</summary>
    public IReadOnlyList<ITypeDefinition> TypeArguments { get; }

    /// <summary>The erased CLR definition the VM and member model use at runtime.</summary>
    public ClrTypeDefinition Erased { get; }

    public ITypeSystem System => Erased.System;
    public string Name => Erased.Name;
    public string? Namespace => Erased.Namespace;
    public string FullName => Erased.FullName;
    public AccessModifier AccessModifier => Erased.AccessModifier;
    public ITypeDefinition? BaseType => Erased.BaseType;
    public IEnumerable<ITypeDefinition> Interfaces => Erased.Interfaces;
    public IEnumerable<IParameter> GenericParameters => Erased.GenericParameters;
    public IEnumerable<ITypeMember> Members => Erased.Members;
    public IEnumerable<ITypeField> Fields => Erased.Fields;
    public IEnumerable<ITypeProperty> Properties => Erased.Properties;
    public IEnumerable<ITypeMethod> Methods => Erased.Methods;
    public IEnumerable<ITypeConstructor> Constructors => Erased.Constructors;
    public IEnumerable<ITypeOperator> Operators => Erased.Operators;
    public IEnumerable<ITypeConversion> Conversions => ((ITypeDefinition)Erased).Conversions;
    public Type RuntimeType => Erased.RuntimeType;
}
