using Poly.AbstractSyntax;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Lowering;

/// <summary>Source-position helpers lowering uses to anchor a lowered member to its authored element.</summary>
internal static class LoweringSourceLocations {
    /// <summary>
    /// The node's own usable source location, or null when the node itself records none. Used for
    /// containers (entity, type, stage enum, Create, deferral, subscription initializer) whose children
    /// hold their own later locations and must not lend one to the container anchor.
    /// </summary>
    public static SourceLocation? Own(Node? node) =>
        node?.Location is { Line: > 0, Column: > 0 } location ? location : null;

    /// <summary>The first usable source location in <paramref name="node"/> and its descendants, or null.</summary>
    public static SourceLocation? First(Node? node) {
        if (node is null)
            return null;
        if (node.Location is { Line: > 0, Column: > 0 } location)
            return location;
        foreach (var child in node.Children)
            if (First(child) is { } found)
                return found;
        return null;
    }

    /// <summary>The first usable source location among <paramref name="nodes"/>, or null.</summary>
    public static SourceLocation? First(IEnumerable<Node> nodes) {
        foreach (var node in nodes)
            if (First(node) is { } found)
                return found;
        return null;
    }

    /// <summary>The first usable source location among <paramref name="effects"/>, or null.</summary>
    public static SourceLocation? FirstEffect(IEnumerable<Effect> effects) =>
        First(effects.Cast<Node>());

    /// <summary>The action's anchor location: its first located effect, else its first located policy.</summary>
    public static SourceLocation? ForAction(Action action) =>
        FirstEffect(action.Effects)
        ?? First(action.Policies.Select(policy => (Node)policy.Expression));

    /// <summary>The policy's anchor location: its first located expression node.</summary>
    public static SourceLocation? ForPolicy(Policy policy) => First(policy.Expression);

    /// <summary>The domain element path of <paramref name="node"/>: from the path index of the domain this thread is
    /// lowering when <paramref name="domain"/> is that domain, else by walking <paramref name="domain"/>.</summary>
    public static string Path(Domain domain, Node node) =>
        t_lowering is { } scope && ReferenceEquals(scope.Domain, domain)
            ? scope.Resolve(node)
            : DomainElementPath.Resolve(domain, node);

    /// <summary>
    /// Indexes <paramref name="domain"/>'s element paths, on first use, for the lowering pass the returned scope spans on
    /// this thread.
    /// Lowering asks a path for every type, method and anchored subtree it emits, so one walk of the domain replaces a
    /// walk per question. Lowering does not change the domain it reads, so the index answers exactly as a walk would.
    /// </summary>
    public static PathScope IndexPaths(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var outer = t_lowering;
        if (outer is { } current && ReferenceEquals(current.Domain, domain))
            return new PathScope(outer);
        t_lowering = new LoweringPaths(domain);
        return new PathScope(outer);
    }

    /// <summary>Restores the path index that was in force before <see cref="IndexPaths"/>.</summary>
    public readonly struct PathScope : IDisposable {
        private readonly LoweringPaths? _outer;

        internal PathScope(LoweringPaths? outer) => _outer = outer;

        public void Dispose() => t_lowering = _outer;
    }

    /// <summary>The domain a lowering pass reads, indexed on its first path question.</summary>
    internal sealed class LoweringPaths(Domain domain) {
        private DomainElementPath.Paths? _paths;

        public Domain Domain => domain;

        public string Resolve(Node node) => (_paths ??= DomainElementPath.Index(domain)).Resolve(node);
    }

    [ThreadStatic]
    private static LoweringPaths? t_lowering;
}
