using Poly.AbstractSyntax;

namespace Poly.AbstractSyntax.Analysis;

public static class NodeReplacementMetadataExtensions {
    /// <summary>
    /// Analysis metadata that substitutes a node with a lowered equivalent during backend processing.
    /// Register via <c>context.SetNodeReplacement()</c> in an <see cref="INodeAnalyzer"/> pass to have
    /// backends transparently compile the replacement instead of the original node.
    /// </summary>
    /// <param name="Replacement">The node that replaces the original in the backend pipeline.</param>
    private sealed record NodeReplacementMetadata(Node Replacement) : IAnalysisMetadata;

    extension(AnalysisContext context) {
        /// <summary>
        /// Registers a node replacement so that backends substitute <paramref name="replacement"/>
        /// in place of <paramref name="node"/> during code generation.
        /// </summary>
        /// <exception cref="ArgumentException">The replacement is, or is itself replaced by, a node with
        /// <paramref name="node"/>'s identity, so the chain would never end.</exception>
        public void SetNodeReplacement(Node node, Node replacement) {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(node);
            ArgumentNullException.ThrowIfNull(replacement);

            for (var next = replacement; next is not null; next = context.GetNodeReplacement(next)) {
                if (next.Id == node.Id)
                    throw new ArgumentException(
                        ReferenceEquals(next, replacement)
                            ? $"A {node.GetType().Name} cannot be replaced by a node with its own identity ({node.Id})."
                            : $"Replacing a {node.GetType().Name} ({node.Id}) with a {replacement.GetType().Name} ({replacement.Id}) closes a replacement cycle.",
                        nameof(replacement));
            }

            context.Metadata.SetForNode(node, new NodeReplacementMetadata(replacement));
        }
    }

    extension(INodeMetadataProvider provider) {
        /// <summary>
        /// Gets the replacement node registered for <paramref name="node"/>, or null if none.
        /// </summary>
        public Node? GetNodeReplacement(Node node) {
            ArgumentNullException.ThrowIfNull(provider);
            ArgumentNullException.ThrowIfNull(node);

            return provider.GetMetadata<NodeReplacementMetadata>(node)?.Replacement;
        }

        public Node GetEffectiveNode(Node node) {
            ArgumentNullException.ThrowIfNull(provider);
            ArgumentNullException.ThrowIfNull(node);

            while (provider.GetNodeReplacement(node) is { } replacement)
                node = replacement;

            return node;
        }
    }
}