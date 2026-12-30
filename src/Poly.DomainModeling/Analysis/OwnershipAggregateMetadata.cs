using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax.Analysis;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// One owner navigation: <c>SourceEntity.NavName</c> owns <c>TargetEntity</c> (S-12).
/// </summary>
public sealed record OwnedEdge(string SourceEntity, string NavName, string TargetEntity, RelationshipCardinality Cardinality);

/// <summary>
/// Stores ownership hierarchy metadata: which entities own which, and the owner
/// navigations themselves. Produced by <see cref="OwnershipAggregatePass"/>.
/// </summary>
/// <param name="Aggregate">The cross-entity ownership hierarchy.</param>
/// <param name="OwnedEdges">Every owner navigation in declaration order.</param>
public sealed record OwnershipAggregateMetadata(AggregateModel Aggregate, IReadOnlyList<OwnedEdge> OwnedEdges) : IAnalysisMetadata {
    /// <summary>The owner navigations whose target is <paramref name="targetEntity"/>.</summary>
    public IReadOnlyList<OwnedEdge> OwnerEdgesOf(string targetEntity) =>
        OwnedEdges.Where(e => string.Equals(e.TargetEntity, targetEntity, StringComparison.Ordinal)).ToList();

    /// <summary>Maps each entity name to its aggregate root, computed once per analysis.</summary>
    internal IReadOnlyDictionary<string, string> AggregateRoots { get; } = BuildAggregateRoots(Aggregate);

    private static IReadOnlyDictionary<string, string> BuildAggregateRoots(AggregateModel aggregate) {
        var entities = aggregate.Entities
            .GroupBy(static entity => entity.Name, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Last(), StringComparer.Ordinal);
        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entity in entities.Values) {
            var current = entity;
            var visited = new HashSet<string>(StringComparer.Ordinal) { current.Name };
            while (!current.IsRoot && current.AggregateParentName is { } parentName) {
                if (!entities.TryGetValue(parentName, out var parent) || !visited.Add(parent.Name)) {
                    current = entity;
                    break;
                }
                current = parent;
            }
            roots[entity.Name] = current.Name;
        }
        return roots;
    }
}