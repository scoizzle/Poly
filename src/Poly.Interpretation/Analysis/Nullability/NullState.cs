using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;

namespace Poly.Interpretation.Analysis.Nullability;

/// <summary>
/// The closed null-state a reference value may be in at a program point. The lattice is a chain:
/// <see cref="NotNull"/> is the most precise proof, <see cref="MaybeNull"/> says the value may be null,
/// and <see cref="Unknown"/> is the top (no fact, default-safe). <see cref="NullState.Unknown"/> is
/// the enum default so an absent fact never claims a value is non-null.
/// </summary>
public enum NullState {
    /// <summary>No fact is known; default-safe, treated as possibly null by <see cref="NullStates.MayBeNull"/>.</summary>
    Unknown = 0,
    /// <summary>The value is proven non-null on every path reaching the point.</summary>
    NotNull = 1,
    /// <summary>The value may be null (including a definitely-null literal, which this model also records here).</summary>
    MaybeNull = 2,
}

/// <summary>
/// The closed transitions and lattice of <see cref="NullState"/>. Every operation normalizes an
/// out-of-range value to <see cref="NullState.Unknown"/>, so no caller can manufacture a stronger
/// fact from an unknown one.
/// </summary>
public static class NullStates {
    /// <summary>Maps any out-of-range enum value to <see cref="NullState.Unknown"/> (fail closed).</summary>
    public static NullState Normalize(NullState state) => state switch {
        NullState.NotNull => NullState.NotNull,
        NullState.MaybeNull => NullState.MaybeNull,
        _ => NullState.Unknown,
    };

    /// <summary>True only for a proven <see cref="NullState.NotNull"/> fact; unknown is not non-null.</summary>
    public static bool IsNotNull(NullState state) => Normalize(state) == NullState.NotNull;

    /// <summary>True when the value may be null: <see cref="NullState.MaybeNull"/> or <see cref="NullState.Unknown"/>.</summary>
    public static bool MayBeNull(NullState state) => !IsNotNull(state);

    /// <summary>
    /// Joins two path states at a merge point. The order is <c>NotNull &lt; MaybeNull &lt; Unknown</c>:
    /// merging two provable paths keeps the stronger fact, any maybe-null path yields maybe-null, and
    /// any unknown path loses both proofs (unknown is top).
    /// </summary>
    public static NullState Join(NullState left, NullState right) {
        left = Normalize(left);
        right = Normalize(right);
        if (left == NullState.Unknown || right == NullState.Unknown)
            return NullState.Unknown;
        if (left == NullState.MaybeNull || right == NullState.MaybeNull)
            return NullState.MaybeNull;
        return NullState.NotNull;
    }
}

/// <summary>The flow pass's null-state fact for one node: an expression's result, or a binding's state at a use.</summary>
/// <param name="State">The closed null state.</param>
public sealed record NullStateMetadata(NullState State) : IAnalysisMetadata;

/// <summary>
/// The flow environment after one statement, branch body or loop, keyed by the declaration node id
/// of each tracked local or parameter. Query it through <see cref="NullFlowAnalysisExtensions"/>.
/// </summary>
/// <param name="States">The immutable snapshot of declaration-node id to state.</param>
public sealed record NullFlowPointMetadata(IReadOnlyDictionary<NodeId, NullState> States) : IAnalysisMetadata;
