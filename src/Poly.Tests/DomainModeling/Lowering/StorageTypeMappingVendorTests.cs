using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.Extensions.CSharp;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Extensions.Storage.MySql;
using Poly.Extensions.Storage.Sqlite;
using Poly.Extensions.Storage.SqlServer;

using CompileMode = Poly.DslCompiler.CompileMode;
using Compiler = Poly.DslCompiler.DslCompiler;
using DbmsPack = Poly.DslCompiler.DbmsPack;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1236: each vendor dialect's type map is complete and sealed, so every known domain word maps to
/// a valid dialect type and an unmapped word fails closed instead of falling through to generic SQL.
/// </summary>
public class StorageTypeMappingVendorTests {
    private const string DurationDomain = """
        domain SqlProbe
        uses sqlserver
        Job: entity {
          Length: Duration
          Name: Text
        }
        """;

    private static async Task AssertMaps(IReadOnlyDictionary<string, string> expected, Action<TypeMappingRegistry> apply) {
        var registry = new TypeMappingRegistry();
        apply(registry);
        foreach (var pair in expected)
            await Assert.That(registry.ToSqlColumnType(pair.Key)).IsEqualTo(pair.Value);
    }

    [Test]
    public async Task SqlServerTypeMap_MapsEveryKnownDomainWord() {
        await AssertMaps(new Dictionary<string, string> {
            ["Text"] = "nvarchar(max)",
            ["String"] = "nvarchar(max)",
            ["Number"] = "bigint",
            ["Int"] = "bigint",
            ["Int64"] = "bigint",
            ["Int32"] = "int",
            ["Boolean"] = "bit",
            ["Bool"] = "bit",
            ["Decimal"] = "decimal(18,2)",
            ["Float"] = "float",
            ["Double"] = "float",
            ["Guid"] = "uniqueidentifier",
            ["Uuid"] = "uniqueidentifier",
            ["Binary"] = "varbinary(max)",
            ["DateTime"] = "datetime2",
            ["Timestamp"] = "datetime2",
            ["Date"] = "date",
            ["DateOnly"] = "date",
            ["Time"] = "time",
            ["TimeOnly"] = "time",
            ["Duration"] = "time",
            ["TimeSpan"] = "time",
        }, SqlServerDefaults.ApplyTypeMaps);
    }

    [Test]
    public async Task MySqlTypeMap_MapsEveryKnownDomainWord() {
        await AssertMaps(new Dictionary<string, string> {
            ["Text"] = "longtext",
            ["String"] = "longtext",
            ["Number"] = "bigint",
            ["Int"] = "bigint",
            ["Int64"] = "bigint",
            ["Int32"] = "int",
            ["Boolean"] = "tinyint(1)",
            ["Bool"] = "tinyint(1)",
            ["Decimal"] = "decimal(65,30)",
            ["Float"] = "float",
            ["Double"] = "double",
            ["Guid"] = "char(36)",
            ["Uuid"] = "char(36)",
            ["Binary"] = "blob",
            ["DateTime"] = "datetime(6)",
            ["Timestamp"] = "datetime(6)",
            ["Date"] = "date",
            ["DateOnly"] = "date",
            ["Time"] = "time",
            ["TimeOnly"] = "time",
            ["Duration"] = "time(6)",
            ["TimeSpan"] = "time(6)",
        }, MySqlDefaults.ApplyTypeMaps);
    }

    [Test]
    public async Task SqliteTypeMap_MapsEveryKnownDomainWord() {
        await AssertMaps(new Dictionary<string, string> {
            ["Text"] = "TEXT",
            ["String"] = "TEXT",
            ["Number"] = "INTEGER",
            ["Int"] = "INTEGER",
            ["Int64"] = "INTEGER",
            ["Int32"] = "INTEGER",
            ["Boolean"] = "INTEGER",
            ["Bool"] = "INTEGER",
            ["Decimal"] = "TEXT",
            ["Float"] = "REAL",
            ["Double"] = "REAL",
            ["Guid"] = "TEXT",
            ["Uuid"] = "TEXT",
            ["Binary"] = "BLOB",
            ["DateTime"] = "TEXT",
            ["Timestamp"] = "TEXT",
            ["Date"] = "TEXT",
            ["DateOnly"] = "TEXT",
            ["Time"] = "TEXT",
            ["TimeOnly"] = "TEXT",
            ["Duration"] = "TEXT",
            ["TimeSpan"] = "TEXT",
        }, SqliteDefaults.ApplyTypeMaps);
    }

    [Test]
    public async Task SqlServerTypeMap_UnmappedWord_FailsClosed() {
        var registry = new TypeMappingRegistry();
        SqlServerDefaults.ApplyTypeMaps(registry);
        Assert.Throws<InvalidOperationException>(() => registry.ToSqlColumnType("NotADomainWord"));
        await Task.CompletedTask;
    }

    [Test]
    public async Task MySqlTypeMap_UnmappedWord_FailsClosed() {
        var registry = new TypeMappingRegistry();
        MySqlDefaults.ApplyTypeMaps(registry);
        Assert.Throws<InvalidOperationException>(() => registry.ToSqlColumnType("NotADomainWord"));
        await Task.CompletedTask;
    }

    [Test]
    public async Task SqliteTypeMap_UnmappedWord_FailsClosed() {
        var registry = new TypeMappingRegistry();
        SqliteDefaults.ApplyTypeMaps(registry);
        Assert.Throws<InvalidOperationException>(() => registry.ToSqlColumnType("NotADomainWord"));
        await Task.CompletedTask;
    }

    [Test]
    public async Task CompleteMap_Clone_CarriesCompletionState() {
        var registry = new TypeMappingRegistry();
        SqlServerDefaults.ApplyTypeMaps(registry);
        var clone = registry.Clone();
        Assert.Throws<InvalidOperationException>(() => clone.ToSqlColumnType("NotADomainWord"));
        await Assert.That(clone.ToSqlColumnType("Duration")).IsEqualTo("time");
    }

    [Test]
    public async Task UnsealedMap_UnknownWord_KeepsGenericFallback() {
        var registry = new TypeMappingRegistry();
        await Assert.That(registry.ToSqlColumnType("NotADomainWord")).IsEqualTo("varchar");
    }

    [Test]
    public async Task SqlServerCompile_DurationProperty_EmitsTimeNotInterval() {
        var result = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Compile(DurationDomain, CompileMode.Db, DbmsPack.SqlServer);

        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Errors ?? []));
        var db = result.Files!.Single(f => f.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;
        await Assert.That(db).Contains("x.Length).HasColumnName(\"length\").HasColumnType(\"time\")");
        await Assert.That(db).DoesNotContain("interval");
    }

    [Test]
    [Arguments("sqlite")]
    [Arguments("sqlserver")]
    public async Task SealedVendorCompile_ValueTypeProperty_SurfacesDmstr006WithoutThrowing(string vendor) {
        var catalog = ProductCatalog.Create(vendor);
        var compiled = new PolyCompiler(catalog, new SessionOptions(catalog, ProductCatalog.ImplicitIds)).Compile(
            """
            domain Shop
            uses sqlite
            Money: value {
              Amount: Number
              Currency: Text
            }
            Order: entity {
              Bill: Money
            }
            """.Replace("uses sqlite", $"uses {vendor}", StringComparison.Ordinal));

        await Assert.That(compiled.Succeeded).IsFalse();
        await Assert.That(compiled.Diagnostics.Any(d =>
            d.IsError && d.Code == DomainModelDiagnosticCodes.StoredValueTypeProperty)).IsTrue();
    }

    [Test]
    public async Task MySqlCompile_DurationProperty_EmitsTime6NotInterval() {
        var catalog = new LibraryCatalog()
            .With(new MySqlLibrary(new DbContextArtifactContributor()))
            .WithTargetTypeSystem(CSharpTypeSystem.Shared);
        var compiled = new PolyCompiler(catalog, SessionOptions.Bare(catalog))
            .Compile(DurationDomain.Replace("uses sqlserver", "uses mysql", StringComparison.Ordinal));

        await Assert.That(compiled.Succeeded).IsTrue()
            .Because(string.Join("; ", compiled.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        var db = compiled.Files!.Single(f => f.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;
        await Assert.That(db).Contains("x.Length).HasColumnName(\"length\").HasColumnType(\"time(6)\")");
        await Assert.That(db).DoesNotContain("interval");
    }
}
