namespace Poly.Tests.TestHelpers;

/// <summary>
/// The decision table's recorded exclusions: rows that are deliberately not generated because
/// their inputs cannot be synthesised neutrally. Each exclusion names a real domain entity or
/// action and states why no row is run; the agreement test validates the entries and the
/// coverage check requires every entity and action to have a row or one of these records.
/// </summary>
public static class DecisionTableExclusions {
    /// <summary>Empty for the current corpus; a future exclusion lands here, not in the frozen test file.</summary>
    public static IReadOnlyList<DecisionTableExclusion> All { get; } = [];
}
