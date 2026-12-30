using Poly.Interpretation;
using Poly.DomainModeling.Runtime.Support;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Compile;

/// <summary>
/// Read-only name lookup over one catalog's entity and scaffolding trees.
/// Built from the catalog as it stands; later registrations are not visible.
/// </summary>
public sealed class CatalogIndex {
    private readonly ArtifactCatalog _catalog;
    private readonly Dictionary<string, Artifact> _trees;
    private readonly IReadOnlyList<TypeDefinitionNode> _types;

    public CatalogIndex(ArtifactCatalog catalog) {
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
        AsyncSubscriptionHookInterfaces = catalog.AsyncSubscriptionHookInterfaces;
        NeededCompositePolicyMethods = catalog.NeededCompositePolicyMethods;
        var trees = new Dictionary<string, Artifact>(StringComparer.Ordinal);
        foreach (var artifact in catalog.Artifacts) {
            var id = artifact.Descriptor.Id;
            if (id.Type == "entity")
                trees[id.Segments[^1]] = artifact;
            else if (id.Type == "scaffolding")
                trees.TryAdd(id.Segments[^1], artifact);
        }
        _trees = trees;
        var types = new List<TypeDefinitionNode>();
        foreach (var artifact in catalog.Artifacts) {
            var id = artifact.Descriptor.Id;
            if (id.Type is not ("entity" or "scaffolding"))
                continue;
            if (artifact.Payload is IReadOnlyList<TypeDefinitionNode> listed)
                types.AddRange(listed);
        }
        _types = types;
    }

    /// <summary>Every entity and scaffolding type definition in the catalog, in artifact order.</summary>
    public IReadOnlyList<TypeDefinitionNode> AllTypes() => _types;

    /// <summary>The catalog's emit-stage cross-domain access plan, when one is attached.</summary>
    public CrossDomainAccessPlan? CrossDomainPlan => _catalog.CrossDomainPlan;

    /// <summary>Contract-event handler interfaces the host printer treats as async for this catalog.</summary>
    public IReadOnlySet<string> AsyncSubscriptionHookInterfaces { get; }

    /// <summary>Composite-key policy queries the workspace cross-domain adapters reference, or null for all.</summary>
    public IReadOnlySet<string>? NeededCompositePolicyMethods { get; }

    /// <summary>
    /// The entity or scaffolding tree whose last path segment is <paramref name="name"/>, or null.
    /// When an entity and the domain share a name, the entity tree.
    /// </summary>
    public Artifact? Tree(string name) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _trees.GetValueOrDefault(name);
    }

    /// <summary>The method with this name on <paramref name="treeName"/>'s tree, or null.</summary>
    public MethodDefinitionNode? Method(string treeName, string methodName) {
        ArgumentException.ThrowIfNullOrEmpty(treeName);
        ArgumentException.ThrowIfNullOrEmpty(methodName);
        if (Tree(treeName)?.Payload is not IReadOnlyList<TypeDefinitionNode> types)
            return null;
        foreach (var type in types) {
            foreach (var method in type.Methods ?? []) {
                if (string.Equals(method.Name, methodName, StringComparison.Ordinal))
                    return method;
            }
        }
        return null;
    }

    /// <summary>The property with this name on <paramref name="treeName"/>'s tree, or null.</summary>
    public PropertyDefinitionNode? Navigation(string treeName, string memberName) {
        ArgumentException.ThrowIfNullOrEmpty(treeName);
        ArgumentException.ThrowIfNullOrEmpty(memberName);
        if (Tree(treeName)?.Payload is not IReadOnlyList<TypeDefinitionNode> types)
            return null;
        foreach (var type in types) {
            foreach (var property in type.Properties ?? []) {
                if (string.Equals(property.Name, memberName, StringComparison.Ordinal))
                    return property;
            }
        }
        return null;
    }

    /// <summary>
    /// True when any lowered method in this catalog depends on the in-process
    /// storage port. The host context implements the port only for those domains.
    /// </summary>
    public bool RequiresStoragePort {
        get {
            foreach (var artifact in _trees.Values) {
                if (artifact.Payload is not IReadOnlyList<TypeDefinitionNode> types)
                    continue;
                foreach (var type in types) {
                    foreach (var method in type.Methods ?? []) {
                        foreach (var parameter in method.Parameters ?? []) {
                            if (RuntimeSupport.IsStoragePort(parameter.TypeReference))
                                return true;
                        }
                    }
                }
            }
            return false;
        }
    }
}