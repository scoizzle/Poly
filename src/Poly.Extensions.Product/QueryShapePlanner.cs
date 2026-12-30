namespace Poly.Extensions.Product;

/// <summary>
/// Compatibility wrapper for existing Product tests. Query-shape thresholds now live in
/// storage's published query load plan (<see cref="Poly.Extensions.Storage.QueryLoadShapePlanner"/>);
/// Product renders the plan's decision instead of deciding at emit.
/// </summary>
internal static class QueryShapePlanner {
    internal static bool ShouldSplit(int collectionBranchCount, IReadOnlyList<int?> branchBounds, int joinDepth, int columnWidth) =>
        Poly.Extensions.Storage.QueryLoadShapePlanner.ShouldSplit(collectionBranchCount, branchBounds, joinDepth, columnWidth);
}
