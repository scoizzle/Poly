using System.Runtime.CompilerServices;

using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>
/// The type of a bare null literal: no runtime type, only the fact that the conversion source is a null literal.
/// One definition per type system, so identity remains the system's own.
/// </summary>
internal sealed class NullLiteralTypeDefinition(ITypeSystem system) : ITypeDefinition {
    private static readonly ConditionalWeakTable<ITypeSystem, NullLiteralTypeDefinition> Definitions = new();

    public static NullLiteralTypeDefinition For(ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(system);
        return Definitions.GetValue(system, static owner => new NullLiteralTypeDefinition(owner));
    }

    public ITypeSystem System { get; } = system;
    public string Name => "null";
    public string? Namespace => null;
    public ITypeDefinition? BaseType => null;
    public IEnumerable<ITypeDefinition> Interfaces => [];
    public IEnumerable<IParameter> GenericParameters => [];
    public IEnumerable<ITypeMember> Members => [];
    public IEnumerable<ITypeOperator> Operators => [];
    public IEnumerable<ITypeConversion> Conversions => [];

    public override string ToString() => Name;
}
