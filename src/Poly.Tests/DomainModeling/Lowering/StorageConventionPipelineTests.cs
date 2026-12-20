using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Extensions.Storage.Sqlite;
using Poly.Extensions.Storage.SqlServer;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1238: a storage convention registered after persistence/vendor library registration
/// is part of the session's analysis and emission, not an ignored Register-time snapshot.
/// </summary>
public class StorageConventionPipelineTests {
    private const string PrefixId = "prefix";

    private sealed class PrefixConvention : IStorageConvention {
        public StorageEntity? ProjectEntity(Entity entity, StorageEntity baseline) => null;

        public StorageColumn? ProjectColumn(Property property, StorageColumn baseline) =>
            new StorageColumn(
                baseline.Source,
                baseline.ColumnType,
                baseline.ClrTypeName,
                baseline.IsEnum,
                baseline.IsRequired,
                baseline.HasDefault,
                baseline.IsUnique,
                baseline.MaxLength,
                columnName: "p_" + baseline.ColumnName);
    }

    private sealed class PrefixLibrary : IDomainLibrary {
        public string Id => PrefixId;

        public void Register(SessionBuilder builder) =>
            builder.AddStorageConvention(new PrefixConvention());
    }

    [Test]
    [Arguments("sqlite", "TEXT")]
    [Arguments("sqlserver", "nvarchar(max)")]
    public async Task LibrarySuppliedConvention_AppliesThroughCompiler_WithVendorType(
        string vendor, string columnType) {
        var catalog = ProductCatalog.Catalog.With(new PrefixLibrary());
        var options = new SessionOptions(catalog, ProductCatalog.ImplicitIds) {
            HostIds = [PrefixId],
        };
        var compiled = new PolyCompiler(catalog, options).Compile($$"""
            domain PrefixShop
            uses {{vendor}}

            Item: entity {
              Name: Text
            }
            """);

        var errors = string.Join("; ", compiled.Diagnostics.Where(d => d.IsError).Select(d => d.Message));
        await Assert.That(errors).IsEmpty();
        await Assert.That(compiled.Session!.StorageConventions.OfType<PrefixConvention>().Count()).IsEqualTo(1);
        var db = compiled.Files.Single(file => file.FileName == "PrefixShopDbContext.cs").Source;
        await Assert.That(db).Contains($".HasColumnName(\"p_name\").HasColumnType(\"{columnType}\")");
        await Assert.That(db).DoesNotContain("HasColumnName(\"name\")");
    }

    [Test]
    public async Task EmptyExtensions_SessionBoundAnalysis_AppliesVendorTypeMapsAndConventions() {
        var session = SessionBuilder.CreateEmpty()
            .WithHostTargetTypeSystem(CSharpTypeSystem.Shared)
            .LoadCore()
            .LoadTemporal()
            .Load(new StorageFacetLibrary())
            .Load(new SqliteLibrary(new DbContextArtifactContributor()))
            .AddStorageConvention(new PrefixConvention())
            .Build();

        var changes = new PolyDslParser("""
            domain PrefixBare
            uses sqlite

            Item: entity {
              Name: Text
            }
            """, session).Parse();
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", []))
            .ApplyAndAnalyze(changes, session: session);
        await Assert.That(outcome.Succeeded).IsTrue();

        var stripped = outcome.Root! with { Extensions = [] };
        var analysis = session.Analyze(stripped);
        var storage = analysis.GetMetadata<StorageMappingMetadata>(stripped)?.Storage;
        await Assert.That(storage).IsNotNull();
        var name = storage!.Entities.Single().Columns.Single(column => column.Name == "Name");
        await Assert.That(name.ColumnName).IsEqualTo("p_name");
        await Assert.That(name.ColumnType).IsEqualTo("TEXT");
    }

    [Test]
    public async Task SqlServer_LatePrefixConvention_FittingFinalName_AppliesInOrder() {
        var longName = new string('A', 126);
        var catalog = ProductCatalog.Catalog.With(new PrefixLibrary());
        var options = new SessionOptions(catalog, ProductCatalog.ImplicitIds) {
            HostIds = [PrefixId],
        };
        var compiled = new PolyCompiler(catalog, options).Compile($$"""
            domain PrefixLong
            uses sqlserver

            Item: entity {
              Name: Text column("{{longName}}")
            }
            """);

        var errors = string.Join("; ", compiled.Diagnostics.Where(d => d.IsError).Select(d => d.Message));
        await Assert.That(errors).IsEmpty();
        var conventions = compiled.Session!.StorageConventions;
        await Assert.That(conventions.Count).IsEqualTo(2);
        await Assert.That(conventions[0]).IsTypeOf<SqlServerIdentifierConvention>();
        await Assert.That(conventions[1]).IsTypeOf<PrefixConvention>();
        var db = compiled.Files.Single(file => file.FileName == "PrefixLongDbContext.cs").Source;
        await Assert.That(db).Contains($".HasColumnName(\"p_{longName}\").HasColumnType(\"nvarchar(max)\")");
    }

    [Test]
    public async Task SqlServer_LatePrefixConvention_OverlongFinalName_FailsClosedThroughCompiler() {
        var longName = new string('A', 127);
        var catalog = ProductCatalog.Catalog.With(new PrefixLibrary());
        var options = new SessionOptions(catalog, ProductCatalog.ImplicitIds) {
            HostIds = [PrefixId],
        };
        var compiled = new PolyCompiler(catalog, options).Compile($$"""
            domain PrefixTooLong
            uses sqlserver

            Item: entity {
              Name: Text column("{{longName}}")
            }
            """);

        await Assert.That(compiled.Succeeded).IsFalse();
        await Assert.That(compiled.Diagnostics.Any(d => d.IsError)).IsTrue();
        await Assert.That(compiled.Files).IsEmpty();
    }

    [Test]
    public async Task ConventionAddedAfterVendorLoad_AppliesThroughSessionPipelineAndEmit() {
        var session = SessionBuilder.CreateEmpty()
            .WithHostTargetTypeSystem(CSharpTypeSystem.Shared)
            .LoadCore()
            .LoadTemporal()
            .Load(new StorageFacetLibrary())
            .Load(new SqliteLibrary(new DbContextArtifactContributor()))
            .AddStorageConvention(new PrefixConvention())
            .Build();

        var changes = new PolyDslParser("""
            domain PrefixRuntime
            uses sqlite

            Item: entity {
              Name: Text
            }
            """, session).Parse();
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", []))
            .ApplyAndAnalyze(changes, session: session);
        await Assert.That(outcome.Succeeded).IsTrue();

        var files = session.Emit(outcome.Root!, outcome.Analysis.RequireClean());
        var db = files.Single(file => file.FileName == "PrefixRuntimeDbContext.cs").Source;
        await Assert.That(db).Contains(".HasColumnName(\"p_name\").HasColumnType(\"TEXT\")");
        await Assert.That(db).DoesNotContain("HasColumnName(\"name\")");
    }
}
