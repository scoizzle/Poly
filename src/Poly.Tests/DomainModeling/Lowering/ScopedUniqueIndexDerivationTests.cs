using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.CSharp;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Extensions.Storage.MySql;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Scoped uniqueness (#1626): a derived composite unique index exists only when every write path
/// that can insert or rewrite the child key/FK is covered by the same guard+initializer pairing and
/// every emitted column is indexable; otherwise the guard stays on loaded data and parent concurrency.
/// </summary>
public sealed class ScopedUniqueIndexDerivationTests {
    private const string Guarded = """
        domain Scoped
        uses sqlite

        Ledger: entity key(Id) {
          Id: Text unique length(1, 50) prefixed("led_")
          entries: many Entry
          AddEntry: action (label: Text)
            require none entries where code == label
          {
            create in entries { code: label }
          }
        }

        Entry: entity key(Id) {
          Id: Text unique length(1, 50) prefixed("ent_")
          code: Text length(1, 50)
          ledger: Ledger
        }
        """;

    private static CompileResult Compile(string poly) {
        var catalog = ProductCatalog.Catalog;
        return new PolyCompiler(catalog, new SessionOptions(catalog, ProductCatalog.ImplicitIds)).Compile(poly, "Scoped.poly");
    }

    private static CompileResult CompileMySql(string poly) {
        var catalog = new LibraryCatalog()
            .With(new StorageFacetLibrary())
            .With(new MySqlLibrary(new DbContextArtifactContributor()))
            .WithTargetTypeSystem(CSharpTypeSystem.Shared);
        return new PolyCompiler(catalog, SessionOptions.Bare(catalog)).Compile(poly, "mysql.poly");
    }

    private static StorageModel StorageOf(CompileResult result) =>
        result.Analysis!.GetMetadata<StorageMappingMetadata>(result.Domain!)!.Storage;

    private static async Task<StorageModel> CompilesAndReturnsStorage(string poly) {
        var result = Compile(poly);
        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        return StorageOf(result);
    }

    [Test]
    public async Task GuardedCreate_EmitsScopedUniqueIndex() {
        var storage = await CompilesAndReturnsStorage(Guarded);
        var index = storage.ScopedUniqueIndexes.Single();
        await Assert.That(index.EntityName).IsEqualTo("Entry");
        await Assert.That(index.KeyProperties).IsEquivalentTo(["Code"]);
        await Assert.That(index.Columns.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ChildKeyAssignAction_SkipsDerivedIndex() {
        var storage = await CompilesAndReturnsStorage(Guarded.Replace(
            "  ledger: Ledger\n",
            "  ledger: Ledger\n  Rename: action (newCode: Text) { assign code to newCode }\n",
            StringComparison.Ordinal));
        await Assert.That(storage.ScopedUniqueIndexes).IsEmpty();
    }

    [Test]
    public async Task TwoCreatesInOneAction_OnlyOneGuarded_SkipsDerivedIndex() {
        const string dsl = """
            domain Scoped
            uses sqlite

            Ledger: entity key(Id) {
              Id: Text unique length(1, 50) prefixed("led_")
              entries: many Entry
              AddEntry: action (label: Text, spare: Text)
                require none entries where code == label
              {
                create in entries { code: label }
                create in entries { code: spare }
              }
            }

            Entry: entity key(Id) {
              Id: Text unique length(1, 50) prefixed("ent_")
              code: Text length(1, 50)
              ledger: Ledger
            }
            """;
        var storage = await CompilesAndReturnsStorage(dsl);
        await Assert.That(storage.ScopedUniqueIndexes).IsEmpty();
    }

    [Test]
    public async Task ByTypeCreatePath_SkipsDerivedIndex() {
        const string dsl = """
            domain Scoped
            uses sqlite

            Ledger: entity key(Id) {
              Id: Text unique length(1, 50) prefixed("led_")
              entries: many Entry
              AddEntry: action (label: Text)
                require none entries where code == label
              {
                create in entries { code: label }
              }
              Spawn: action (label: Text) {
                create Entry { code: label }
              }
            }

            Entry: entity key(Id) {
              Id: Text unique length(1, 50) prefixed("ent_")
              code: Text length(1, 50)
              ledger: Ledger optional
            }
            """;
        var storage = await CompilesAndReturnsStorage(dsl);
        await Assert.That(storage.ScopedUniqueIndexes).IsEmpty();
    }

    [Test]
    public async Task CreateInAnotherRelationship_SkipsDerivedIndex() {
        const string dsl = """
            domain Scoped
            uses sqlite

            Ledger: entity key(Id) {
              Id: Text unique length(1, 50) prefixed("led_")
              entries: many Entry
              AddEntry: action (label: Text)
                require none entries where code == label
              {
                create in entries { code: label }
              }
            }

            Other: entity key(Id) {
              Id: Text unique length(1, 50) prefixed("oth_")
              holdings: many Entry via holder
              Hold: action (label: Text) {
                create in holdings { code: label }
              }
            }

            Entry: entity key(Id) {
              Id: Text unique length(1, 50) prefixed("ent_")
              code: Text length(1, 50)
              ledger: Ledger optional
              holder: Other optional
            }
            """;
        var storage = await CompilesAndReturnsStorage(dsl);
        await Assert.That(storage.ScopedUniqueIndexes).IsEmpty();
    }

    [Test]
    public async Task ReferenceChangeLink_OnChild_SkipsDerivedIndex() {
        const string dsl = """
            domain ScopedLink
            Ledger: entity {
              entries: many Entry
              AddEntry: action (label: Text)
                require none entries where code == label
              {
                create in entries { code: label }
              }
              Move: action {
                for e in entries {
                  link entries to e
                }
              }
            }
            Entry: entity {
              code: Text
            }
            """;
        var parsed = new PolyDslParser(dsl).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).Apply(parsed);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.FailureSummary);
        var storage = new StorageAnalyzer(result.Root).Analyze();
        await Assert.That(storage.ScopedUniqueIndexes).IsEmpty();
    }

    [Test]
    [Arguments("sqlserver")]
    [Arguments("mysql")]
    public async Task UnindexableChildKey_SkipsDerivedIndexWithoutDiagnostic(string provider) {
        var dsl = """
            domain ScopedUnindexable
            uses PROVIDER

            Ledger: entity key(Id) {
              Id: Text unique length(1, 50) prefixed("led_")
              entries: many Entry
              AddEntry: action (label: Text)
                require none entries where code == label
              {
                create in entries { code: label }
              }
            }

            Entry: entity key(Id) {
              Id: Text unique length(1, 50) prefixed("ent_")
              code: Text
              ledger: Ledger
            }
            """.Replace("PROVIDER", provider, StringComparison.Ordinal);
        var result = provider == "mysql" ? CompileMySql(dsl) : Compile(dsl);
        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        await Assert.That(result.Diagnostics.Any(d => d.Code == StorageDiagnosticCodes.UnindexableUnique)).IsFalse();
        await Assert.That(StorageOf(result).ScopedUniqueIndexes).IsEmpty();
    }
}
