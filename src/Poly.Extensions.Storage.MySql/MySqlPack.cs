using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Storage;

namespace Poly.Extensions.Storage.MySql;

/// <summary>
/// MySQL persistence library: vendor type maps via the same host load seam.
/// When constructed with an <see cref="IArtifactContributor"/>, Register adds it
/// (Load-time, not bag invent).
/// </summary>
public sealed class MySqlLibrary : IDomainLibrary, IStoreVendorLibrary, ILibrarySelectionRuleProvider {
    private readonly IArtifactContributor? _contributor;

    public MySqlLibrary(IArtifactContributor? contributor = null) {
        _contributor = contributor;
    }

    public string Id => "mysql";

    public string StoreVendorId => MySqlDefaults.Dialect.Name;

    public void Register(SessionBuilder builder) {
        ArgumentNullException.ThrowIfNull(builder);
        var maps = builder.StorageTypeMaps;
        MySqlDefaults.ApplyTypeMaps(maps);
        builder.AddStorageConvention(new MySqlUniqueKeyConvention());
        builder.AddAnalyzer(new StoragePass());
        builder.AddAnalyzer(new PersistenceSurfacePass());
        builder.AddAnalyzer(new GuardSqlPass());
        builder.AddAnalyzer(new QueryLoadPlanPass());
        builder.AddConstraintCompiler(new UniqueConstraintCompiler(Id));
        if (_contributor is not null)
            builder.AddArtifactContributor(_contributor);
    }

    /// <summary>Storage's vendor replacement and authoring-facet rule.</summary>
    public IReadOnlyList<ILibrarySelectionRule> SelectionRules => [StorageLibrarySelectionRule.Instance];
}

/// <summary>
/// MySQL cannot index an unbounded <c>longtext</c> or <c>blob</c> column as a unique key; a
/// length-bounded Text column is emitted length-bearing (<c>varchar(n)</c>), and a declared
/// bounded type is the author's own choice.
/// </summary>
internal sealed class MySqlUniqueKeyConvention : IStorageConvention {
    public StorageEntity? ProjectEntity(Entity entity, StorageEntity baseline) => null;

    public StorageColumn? ProjectColumn(Property property, StorageColumn baseline) => null;

    public StorageDialect Dialect => MySqlDefaults.Dialect;

    public bool IsUniqueKeyIndexable(StorageColumn column) {
        ArgumentNullException.ThrowIfNull(column);
        return Dialect.IsUniqueKeyIndexable(column);
    }
}
