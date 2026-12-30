using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Storage;

namespace Poly.Extensions.Storage.Sqlite;

/// <summary>
/// SQLite persistence library: vendor type-map overrides through the host load seam.
/// Id is <c>sqlite</c>.
/// When constructed with an <see cref="IArtifactContributor"/>, Register adds it
/// (Load-time, not bag invent).
/// </summary>
public sealed class SqliteLibrary : IDomainLibrary, IStoreVendorLibrary, ILibrarySelectionRuleProvider {
    private readonly IArtifactContributor? _contributor;

    public SqliteLibrary(IArtifactContributor? contributor = null) {
        _contributor = contributor;
    }

    public string Id => "sqlite";

    public string StoreVendorId => SqliteDefaults.Dialect.Name;

    public void Register(SessionBuilder builder) {
        ArgumentNullException.ThrowIfNull(builder);
        var maps = builder.StorageTypeMaps;
        SqliteDefaults.ApplyTypeMaps(maps);
        builder.AddStorageConvention(new SqliteDialectConvention());
        builder.AddAnalyzer(new StoragePass());
        builder.AddAnalyzer(new PersistenceSurfacePass());
        builder.AddAnalyzer(new GuardSqlPass());
        builder.AddAnalyzer(new QueryLoadPlanPass());
        builder.AddConstraintCompiler(new UniqueConstraintCompiler(Id));
        if (_contributor is not null) {
            builder.AddArtifactContributor(_contributor);
            builder.SessionExtensions.Add(new PackageRequirement(
                "Microsoft.EntityFrameworkCore.Sqlite", PersistenceEmitLibrary.EntityFrameworkCoreVersion));
            // NU1903 GHSA-2m69-gcr7-jv3q: the provider's transitive 2.1.11 is vulnerable; pin past audit.
            builder.SessionExtensions.Add(new PackageRequirement("SQLitePCLRaw.lib.e_sqlite3", "2.1.13"));
        }
    }

    /// <summary>Storage's vendor replacement and authoring-facet rule.</summary>
    public IReadOnlyList<ILibrarySelectionRule> SelectionRules => [StorageLibrarySelectionRule.Instance];
}

/// <summary>Supplies SQLite's SQL dialect facts to storage analysis.</summary>
internal sealed class SqliteDialectConvention : IStorageConvention {
    public StorageEntity? ProjectEntity(Entity entity, StorageEntity baseline) => null;

    public StorageColumn? ProjectColumn(Property property, StorageColumn baseline) => null;

    public StorageDialect Dialect => SqliteDefaults.Dialect;
}
