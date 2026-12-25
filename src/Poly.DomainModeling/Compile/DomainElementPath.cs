using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Compile;

/// <summary>
/// Builds the written name path of a domain element (the same path shape as
/// <see cref="ArtifactId.Path"/>), used by analysis findings.
/// </summary>
public static class DomainElementPath {
    /// <summary>
    /// Walks <paramref name="domain"/> for <paramref name="node"/> and returns the path of
    /// named ancestors ending at the nearest named node on that walk. When the node is not
    /// found under the domain, returns the domain name alone (fail closed to a real path).
    /// </summary>
    public static string Resolve(Domain domain, Node node) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(node);
        if (ReferenceEquals(domain, node))
            return domain.Name;

        var path = new List<string> { domain.Name };
        if (Walk(domain, node, path))
            return string.Join('/', path);
        return domain.Name;
    }

    /// <summary>
    /// One walk of <paramref name="domain"/> that answers <see cref="Paths.Resolve"/> for every node in it, as
    /// <see cref="Resolve(Domain, Node)"/> would: for placing many nodes of one domain without walking it per node.
    /// The index is a snapshot of the domain it was built from.
    /// </summary>
    public static Paths Index(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var paths = new Dictionary<Node, string>(ReferenceEqualityComparer.Instance);
        Record(domain, domain.Name, paths);
        return new Paths(domain, paths);
    }

    /// <summary>The element path of every node in one domain, from <see cref="Index"/>.</summary>
    public sealed class Paths {
        private readonly Domain _domain;
        private readonly Dictionary<Node, string> _paths;

        internal Paths(Domain domain, Dictionary<Node, string> paths) {
            _domain = domain;
            _paths = paths;
        }

        /// <summary>The path <see cref="Resolve(Domain, Node)"/> gives <paramref name="node"/> in the indexed domain.</summary>
        public string Resolve(Node node) {
            ArgumentNullException.ThrowIfNull(node);
            if (ReferenceEquals(_domain, node))
                return _domain.Name;
            return _paths.TryGetValue(node, out var path) ? path : _domain.Name;
        }
    }

    private static void Record(Node current, string currentPath, Dictionary<Node, string> paths) {
        foreach (var child in current.Children) {
            var named = NameOf(child);
            var childPath = named is null ? currentPath : $"{currentPath}/{named}";
            // The first visit wins, as Walk stops there; that visit already recorded the node's whole subtree.
            if (paths.TryAdd(child, childPath))
                Record(child, childPath, paths);
        }
    }

    private static bool Walk(Node current, Node target, List<string> path) {
        foreach (var child in current.Children) {
            var named = NameOf(child);
            if (named is not null)
                path.Add(named);
            if (ReferenceEquals(child, target))
                return true;
            if (Walk(child, target, path))
                return true;
            if (named is not null)
                path.RemoveAt(path.Count - 1);
        }
        return false;
    }

    private static string? NameOf(Node node) => node is DomainMember member ? member.Name : null;
}