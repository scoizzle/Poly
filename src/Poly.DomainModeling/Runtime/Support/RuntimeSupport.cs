using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Runtime.Support;

/// <summary>
/// The <c>Poly.Runtime</c> support scaffold as Syntax trees, built once and shared by the
/// C# writer and the VM. Slice 16c builds and proves the trees; slice 16d switches lowering,
/// emit and the simulation host over to them. Internal until a higher module calls a member.
/// </summary>
internal static class RuntimeSupport {
    private static readonly Lazy<IReadOnlyList<TypeDefinitionNode>> All = new(() =>
        [
            DomainFailureKindSupport.Definition(),
            .. DomainResultSupport.Build(),
            .. ActionScopeSupport.Build(),
            .. StorageSupport.Build(),
        ]);

    /// <summary>Every support type definition, in dependency-neutral declaration order.</summary>
    internal static IReadOnlyList<TypeDefinitionNode> Types => All.Value;

    /// <summary>Looks up one support type definition by its simple name.</summary>
    internal static TypeDefinitionNode Type(string name) =>
        Types.FirstOrDefault(type => string.Equals(type.Name, name, StringComparison.Ordinal))
        ?? throw new KeyNotFoundException($"The support scaffold declares no type '{name}'.");

    /// <summary>A Syntax reference to <paramref name="definition"/> by its full name.</summary>
    internal static NamedTypeReference Ref(TypeDefinitionNode definition, params Node[] typeArguments) =>
        new(definition.Name, definition.Namespace,
            typeArguments.Length == 0 ? null : typeArguments);

    /// <summary>True when <paramref name="typeReference"/> names <paramref name="definition"/>.</summary>
    internal static bool Denotes(Node typeReference, TypeDefinitionNode definition) => typeReference switch {
        NamedTypeReference named =>
            string.Equals(named.FullName, definition.FullName, StringComparison.Ordinal),
        TypeReference reference =>
            string.Equals(reference.TypeName, definition.FullName, StringComparison.Ordinal)
            || string.Equals(reference.TypeName, definition.Name, StringComparison.Ordinal),
        _ => false,
    };
}
