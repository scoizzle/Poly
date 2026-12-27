using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Extensions.Storage.MySql;

using Poly.Tests.TestHelpers;

using CompileDiagnostic = Poly.Compilation.CompileDiagnostic;
using CompileResult = Poly.Compilation.CompileResult;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1332–#1336: storage facts have one owner — storage analysis states the emitted table name,
/// column provenance, max length, vendor-key indexability and value-range loss; diagnostics are
/// positioned on the property/entity rather than thrown as internal errors.
/// </summary>
public class StorageProductCorrectnessTests {
    private static CompileResult Compile(string poly) {
        var catalog = ProductCatalog.Catalog;
        var options = new SessionOptions(catalog, ProductCatalog.ImplicitIds);
        return new PolyCompiler(catalog, options).Compile(poly, "test.poly");
    }

    private static CompileResult CompileMySql(string poly) {
        var catalog = new LibraryCatalog()
            .With(new StorageFacetLibrary())
            .With(new MySqlLibrary(new DbContextArtifactContributor()))
            .WithTargetTypeSystem(CSharpTypeSystem.Shared);
        return new PolyCompiler(catalog, SessionOptions.Bare(catalog)).Compile(poly, "mysql.poly");
    }

    private static string DbContext(CompileResult result) =>
        result.Files!.Single(f => f.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;

    private static CompileDiagnostic SingleError(CompileResult result, string code, string path) {
        if (result.Succeeded)
            throw new InvalidOperationException("Expected compile to fail, but it succeeded.");
        var diagnostic = result.Diagnostics.Single(d =>
            d.IsError && d.Code == code && d.Path == path);
        return diagnostic;
    }

    [Test]
    public async Task OpenEndedLength_UniqueText_IsRefusedOnSqlServerWithPositionedDiagnostic() {
        var result = Compile("""
            domain Inventory
            uses sqlserver
            Customer: entity {
              Email: Text unique length(3, )
            }
            """);

        var diagnostic = SingleError(result, StorageDiagnosticCodes.UnindexableUnique, "Inventory/Customer/Email");
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(result.Diagnostics.Any(d =>
            d.IsError && d.Message.Contains("nvarchar(max)", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task UniqueBinary_IsRefusedOnSqlServerWithPositionedDiagnostic() {
        var result = Compile("""
            domain Inventory
            uses sqlserver
            Blob: entity {
              Data: Binary unique
            }
            """);

        var diagnostic = SingleError(result, StorageDiagnosticCodes.UnindexableUnique, "Inventory/Blob/Data");
        await Assert.That(diagnostic.Placed).IsTrue();
    }

    [Test]
    public async Task KeyColumn_UniqueTextWithoutALength_IsRefusedOnSqlServer() {
        var result = Compile("""
            domain Inventory
            uses sqlserver
            Customer: entity key(Code, Region) {
              Code: Text
              Region: Text length(1, 20)
            }
            """);

        var diagnostic = SingleError(result, StorageDiagnosticCodes.UnindexableUnique, "Inventory/Customer/Code");
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Message.Contains("declared key", StringComparison.Ordinal)).IsTrue();
        await Assert.That(diagnostic.Message.Contains("length(1, 255)", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task UniqueUnboundedLongTextAndBlob_AreRefusedOnMySql() {
        var result = CompileMySql("""
            domain Shop
            uses mysql
            Item: entity {
              Name: Text unique
              Data: Binary unique
            }
            """);

        await Assert.That(result.Succeeded).IsFalse();
        var errors = result.Diagnostics.Where(d => d.IsError && d.Code == StorageDiagnosticCodes.UnindexableUnique)
            .Select(d => d.Path).OrderBy(p => p, StringComparer.Ordinal).ToList();
        await Assert.That(errors).IsEquivalentTo(["Shop/Item/Data", "Shop/Item/Name"]);
    }

    [Test]
    public async Task UniqueBoundedText_CompilesOnMySql() {
        var result = CompileMySql("""
            domain Shop
            uses mysql
            Item: entity {
              Name: Text unique length(1, 20)
            }
            """);

        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
    }

    [Test]
    public async Task OpenEndedLength_DoesNotStoreMaxLengthAsSentinel() {
        var result = Compile("""
            domain Inventory
            uses sqlite
            Customer: entity {
              Email: Text length(3, )
            }
            """);
        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        var storage = result.Analysis!.GetMetadata<StorageMappingMetadata>(result.Domain!)!.Storage;
        var email = storage.Entities.Single().Columns.Single(c => c.Name == "Email");
        await Assert.That(email.MaxLength).IsNull();
        await Assert.That(DbContext(result)).DoesNotContain("HasMaxLength");
    }

    [Test]
    public async Task DeclaredColumnType_WithLength_IsEmitted() {
        var result = Compile("""
            domain Shop
            uses sqlite
            Item: entity {
              Code: Text length(1, 10) column("code", "char(10)")
            }
            """);

        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        var db = DbContext(result);
        await Assert.That(db).Contains(".HasColumnName(\"code\").HasColumnType(\"char(10)\")");
        await Assert.That(db).Contains(".HasMaxLength(10)");
    }

    [Test]
    public async Task ExplicitTableName_IsEmittedVerbatim_NotRepluralized() {
        var result = Compile("""
            domain Crm
            uses sqlite
            Person: entity table("Persons") { Name: Text }
            Box: entity table("Boxs") { Name: Text }
            """);

        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        var db = DbContext(result);
        await Assert.That(db).Contains("b.ToTable(\"Persons\")");
        await Assert.That(db).Contains("b.ToTable(\"Boxs\")");
        await Assert.That(db).DoesNotContain("b.ToTable(\"People\")");
        await Assert.That(db).DoesNotContain("b.ToTable(\"Boxes\")");

        var storage = result.Analysis!.GetMetadata<StorageMappingMetadata>(result.Domain!)!.Storage;
        var person = storage.Entities.Single(e => e.Name == "Person");
        await Assert.That(person.TableName).IsEqualTo("Persons");
        await Assert.That(person.TableNameIsDeclared).IsTrue();
        var item = new StorageEntity(
            result.Domain!.Types.OfType<Entity>().Single(e => e.Name == "Box"),
            "id", "int", null, true, null, false, null, null,
            [], [], [], [], [], null);
        await Assert.That(item.TableName).IsEqualTo("Boxes");
        await Assert.That(item.TableNameIsDeclared).IsFalse();
    }

    [Test]
    public async Task SqlServerIdentifierCheck_ValidatesPluralizedTableName() {
        var entityName = new string('A', 125) + "ty"; // pluralized: 129 chars (> 128); raw Name+"s" was 128
        var domain = new Domain("Long", [new Entity(entityName, [], [], [], [])]);
        var ctx = SessionBuilder.CreateEmpty().WithHostTargetTypeSystem(CSharpTypeSystem.Shared)
            .Load(new Poly.DomainModeling.Libraries.Temporal.TemporalLibrary())
            .Load(new StorageFacetLibrary())
            .Load(new Poly.Extensions.Storage.SqlServer.SqlServerLibrary())
            .Build();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            new StorageAnalyzer(domain, typeMaps: ctx.StorageTypeMaps, conventions: ctx.StorageConventions).Analyze());
        await Assert.That(ex!.Message).Contains(entityName[..^1] + "ies");
    }

    [Test]
    public async Task NonTextUnique_SimulatorChecksTheCanonicalValuePerType() {
        var (_, _, exec) = EvolvedDomain.Executable("""
            domain Lab
            uses persistence
            uses temporal
            Counter: entity {
              Code: Number unique
              Stamp: DateTime unique
              Day: Date unique
              Price: Decimal unique
              Move: action (s: DateTime, c: Number) { assign Stamp to s assign Code to c }
            }
            """);
        var stamp = new DateTime(2026, 12, 21, 10, 0, 0, 123, DateTimeKind.Utc);
        Dictionary<string, object?> Row(long code, DateTime at, DateOnly day, decimal price) => new() {
            ["Code"] = code, ["Stamp"] = at, ["Day"] = day, ["Price"] = price,
        };
        var first = exec.Create("Counter", Row(1, stamp, new DateOnly(2026, 12, 21), 1.005m));
        await Assert.That(first.Succeeded).IsTrue().Because(first.Error ?? "");
        var duplicate = exec.Create("Counter", Row(1, stamp.AddMilliseconds(1), new DateOnly(2026, 12, 22), 1.006m));
        await Assert.That(duplicate.Succeeded).IsFalse();
        await Assert.That(duplicate.Error).Contains("Unique constraint violated");

        var second = exec.Create("Counter", Row(2, stamp.AddMilliseconds(1), new DateOnly(2026, 12, 22), 1.006m));
        await Assert.That(second.Succeeded).IsTrue().Because(second.Error ?? "");

        // Assign path uses the same canonical encoder for non-Text keys.
        var moved = exec.Invoke(second.Instance!, "Move", new Dictionary<string, object?> {
            ["s"] = stamp.AddMilliseconds(2), ["c"] = 3L,
        });
        await Assert.That(moved.Succeeded).IsTrue().Because(moved.Error ?? "");
        var collision = exec.Invoke(first.Instance!, "Move", new Dictionary<string, object?> {
            ["s"] = stamp.AddMilliseconds(2), ["c"] = 4L,
        });
        await Assert.That(collision.Succeeded).IsFalse();
        await Assert.That(collision.Error).Contains("Unique constraint violated");
    }

    [Test]
    public async Task SqlServerDecimal_WithoutDeclaredPrecision_IsDiagnosedAtProperty() {
        var result = Compile("""
            domain Shop
            uses sqlserver
            Item: entity {
              Price: Decimal
            }
            """);

        var diagnostic = SingleError(result, StorageDiagnosticCodes.LosslessTypeMapping, "Shop/Item/Price");
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Message).Contains("Decimal");
    }

    [Test]
    public async Task SqlServerDecimal_WithDeclaredPrecision_EmitsDeclaredType() {
        var result = Compile("""
            domain Shop
            uses sqlserver
            Item: entity {
              Price: Decimal column("price", "decimal(38, 28)")
            }
            """);

        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        await Assert.That(DbContext(result)).Contains(".HasColumnType(\"decimal(38, 28)\")");
    }

    [Test]
    public async Task MalformedAnnotations_ArePositionedDiagnosticsNotExceptions() {
        var result = Compile("""
            domain Test
            uses sqlite
            Item: entity {
              Blank: Text column("")
              NotString: Text column(42)
              BadType: Text column("x", 42)
            }
            BadTable: entity table("") { Name: Text }
            """);

        await Assert.That(result.Succeeded).IsFalse();
        var diagnostics = result.Diagnostics.Where(d => d.IsError && d.Code == StorageDiagnosticCodes.InvalidAnnotation).ToList();
        var paths = diagnostics.Select(d => d.Path).OrderBy(p => p, StringComparer.Ordinal).ToList();
        await Assert.That(paths).IsEquivalentTo(["Test/BadTable", "Test/Item/BadType", "Test/Item/Blank", "Test/Item/NotString"]);
        await Assert.That(diagnostics.All(d => d.Placed)).IsTrue();
    }

    [Test]
    public async Task BinaryUnique_AssignEncodesTheSameCanonicalKeyAsCreate() {
        var (_, _, exec) = EvolvedDomain.Executable("""
            domain Lab
            uses persistence
            Blob: entity {
              Name: Text
              Data: Binary unique
              Put: action (d: Binary) { assign Data to d }
            }
            """);
        var a = exec.Create("Blob", new Dictionary<string, object?> { ["Name"] = "a", ["Data"] = new byte[] { 1, 2, 3 } });
        var b = exec.Create("Blob", new Dictionary<string, object?> { ["Name"] = "b", ["Data"] = new byte[] { 4, 5, 6 } });
        await Assert.That(a.Succeeded).IsTrue().Because(a.Error ?? "");
        await Assert.That(b.Succeeded).IsTrue().Because(b.Error ?? "");

        var duplicate = exec.Invoke(b.Instance!, "Put", new Dictionary<string, object?> { ["d"] = new byte[] { 1, 2, 3 } });
        await Assert.That(duplicate.Succeeded).IsFalse();
        await Assert.That(duplicate.Error).Contains("Unique constraint violated");

        var c = exec.Create("Blob", new Dictionary<string, object?> { ["Name"] = "c", ["Data"] = new byte[] { 7, 8, 9 } });
        await Assert.That(c.Succeeded).IsTrue().Because(c.Error ?? "");
        var fresh = exec.Invoke(c.Instance!, "Put", new Dictionary<string, object?> { ["d"] = new byte[] { 10, 11 } });
        await Assert.That(fresh.Succeeded).IsTrue().Because(fresh.Error ?? "");
    }

    private sealed class IncompleteMapLibrary : IDomainLibrary {
        public string Id => "incomplete";

        public void Register(SessionBuilder builder) {
            var maps = builder.StorageTypeMaps;
            maps.OverrideSqlColumnType("Text", "TEXT");
            maps.MarkComplete();
            builder.AddAnalyzer(new StoragePass());
            builder.AddAnalyzer(new PersistenceSurfacePass());
        }
    }

    [Test]
    public async Task IncompleteTypeMap_MissingType_IsDiagnosedAtProperty() {
        var catalog = new LibraryCatalog()
            .With(new StorageFacetLibrary())
            .With(new IncompleteMapLibrary())
            .WithTargetTypeSystem(CSharpTypeSystem.Shared);
        var options = new SessionOptions(catalog, []) { HostIds = ["incomplete"] };
        var result = new PolyCompiler(catalog, options).Compile("""
            domain Test
            Item: entity {
              Name: Text
              Qty: Number
            }
            """, "incomplete.poly");

        await Assert.That(result.Succeeded).IsFalse();
        var diagnostic = result.Diagnostics.Single(d =>
            d.IsError && d.Code == StorageDiagnosticCodes.UnresolvedTypeMapping && d.Path == "Test/Item/Qty");
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Message).Contains("Number");
    }
}
