namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// The loops' shared shape, named by the role each part plays: a preamble of loop-scoped
/// declarations, a test before or after each iteration, the body, and work after each
/// iteration. Each loop declares its own members and forwards these to them.
/// </summary>
public interface ILoop {
    /// <summary>The loop body.</summary>
    Node Body { get; }

    /// <summary>The loop's label, when it has one.</summary>
    string? Label { get; }

    /// <summary>Loop-scoped declarations introduced before the first iteration.</summary>
    IReadOnlyList<Node> Preamble { get; }

    /// <summary>The test before each iteration (<c>while</c> / <c>for</c>), when the loop has one.</summary>
    Node? Precondition { get; }

    /// <summary>The test after each iteration (<c>do … while</c>), when the loop has one.</summary>
    Node? Postcondition { get; }

    /// <summary>Work run after each iteration: a <c>for</c> loop's increment.</summary>
    Node? BodySuffix { get; }
}