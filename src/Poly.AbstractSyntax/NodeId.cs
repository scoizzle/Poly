namespace Poly.AbstractSyntax;

/// <summary>
/// Represents a stable identifier for an AST node.
/// Used as a dictionary key for metadata storage and caching.
/// Identifies a node for metadata storage across analysis runs.
/// </summary>
public readonly record struct NodeId {
    private NodeId(string value) {
        ArgumentException.ThrowIfNullOrEmpty(value);
        Value = value;
    }

    /// <summary>
    /// The string value of the node identifier.
    /// </summary>
    public string Value { get; }

    /// <summary>
    /// Creates a new unique node identifier: 32 lowercase hex digits, the shape of a GUID's <c>"N"</c> format, made
    /// of a random per-process prefix and a monotonically increasing counter, so ids sort in creation order.
    /// Used for synthetic or programmatically-created nodes. Analysis creates transient nodes (interval
    /// constraints) by the thousand, so this is a counter, not a version 7 GUID, which spent 58% of a deep invoke
    /// chain's analysis CPU.
    /// </summary>
    public static NodeId NewId() => new(NewIdPrefix + ((ulong)Interlocked.Increment(ref _nextId)).ToString("x16"));

    private static long _nextId;

    private static readonly string NewIdPrefix = ((ulong)Random.Shared.NextInt64()).ToString("x16");

    /// <summary>
    /// Returns the string representation of this node identifier.
    /// </summary>
    public override string ToString() => Value;

    /// <summary>
    /// Explicit conversion to string for compatibility.
    /// </summary>
    public static explicit operator string(NodeId id) => id.Value;

    /// <summary>The id of no node. Metadata cannot be stored or read under it.</summary>
    public static readonly NodeId Empty = default;
}