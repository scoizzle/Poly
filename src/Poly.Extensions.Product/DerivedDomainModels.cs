using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Storage;

namespace Poly.Extensions.Product;

/// <summary>
/// One accessor for the derived product models: storage, aggregate ownership, and behavior.
/// Reads the analysis bags published by the domain pipeline once and owns the entity lookup
/// dictionaries shared by Product contributors and generators.
/// </summary>
public sealed class DerivedDomainModels {
    private readonly Dictionary<string, StorageEntity> _storageLookup;
    private readonly Dictionary<string, BehaviorEntity> _behaviorLookup;
    private readonly Dictionary<string, AggregateEntity> _aggregateLookup;

    /// <summary>Wraps already-built models (public generator constructor compatibility).</summary>
    public DerivedDomainModels(StorageModel storage, BehaviorModel behavior, AggregateModel aggregate) {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(behavior);
        ArgumentNullException.ThrowIfNull(aggregate);

        Storage = storage;
        Behavior = behavior;
        Aggregate = aggregate;
        _storageLookup = storage.Entities.ToDictionary(e => e.Name, StringComparer.Ordinal);
        _behaviorLookup = behavior.Entities.ToDictionary(e => e.Name, StringComparer.Ordinal);
        _aggregateLookup = aggregate.Entities.ToDictionary(e => e.Name, StringComparer.Ordinal);
    }

    /// <summary>
    /// Reads the three published analysis bags and fails closed when any is absent.
    /// </summary>
    public static DerivedDomainModels Require(Domain domain, AnalysisResult analysis) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);

        var storage = analysis.GetMetadata<StorageMappingMetadata>(domain)?.Storage
            ?? throw new InvalidOperationException(
                $"Domain analysis for '{domain.Name}' did not produce {nameof(StorageMappingMetadata)}.");
        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)?.Aggregate
            ?? throw new InvalidOperationException(
                $"Domain analysis for '{domain.Name}' did not produce {nameof(OwnershipAggregateMetadata)}.");
        var behavior = BehaviorMetadata.From(domain, analysis);
        return new DerivedDomainModels(storage, behavior, aggregate);
    }

    public StorageModel Storage { get; }
    public BehaviorModel Behavior { get; }
    public AggregateModel Aggregate { get; }

    public IReadOnlyDictionary<string, StorageEntity> StorageLookup => _storageLookup;
    public IReadOnlyDictionary<string, BehaviorEntity> BehaviorLookup => _behaviorLookup;
    public IReadOnlyDictionary<string, AggregateEntity> AggregateLookup => _aggregateLookup;

    public StorageEntity StorageOf(Entity entity) => _storageLookup[entity.Name];

    public IReadOnlyList<BehaviorAction> BehaviorActionsOf(Entity entity) =>
        _behaviorLookup.TryGetValue(entity.Name, out var behavior) ? behavior.Actions : [];

    public AggregateEntity AggregateOf(Entity entity) => _aggregateLookup[entity.Name];
}
