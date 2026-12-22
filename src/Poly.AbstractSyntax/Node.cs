namespace Poly.AbstractSyntax;

/// <summary>
/// Base class for abstract syntax tree nodes.
/// Nodes are pure data structures with no semantic responsibility.
/// Type information is resolved by semantic analysis passes.
/// Each node has a stable identifier for metadata storage.
/// </summary>
public closed record Node {
    /// <summary>A node with a fresh identity.</summary>
    protected Node() { }

    /// <summary>
    /// The copy a <c>with</c> expression starts from: a new node with a new identity at the same
    /// <see cref="Location"/>. A rewrite that means "the same node, changed" says so with
    /// <c>with { Id = original.Id }</c>.
    /// </summary>
    protected Node(Node original) {
        ArgumentNullException.ThrowIfNull(original);
        // A record's copy constructor does not run property initializers.
        Id = NodeId.NewId();
        Location = original.Location;
    }

    /// <summary>
    /// Stable identifier for this node, unique per construction and per <c>with</c> copy.
    /// Used as key for metadata storage and caching.
    /// </summary>
    public NodeId Id { get; init; } = NodeId.NewId();

    /// <summary>
    /// Where a front end read this node, or null for a node built by hand or by a pass.
    /// Travels with <c>with</c> copies, unlike <see cref="Id"/>; printers ignore it.
    /// </summary>
    public SourceLocation? Location { get; init; }

    /// <summary>
    /// Owned child nodes of this node. Never contains null: a kind with an optional child
    /// leaves it out (see <see cref="Present"/>).
    /// </summary>
    public virtual IEnumerable<Node> Children => [];

    /// <summary>
    /// The given children with the absent (null) ones left out, in order. For a kind whose
    /// children include optional members.
    /// </summary>
    protected static Node[] Present(params ReadOnlySpan<Node?> children) {
        var count = 0;
        foreach (var child in children) {
            if (child is not null)
                count++;
        }
        if (count == 0)
            return [];

        var present = new Node[count];
        var index = 0;
        foreach (var child in children) {
            if (child is not null)
                present[index++] = child;
        }
        return present;
    }

    /// <summary>
    /// Compact representation for VM trace output.
    /// Override to provide a shorter description than <see cref="object.ToString"/>.
    /// </summary>
    public virtual string ToTraceString() => ToString() ?? GetType().Name;
}