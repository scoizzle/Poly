namespace Poly.Analysis;

/// <summary>
/// The one traversal over <see cref="Node.Children"/>. Every pass that walks the tree
/// enumerates children here, so "a child list" and "skips nulls" are decided once.
/// </summary>
internal static class NodeWalker {
    /// <summary>The node's non-null children, in <see cref="Node.Children"/> order.</summary>
    public static IEnumerable<Node> Children(Node node) {
        foreach (var child in node.Children) {
            if (child is not null)
                yield return child;
        }
    }

    /// <summary>Visits each non-null child, in <see cref="Node.Children"/> order.</summary>
    public static void VisitChildren(Node node, Action<Node> visit) {
        foreach (var child in Children(node))
            visit(child);
    }

    /// <summary>
    /// Folds a value over the node's non-null children in <see cref="Node.Children"/> order.
    /// </summary>
    public static T AggregateChildren<T>(Node node, Func<Node, T> select, Func<T, T, T> combine, T identity) {
        T result = identity;
        foreach (var child in Children(node))
            result = combine(result, select(child));
        return result;
    }

    /// <summary>True when any non-null child satisfies <paramref name="predicate"/>.</summary>
    public static bool AnyChild(Node node, Func<Node, bool> predicate) {
        foreach (var child in Children(node)) {
            if (predicate(child))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when the node or any descendant satisfies <paramref name="predicate"/>. A
    /// <see cref="Lambda"/> or <see cref="TypeDefinitionNode"/> body is a separate scope and is
    /// not entered; the barrier node itself is still tested.
    /// </summary>
    public static bool AnyDescendant(Node node, Func<Node, bool> predicate) {
        if (predicate(node))
            return true;
        if (node is Lambda or TypeDefinitionNode)
            return false;
        foreach (var child in Children(node)) {
            if (AnyDescendant(child, predicate))
                return true;
        }
        return false;
    }

    /// <summary>True when <paramref name="candidate"/> is <paramref name="root"/> or in its subtree.</summary>
    public static bool Contains(Node root, Node candidate) =>
        ReferenceEquals(root, candidate) || AnyChild(root, child => Contains(child, candidate));

    /// <summary>Depth-first pre-order walk of the node and every descendant.</summary>
    public static IEnumerable<Node> DescendantsAndSelf(Node node) {
        var stack = new Stack<Node>();
        stack.Push(node);
        while (stack.Count > 0) {
            var current = stack.Pop();
            yield return current;
            if (current is Lambda or TypeDefinitionNode)
                continue;
            var children = current.Children;
            var buffer = children as IReadOnlyList<Node?> ?? [.. children];
            for (var i = buffer.Count - 1; i >= 0; i--) {
                if (buffer[i] is { } child)
                    stack.Push(child);
            }
        }
    }
}