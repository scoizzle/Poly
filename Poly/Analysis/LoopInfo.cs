namespace Poly.Analysis;

internal enum LoopKind {
    While,
    DoWhile,
    For,
    ForEach,
}

/// <summary>
/// The loop kinds' shared shape, decided once. A pass asks
/// <see cref="TryCreate"/> instead of listing <c>WhileLoop or DoWhileLoop or ForLoop ...</c>.
/// </summary>
internal readonly record struct LoopInfo(
    LoopKind Kind,
    Node Body,
    Node? Condition,
    Node? Increment,
    string? Label) {
    public static bool TryCreate(Node node, out LoopInfo loop) {
        switch (node) {
            case WhileLoop whileLoop:
                loop = new LoopInfo(LoopKind.While, whileLoop.Body, whileLoop.Condition, null, whileLoop.Label);
                return true;
            case DoWhileLoop doWhileLoop:
                loop = new LoopInfo(LoopKind.DoWhile, doWhileLoop.Body, doWhileLoop.Condition, null, doWhileLoop.Label);
                return true;
            case ForLoop forLoop:
                loop = new LoopInfo(LoopKind.For, forLoop.Body, forLoop.Condition, forLoop.Increment, forLoop.Label);
                return true;
            case ForEachLoop forEachLoop:
                loop = new LoopInfo(LoopKind.ForEach, forEachLoop.Body, null, null, forEachLoop.Label);
                return true;
            default:
                loop = default;
                return false;
        }
    }

    public static bool Is(Node node) => node is WhileLoop or DoWhileLoop or ForLoop or ForEachLoop;

    /// <summary>The loop's label when it has one, else null.</summary>
    public static string? LabelOf(Node node) => TryCreate(node, out var loop) ? loop.Label : null;
}