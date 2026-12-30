using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;

namespace Poly.Extensions.Storage;

/// <summary>
/// Generic persistence emit flag (<c>uses persistence</c>) plus storage mapping.
/// Vendor libraries (<c>sqlite</c>, …) register the same overlay; do not load both.
/// When constructed with an <see cref="IArtifactContributor"/>, Register adds it
/// (Load-time, not bag invent).
/// </summary>
public sealed class PersistenceEmitLibrary : IDomainLibrary, ILibrarySelectionRuleProvider {
    private readonly IArtifactContributor? _contributor;

    public PersistenceEmitLibrary(IArtifactContributor? contributor = null) {
        _contributor = contributor;
    }

    /// <summary>The catalog id of the generic storage library, the one a vendor library replaces.</summary>
    public const string LibraryId = "persistence";

    /// <summary>The EF Core release the generated DbContext compiles against, whichever provider is used.</summary>
    public const string EntityFrameworkCoreVersion = "11.0.0";

    public string Id => LibraryId;

    public void Register(SessionBuilder builder) {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.StorageTypeMaps;
        builder.AddAnalyzer(new StoragePass());
        builder.AddAnalyzer(new PersistenceSurfacePass());
        builder.AddAnalyzer(new GuardSqlPass());
        builder.AddAnalyzer(new QueryLoadPlanPass());
        builder.AddConstraintCompiler(new UniqueConstraintCompiler(Id));
        if (_contributor is not null) {
            builder.AddArtifactContributor(_contributor);
            builder.SessionExtensions.Add(new PackageRequirement("Microsoft.EntityFrameworkCore.Relational", EntityFrameworkCoreVersion));
            builder.SessionExtensions.Add(new PackageRequirement("Microsoft.EntityFrameworkCore.InMemory", EntityFrameworkCoreVersion, HostOnly: true));
        }
    }

    /// <summary>Storage's vendor replacement and authoring-facet rule.</summary>
    public IReadOnlyList<ILibrarySelectionRule> SelectionRules => [StorageLibrarySelectionRule.Instance];
}