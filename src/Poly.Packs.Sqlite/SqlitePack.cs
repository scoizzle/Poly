using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Libraries.Storage;

namespace Poly.Packs.Sqlite;

/// <summary>
/// SQLite persistence library: vendor type-map overrides through the host load seam.
/// Id is <c>sqlite</c>.
/// When constructed with an <see cref="IArtifactContributor"/>, Register adds it
/// (Load-time, not bag invent).
/// </summary>
public sealed class SqliteLibrary : IDomainLibrary, ILibrarySelectionRuleProvider {
    private readonly IArtifactContributor? _contributor;

    public SqliteLibrary(IArtifactContributor? contributor = null) {
        _contributor = contributor;
    }

    public string Id => "sqlite";

    public void Register(SessionBuilder builder) {
        ArgumentNullException.ThrowIfNull(builder);
        SqliteDefaults.ApplyTypeMaps(builder.TypeMaps);
        builder.AddAnalyzer(new StoragePass(builder.TypeMaps, builder.StorageConventions));
        builder.AddAnalyzer(new PersistenceSurfacePass());
        builder.AddConstraintCompiler(new UniqueConstraintCompiler(Id));
        if (_contributor is not null)
            builder.AddArtifactContributor(_contributor);
    }

    /// <summary>Storage's vendor replacement and authoring-facet rule.</summary>
    public IReadOnlyList<ILibrarySelectionRule> SelectionRules => [StorageLibrarySelectionRule.Instance];
}