namespace Poly.Extensions.Product;

/// <summary>
/// One place for the single-query versus split-query thresholds (#1717). SQLite understates the
/// cost of the extra split round trips, so these defaults stay conservative and can be recalibrated
/// for SQL Server without touching the query builder.
/// </summary>
internal static class QueryShapePlanner {
    /// <summary>Estimated fan-out of a collection branch whose row count is not bounded by a Take.</summary>
    internal const int UnboundedBranchEstimate = 8;

    /// <summary>Largest product of collection-branch fan-outs kept in one SQL statement.</summary>
    internal const int MaxSingleQueryFanOut = 16;

    /// <summary>Largest estimated joined row count (fan-out times join depth) kept in one statement.</summary>
    internal const int MaxSingleQueryRows = 64;

    /// <summary>Largest estimated row width in column values kept in one statement.</summary>
    internal const int MaxSingleQueryColumnValues = 512;

    /// <summary>
    /// True when the load should use <c>AsSplitQuery()</c>. Zero or one collection branch always
    /// stays single. Two or more unbounded collection branches split by default. Otherwise the
    /// product of the branch fan-out bounds, the join depth and the selected column width decide.
    /// </summary>
    internal static bool ShouldSplit(int collectionBranchCount, IReadOnlyList<int?> branchBounds, int joinDepth, int columnWidth) {
        if (collectionBranchCount <= 1)
            return false;
        var unbounded = 0;
        long fanOut = 1;
        foreach (var bound in branchBounds) {
            if (bound is null) {
                unbounded++;
                fanOut *= UnboundedBranchEstimate;
            }
            else {
                fanOut *= Math.Max(1, bound.Value);
            }
            if (fanOut > MaxSingleQueryFanOut && unbounded < 2)
                return fanOut > MaxSingleQueryFanOut || columnWidth > MaxSingleQueryColumnValues;
        }
        if (unbounded >= 2 || fanOut > MaxSingleQueryFanOut)
            return true;
        var rows = fanOut * Math.Max(1, joinDepth);
        if (rows > MaxSingleQueryRows)
            return true;
        var columnValues = rows * Math.Max(1, columnWidth);
        return columnValues > MaxSingleQueryColumnValues;
    }
}
