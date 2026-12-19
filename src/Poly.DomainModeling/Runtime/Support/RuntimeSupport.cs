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
            .. PortSupport.Build(),
        ]);

    /// <summary>Every support type definition, in dependency-neutral declaration order.</summary>
    internal static IReadOnlyList<TypeDefinitionNode> Types => All.Value;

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
}
