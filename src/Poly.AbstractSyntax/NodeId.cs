using System.Globalization;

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
    /// chain's analysis CPU. <see cref="FromHash"/> ids are 16 digits and <see cref="FromPosition"/> ids contain
    /// <c>_</c>, so neither collides with these.
    /// </summary>
    public static NodeId NewId() => new(NewIdPrefix + ((ulong)Interlocked.Increment(ref _nextId)).ToString("x16"));

    private static long _nextId;

    private static readonly string NewIdPrefix = ((ulong)Random.Shared.NextInt64()).ToString("x16");

    /// <summary>
    /// Creates a node identifier from source position.
    /// Same position yields the same ID across parses.
    /// </summary>
    /// <param name="line">Source line number (1-based).</param>
    /// <param name="column">Source column number (1-based).</param>
    /// <param name="name">Optional name hint for debugging.</param>
    public static NodeId FromPosition(int line, int column, string? name = null)
        => new(name != null ? $"{name}_{line}_{column}" : $"node_{line}_{column}");

    /// <summary>
    /// The 1-based source position encoded by an id made with <see cref="FromPosition"/>.
    /// Returns false for a synthetic, hash or otherwise unpositioned id.
    /// </summary>
    public bool TryGetPosition(out int line, out int column) {
        line = 0;
        column = 0;
        var value = Value;
        if (string.IsNullOrEmpty(value))
            return false;
        var last = value.LastIndexOf('_');
        if (last <= 0 || last == value.Length - 1)
            return false;
        var second = value.LastIndexOf('_', last - 1);
        if (second < 0 || second == last - 1)
            return false;
        if (!int.TryParse(value.AsSpan(second + 1, last - second - 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var parsedLine)
            || !int.TryParse(value.AsSpan(last + 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var parsedColumn)
            || parsedLine <= 0 || parsedColumn <= 0)
            return false;
        line = parsedLine;
        column = parsedColumn;
        return true;
    }

    /// <summary>
    /// Creates a node identifier from structural hash.
    /// Useful for non-positional sources or when position tracking is unavailable.
    /// </summary>
    public static NodeId FromHash(string content) {
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(content));
        return new(Convert.ToHexString(hashBytes)[..16].ToLowerInvariant());
    }

    /// <summary>
    /// Parses a string into a NodeId.
    /// </summary>
    public static NodeId Parse(string value) {
        ArgumentException.ThrowIfNullOrEmpty(value);
        return new(value);
    }

    /// <summary>
    /// Returns the string representation of this node identifier.
    /// </summary>
    public override string ToString() => Value;

    /// <summary>
    /// Explicit conversion to string for compatibility.
    /// </summary>
    public static explicit operator string(NodeId id) => id.Value;

    public static readonly NodeId Empty = default;
}