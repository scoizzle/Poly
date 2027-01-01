using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Runtime.Support;

/// <summary>
/// The <c>Poly.Runtime</c> support scaffold as Syntax trees, built once and shared by the
/// C# writer and the VM. Slice 16c built and proved the trees; slice 16d switches lowering,
/// emit and the simulation host over to them. Public because the C# writer must print
/// <see cref="Types"/> into every generated app.
/// </summary>
public static class RuntimeSupport {
    private static readonly Lazy<IReadOnlyList<TypeDefinitionNode>> All = new(() =>
        [
            DomainFailureKindSupport.Definition(),
            .. DomainResultSupport.Build(),
            .. FailureMessageSupport.Build(),
            .. PortSupport.Build(),
            PrincipalSupport.Definition(),
            ArithmeticOverflowSupport.Definition(),
            DateTimeInstantSupport.Definition(),
        ]);

    /// <summary>Every support type definition, in dependency-neutral declaration order.</summary>
    public static IReadOnlyList<TypeDefinitionNode> Types => All.Value;

    /// <summary>Looks up the one support type definition with this simple name and generic arity.</summary>
    internal static TypeDefinitionNode Type(string name, int genericArity = 0) {
        var matches = Types
            .Where(type => string.Equals(type.Name, name, StringComparison.Ordinal)
                && (type.GenericParameters?.Count ?? 0) == genericArity)
            .ToArray();
        if (matches.Length != 1)
            throw new KeyNotFoundException(
                $"The support scaffold declares {matches.Length} type(s) named '{name}' with arity {genericArity}.");
        return matches[0];
    }

    /// <summary>True when <paramref name="typeReference"/> names the support storage port.</summary>
    internal static bool IsStoragePort(Node? typeReference) => typeReference switch {
        NamedTypeReference { FullName: "Poly.Runtime.IStoragePort" } => true,
        TypeReference { TypeName: "Poly.Runtime.IStoragePort" } => true,
        TypeDefinitionReference { TypeDefinition: { Namespace: "Poly.Runtime", Name: "IStoragePort" } } => true,
        OptionalTypeReference optional => IsStoragePort(optional.InnerType),
        _ => false,
    };

    /// <summary>True when <paramref name="typeReference"/> names the support principal.</summary>
    internal static bool IsPrincipal(Node? typeReference) => typeReference switch {
        NamedTypeReference { FullName: "Poly.Runtime.Principal" } => true,
        NamedTypeReference { TypeName: "Principal", Namespace: "Poly.Runtime" } => true,
        TypeReference { TypeName: "Poly.Runtime.Principal" } => true,
        TypeDefinitionReference { TypeDefinition: { Namespace: "Poly.Runtime", Name: "Principal" } } => true,
        OptionalTypeReference optional => IsPrincipal(optional.InnerType),
        _ => false,
    };
}
