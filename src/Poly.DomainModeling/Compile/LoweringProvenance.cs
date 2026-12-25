using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Compile;

/// <summary>
/// Diagnostic-only source map for a lowered module: every emitted lowered type and method records the
/// domain element it came from and, when known, the source location of that element. Built during
/// lowering, retained beside the cached module and on <see cref="CompiledDomain"/>, and read by
/// produce-stage diagnostics to map a lowered node back to the authored domain element. Never changes
/// lowered semantics, printed output, or node identity. A module with no provenance resolves nothing,
/// so callers fall back to the existing domain path or unplaced finding instead of inventing a path.
/// </summary>
public sealed class LoweringProvenance {
    internal readonly record struct Anchor(string ElementPath, SourceLocation? Location = null);

    private readonly Dictionary<(string Type, string Method), Anchor> _methods = new();
    private readonly Dictionary<string, Anchor> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<Node, Anchor> _nodes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SourceLocation, Anchor> _locations = new();

    internal LoweringProvenance() { }

    private bool IsEmpty => _types.Count == 0 && _methods.Count == 0 && _nodes.Count == 0 && _locations.Count == 0;

    internal void AddType(string typeName, string elementPath, SourceLocation? location = null) {
        if (string.IsNullOrEmpty(typeName) || string.IsNullOrEmpty(elementPath))
            return;
        _types[typeName] = new Anchor(elementPath, Usable(location));
    }

    internal void AddMethod(string typeName, string methodName, string elementPath, SourceLocation? location = null) {
        if (string.IsNullOrEmpty(typeName) || string.IsNullOrEmpty(methodName) || string.IsNullOrEmpty(elementPath))
            return;
        _methods[(typeName, methodName)] = new Anchor(elementPath, Usable(location));
    }

    internal void AddNode(Node node, string elementPath, SourceLocation? location = null) {
        ArgumentNullException.ThrowIfNull(node);
        if (string.IsNullOrEmpty(elementPath))
            return;
        var anchor = new Anchor(elementPath, Usable(location));
        _nodes[node] = anchor;
        if (Usable(node.Location) is { } nodeLocation)
            _locations[nodeLocation] = anchor;
    }

    internal void AnchorSubtree(Node? node, string elementPath, SourceLocation? location = null) {
        if (node is null || string.IsNullOrEmpty(elementPath))
            return;
        var anchor = new Anchor(elementPath, Usable(location));
        _nodes[node] = anchor;
        if (Usable(node.Location) is { } rootLocation)
            _locations[rootLocation] = anchor;
        foreach (var child in node.Children)
            Walk(child);
        void Walk(Node current) {
            // Only the subtree root takes a node anchor; descendants inherit it by traversal, so a node
            // instance shared with another subtree cannot pull that subtree onto this path. Every located
            // descendant still maps its source location to this anchor for rewritten trees.
            if (Usable(current.Location) is { } nodeLocation)
                _locations[nodeLocation] = anchor;
            foreach (var child in current.Children)
                Walk(child);
        }
    }

    internal void AnchorNodes(IEnumerable<Node> nodes, string elementPath, SourceLocation? location = null) {
        foreach (var node in nodes)
            AnchorSubtree(node, elementPath, location);
    }

    /// <summary>
    /// Resolves <paramref name="node"/> inside <paramref name="module"/> to its source domain element
    /// path and the nearest recorded source location: the node's own location when it carries one,
    /// else the nearest located ancestor in the lowered tree, else the enclosing method/policy/action
    /// anchor. Returns false when the node has no provenance (a hand-built or injected module), so the
    /// caller keeps its existing fail-closed fallback. To resolve many nodes of one module, use
    /// <see cref="Index"/> once instead.
    /// </summary>
    public bool TryResolve(
        IReadOnlyList<TypeDefinitionNode> module,
        Node node,
        out string elementPath,
        out SourceLocation? location) =>
        Index(module).TryResolve(node, out elementPath, out location);

    /// <summary>
    /// One walk of <paramref name="module"/> that answers <see cref="ModuleIndex.TryResolve"/> for every
    /// node in it, as <see cref="TryResolve(IReadOnlyList{TypeDefinitionNode}, Node, out string, out SourceLocation?)"/>
    /// would. The index is a snapshot: it does not see nodes added to the module afterwards.
    /// </summary>
    public ModuleIndex Index(IReadOnlyList<TypeDefinitionNode> module) {
        ArgumentNullException.ThrowIfNull(module);
        var entries = new Dictionary<Node, (Anchor? Anchor, SourceLocation? Nearest)>(ReferenceEqualityComparer.Instance);
        if (!IsEmpty) {
            foreach (var type in module)
                Record(entries, type, type.Name, null, null);
        }
        return new ModuleIndex(this, entries);
    }

    /// <summary>
    /// The resolution of every node in one module, from <see cref="Index"/>. A node reached by more than
    /// one path resolves at its first visit in module order, depth first.
    /// </summary>
    public sealed class ModuleIndex {
        private readonly LoweringProvenance _owner;
        private readonly Dictionary<Node, (Anchor? Anchor, SourceLocation? Nearest)> _entries;

        internal ModuleIndex(LoweringProvenance owner, Dictionary<Node, (Anchor? Anchor, SourceLocation? Nearest)> entries) {
            _owner = owner;
            _entries = entries;
        }

        /// <summary>
        /// The source domain element path and nearest recorded source location of <paramref name="node"/>;
        /// false when the module does not hold it or it has no provenance.
        /// </summary>
        public bool TryResolve(Node node, out string elementPath, out SourceLocation? location) {
            ArgumentNullException.ThrowIfNull(node);
            if (_entries.TryGetValue(node, out var entry))
                return _owner.ResolveAt(entry.Anchor, entry.Nearest, out elementPath, out location);
            elementPath = "";
            location = null;
            return false;
        }
    }

    private void Record(
        Dictionary<Node, (Anchor? Anchor, SourceLocation? Nearest)> entries,
        Node current,
        string typeName,
        Anchor? inherited,
        SourceLocation? inheritedLocation) {
        var anchor = inherited;
        if (current is TypeDefinitionNode type && _types.TryGetValue(type.Name, out var typeAnchor))
            anchor = typeAnchor;
        if (current is MethodDefinitionNode method && _methods.TryGetValue((typeName, method.Name), out var methodAnchor))
            anchor = methodAnchor;
        if (current is MethodDefinitionNode && anchor is { Location: { } methodLocation })
            inheritedLocation = methodLocation;

        if (_nodes.TryGetValue(current, out var nodeAnchor))
            anchor = nodeAnchor;
        if (nodeAnchor.Location is { } anchorLocation)
            inheritedLocation = anchorLocation;

        var nearest = Usable(current.Location) ?? inheritedLocation;
        // The first visit wins, as a depth-first search for the node would stop there. That visit already walked the
        // node's whole subtree, so a later visit has nothing new to record below it.
        if (!entries.TryAdd(current, (anchor, nearest)))
            return;

        foreach (var child in current.Children)
            Record(entries, child, typeName, anchor, nearest);
    }

    private bool ResolveAt(Anchor? anchor, SourceLocation? nearest, out string elementPath, out SourceLocation? location) {
        if (nearest is { } at && _locations.TryGetValue(at, out var located))
            anchor = located;
        if (anchor is not { } resolved) {
            elementPath = "";
            location = null;
            return false;
        }
        elementPath = resolved.ElementPath;
        location = nearest ?? resolved.Location;
        return true;
    }

    private static SourceLocation? Usable(SourceLocation? location) =>
        location is { Line: > 0, Column: > 0 } value ? value : null;
}
