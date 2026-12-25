using System.Collections.Concurrent;
using System.Reflection;
using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Ontology;

/// <summary>
/// Structural equality for domain expressions that ignores node identity and source position.
/// Record equality cannot be used: <see cref="Node.Id"/> and a literal's line/column
/// participate. Library-contributed expression nodes are compared by their public properties,
/// so core needs no per-library arm (a temporal <c>Today</c> or <c>DateOperation</c> compares
/// like any other node).
/// </summary>
internal static class DomainExpressionStructuralComparer {
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropertiesByType = new();

    public static bool Equal(DomainExpression a, DomainExpression b) => EqualNodes(a, b);

    /// <summary>A hash consistent with <see cref="Equal"/>: structurally equal expressions hash
    /// alike, ignoring node identity and source position.</summary>
    public static int Hash(DomainExpression expression) => HashNode(expression);

    private static PropertyInfo[] MeaningfulProperties(Type type) =>
        PropertiesByType.GetOrAdd(type, static t => [
            .. t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.GetIndexParameters().Length == 0)
                .Where(property => property.Name is not (nameof(Node.Id) or nameof(Node.Location)
                    or nameof(Node.Children) or "Line" or "Col" or "Position"))
                .OrderBy(property => property.Name, StringComparer.Ordinal)
        ]);

    private static int HashNode(Node node) {
        var hash = new HashCode();
        hash.Add(node.GetType());
        foreach (var property in MeaningfulProperties(node.GetType()))
            hash.Add(HashValue(property.GetValue(node)));
        return hash.ToHashCode();
    }

    private static int HashValue(object? value) {
        switch (value) {
            case null:
                return 0;
            case Node node:
                return HashNode(node);
            case string text:
                return StringComparer.Ordinal.GetHashCode(text);
            case IEnumerable items:
                var hash = new HashCode();
                var count = 0;
                foreach (var item in items) {
                    hash.Add(HashValue(item));
                    count++;
                }
                hash.Add(count);
                return hash.ToHashCode();
            default:
                return value.GetHashCode();
        }
    }

    private static bool EqualNodes(Node? a, Node? b) {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null || a.GetType() != b.GetType())
            return false;

        // Children is the computed walk; the concrete properties carry the same nodes.
        // Id, Location, Line and Col are identity/position, not meaning.
        foreach (var property in MeaningfulProperties(a.GetType())) {
            if (!EqualValues(property.GetValue(a), property.GetValue(b)))
                return false;
        }
        return true;
    }

    private static bool EqualValues(object? a, object? b) {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null)
            return false;
        if (a is Node leftNode && b is Node rightNode)
            return EqualNodes(leftNode, rightNode);
        if (a is string || b is string)
            return Equals(a, b);
        if (a is IEnumerable left && b is IEnumerable right) {
            var leftItems = left.GetEnumerator();
            var rightItems = right.GetEnumerator();
            try {
                while (true) {
                    var hasLeft = leftItems.MoveNext();
                    var hasRight = rightItems.MoveNext();
                    if (hasLeft != hasRight)
                        return false;
                    if (!hasLeft)
                        return true;
                    if (!EqualValues(leftItems.Current, rightItems.Current))
                        return false;
                }
            }
            finally {
                (leftItems as IDisposable)?.Dispose();
                (rightItems as IDisposable)?.Dispose();
            }
        }
        return Equals(a, b);
    }
}