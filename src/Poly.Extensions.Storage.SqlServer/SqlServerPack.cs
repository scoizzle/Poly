using Poly.DomainModeling.Compile;
using Poly.Extensions.Storage;

namespace Poly.Extensions.Storage.SqlServer;

/// <summary>
/// SQL Server persistence library: type-map overrides and identifier-length convention.
/// When constructed with an <see cref="IArtifactContributor"/>, Register adds it
/// (Load-time, not bag invent).
/// </summary>
public sealed class SqlServerLibrary : IDomainLibrary, IStoreVendorLibrary, ILibrarySelectionRuleProvider {
    private readonly IArtifactContributor? _contributor;

    public SqlServerLibrary(IArtifactContributor? contributor = null) {
        _contributor = contributor;
    }

    public string Id => "sqlserver";

    public string StoreVendorId => SqlServerDefaults.Dialect.Name;

    public void Register(SessionBuilder builder) {
        ArgumentNullException.ThrowIfNull(builder);
        var maps = builder.StorageTypeMaps;
        SqlServerDefaults.ApplyTypeMaps(maps);
        builder.AddStorageConvention(new SqlServerIdentifierConvention());
        builder.AddAnalyzer(new StoragePass());
        builder.AddAnalyzer(new PersistenceSurfacePass());
        builder.AddAnalyzer(new GuardSqlPass());
        builder.AddAnalyzer(new QueryLoadPlanPass());
        builder.AddConstraintCompiler(new UniqueConstraintCompiler(Id));
        if (_contributor is not null) {
            builder.AddArtifactContributor(_contributor);
            builder.SessionExtensions.Add(new PackageRequirement(
                "Microsoft.EntityFrameworkCore.SqlServer", PersistenceEmitLibrary.EntityFrameworkCoreVersion));
        }
    }

    /// <summary>Storage's vendor replacement and authoring-facet rule.</summary>
    public IReadOnlyList<ILibrarySelectionRule> SelectionRules => [StorageLibrarySelectionRule.Instance];
}