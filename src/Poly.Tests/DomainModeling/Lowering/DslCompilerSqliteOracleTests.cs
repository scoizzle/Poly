using Poly.Extensions.Http;
using Poly.Extensions.Posix;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Extensions.Storage.Sqlite;
using Poly.Extensions.Storage.SqlServer;
using Poly.Extensions.TestGeneration;

using CompileMode = Poly.Compilation.CompileMode;
using Compiler = Poly.Compilation.HostCompilation;
using DbmsPack = Poly.Compilation.DbmsPack;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>DslCompiler artifact oracles that happen to use SQLite as the host pack.</summary>
public class DslCompilerSqliteOracleTests {
    private const string SampleDomain = """
        domain Catalog

        Item: public entity {
          Name: Text
          Qty: Number
          Active: Boolean
          CreatedAt: DateTime
        }
        """;

    private static Compiler CompilerWithHttpHost() =>
        new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).AddHostId("http");

    private static string HostSource(Compiler.CompileResult result) =>
        string.Join("\n", result.Files!
            .Where(file => file.FileName == "Program.cs" || file.FileName.EndsWith("Dtos.cs", StringComparison.Ordinal))
            .Select(file => file.Source));

    // The product catalog already carries sqlite; a catalog lacking that id is the only place a
    // caller-supplied SqliteLibrary instance can still load. Compose the other product libraries
    // so the DbContext contributor and C# host target still emit.
    private static LibraryCatalog CatalogWithoutSqlite(string? hostVendor = null) {
        var facets = new StorageFacetLibrary();
        return new LibraryCatalog()
            .With(new TemporalLibrary())
            .With(facets)
            .With(new PersistenceEmitLibrary(new DbContextArtifactContributor()))
            .With(new TestsLibrary())
            .With(new SqlServerLibrary(new DbContextArtifactContributor()))
            .With(new HttpLibrary(new MinimalApiHostArtifactContributor(vendor: hostVendor)))
            .With(new PosixLibrary())
            .WithSeed("authoring", [facets.Id])
            .WithTargetTypeSystem(CSharpTypeSystem.Shared);
    }

    [Test]
    public async Task DslCompiler_OptionalProperty_IsNullableAndASettableCreateDtoMember() {
        var compiler = CompilerWithHttpHost();
        var result = compiler.Compile("""
            domain OptionalHost
            Item: public entity {
              Name: Text
              Note: Text optional
              Qty: Number optional
            }
            """, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue();

        var item = result.Files!.Single(f => f.FileName == "Item.cs").Source;
        await Assert.That(item).Contains("public string Name { get; private set; }");
        await Assert.That(item).Contains("public string? Note { get; private set; }");
        await Assert.That(item).Contains("public long? Qty { get; private set; }");
        await Assert.That(item).Contains("string? note = default");

        // Requiredness is one fact: the bare Name column is required, the optional
        // Note/Qty columns are not.
        var db = result.Files!.Single(f => f.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;
        await Assert.That(db).Contains("b.Property(x => x.Name).HasColumnName(\"name\").HasColumnType(\"TEXT\").IsRequired();");
        await Assert.That(db).Contains("b.Property(x => x.Note).HasColumnName(\"note\").HasColumnType(\"TEXT\");");

        // #588: every settable property is a create-DTO member, so an omitted optional value keeps
        // its authored meaning. Only a Required slot is [Required].
        var prog = HostSource(result);
        await Assert.That(prog).Contains("[Required]\n    public string? Name { get; init; }");
        await Assert.That(prog).Contains("public string? Note { get; init; }");
        await Assert.That(prog).Contains("public long? Qty { get; init; }");
        await Assert.That(prog).DoesNotContain("[Required]\n    public string? Note");
    }

    [Test]
    public async Task DslCompiler_EntitiesMode_EmitsEntityTypesFromProjection() {
        // entity emit uses DomainProgramProjection.ToSyntax on finished AnalysisResult
        // (no mid-pipeline EntitySyntaxMetadata soft-skip).
        var compiler = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds);
        var result = compiler.Compile(SampleDomain, CompileMode.Entities);
        await Assert.That(result.Success).IsTrue();
        await Assert.That(result.Files).IsNotNull();

        var fileNames = result.Files!.Select(f => f.FileName).ToList();
        await Assert.That(fileNames).Contains("Item.cs");

        var item = result.Files!.Single(f => f.FileName == "Item.cs").Source;
        await Assert.That(item).Contains("Item");
        await Assert.That(item).Contains("Name");
        await Assert.That(item).Contains("Qty");
    }

    [Test]
    public async Task DslCompiler_SqlitePack_EmitsSqliteColumnTypesInDbContext_ByEveryEntryPoint() {
        // Host composition proof: compiler + --dbms sqlite path is not test-only. pack-2-5: the pack model is primary,
        // so compiling with the sqlite id or a `new SqliteLibrary()` (as an argument or loaded into the compiler's
        // session on a catalog lacking sqlite) must produce the same DbContext as `--dbms sqlite`.
        var viaEnum = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).Compile(SampleDomain, CompileMode.Db, DbmsPack.Sqlite);
        var viaHostId = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).AddHostId("sqlite").Compile(SampleDomain, CompileMode.Db, DbmsPack.Sqlite);
        var viaPack = new Compiler(_ => CatalogWithoutSqlite(), ProductCatalog.ImplicitIds)
            .Compile(SampleDomain, CompileMode.Db, new SqliteLibrary(new DbContextArtifactContributor()));
        var viaLoad = new Compiler(_ => CatalogWithoutSqlite(), ProductCatalog.ImplicitIds)
            .Load(new SqliteLibrary(new DbContextArtifactContributor()))
            .Compile(SampleDomain, CompileMode.Db);
        await Assert.That(viaEnum.Success).IsTrue();
        await Assert.That(viaHostId.Success).IsTrue();
        await Assert.That(viaPack.Success).IsTrue();
        await Assert.That(viaLoad.Success).IsTrue();

        static string DbContext(Compiler.CompileResult result) =>
            result.Files!.Single(f => f.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;
        var db = DbContext(viaEnum);
        await Assert.That(DbContext(viaHostId)).IsEqualTo(db);
        await Assert.That(DbContext(viaPack)).IsEqualTo(db);
        await Assert.That(DbContext(viaLoad)).IsEqualTo(db);
        await Assert.That(db).Contains(".HasColumnType(\"TEXT\")");
        await Assert.That(db).Contains(".HasColumnType(\"INTEGER\")");
        await Assert.That(db).DoesNotContain(".HasColumnType(\"varchar\")");
        await Assert.That(db).DoesNotContain(".HasColumnType(\"boolean\")");
        await Assert.That(db).DoesNotContain(".HasColumnType(\"timestamp\")");

        // Entity files still emit under Db mode (export-time projection).
        await Assert.That(viaEnum.Files!.Select(f => f.FileName)).Contains("Item.cs");
    }

    [Test]
    public async Task DslCompiler_GenericPack_EmitsProviderNeutralDbContext() {
        var compiler = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds);
        var result = compiler.Compile(SampleDomain, CompileMode.Db, DbmsPack.Generic);
        await Assert.That(result.Success).IsTrue();

        var db = result.Files!.Single(f => f.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;
        await Assert.That(db).DoesNotContain(".HasColumnType(");
        await Assert.That(db).DoesNotContain(".HasColumnType(\"varchar\")");
        await Assert.That(db).DoesNotContain(".HasColumnType(\"boolean\")");
        await Assert.That(db).Contains(".HasColumnName(\"name\").IsRequired()");
    }

    [Test]
    public async Task ParseDbmsPack_AcceptsAliases_FailsUnknown() {
        await Assert.That(Compiler.ParseDbmsPack("sqlite")).IsEqualTo(DbmsPack.Sqlite);
        await Assert.That(Compiler.ParseDbmsPack("sqlite3")).IsEqualTo(DbmsPack.Sqlite);
        await Assert.That(Compiler.ParseDbmsPack("generic")).IsEqualTo(DbmsPack.Generic);
        await Assert.That(Compiler.ParseDbmsPack("sqlserver")).IsEqualTo(DbmsPack.SqlServer);

        var ex = Assert.Throws<FormatException>(() => Compiler.ParseDbmsPack("oracle"));
        await Assert.That(ex!.Message).Contains("Unknown DBMS pack");
    }

    [Test]
    public async Task ForExtensions_Sqlite_RegistersTypeMaps() {
        var catalog = TestCatalogs.Core.With(new SqliteLibrary());
        var session = DomainSession.ForExtensions(
            [LibraryCatalog.TemporalId, "storage", "sqlite"],
            catalog);
        await Assert.That(session.StorageTypeMaps.ToSqlColumnType("Text")).IsEqualTo("TEXT");
        await Assert.That(session.StorageTypeMaps.ToSqlColumnType("Boolean")).IsEqualTo("INTEGER");
        await Assert.That(session.Annotations.CanAccept("column")).IsTrue();
        await Assert.That(session.Annotations.CanAccept("table")).IsTrue();
    }

    [Test]
    public async Task DslCompiler_AllMode_EmitsDbContextAndProgramViaIr() {
        // G6.R.1: CompileMode.All production IR wire-up smoke.
        // Verifies both DbContext and Program.cs emit through the
        // GenerateCompilationUnit + CSharpGenerator production path.
        var compiler = CompilerWithHttpHost();
        var result = compiler.Compile(SampleDomain, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue();

        // Must have entity files + DbContext + Program.cs + demo.http
        var fileNames = result.Files!.Select(f => f.FileName).ToList();

        // DbContext file is domain-named (not hardcoded "LibraryDbContext.cs")
        await Assert.That(fileNames).Contains("CatalogDbContext.cs");
        await Assert.That(fileNames).Contains("Program.cs");
        await Assert.That(fileNames).Contains("demo.http");

        // Structural markers: IR-backed DbContext
        var files = result.Files!;
        var dbFile = files.Single(f => f.FileName == "CatalogDbContext.cs");
        await Assert.That(dbFile.Source).Contains("class CatalogDbContext : PolyDbContext");
        await Assert.That(dbFile.Source).Contains("DbSet<Item> Items");
        await Assert.That(dbFile.Source).Contains("OnModelCreating(ModelBuilder modelBuilder)");

        // Structural markers: IR-backed Program.cs
        var progFile = files.Single(f => f.FileName == "Program.cs");
        await Assert.That(progFile.Source).Contains("WebApplication.CreateBuilder(args)");
        await Assert.That(progFile.Source).Contains("MapGet");
        await Assert.That(progFile.Source).Contains("MapPost");
    }

    [Test]
    public async Task DslCompiler_ScaffoldingFile_KeepsEnumsAndDropsDomainResult() {
        // The entity files reference enums, so the compiler still emits the scaffolding
        // file. The result family is Poly.Runtime's now, so nothing of it is printed.
        var compiler = new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds);
        var result = compiler.Compile("""
            domain Demo
            Color: public enum { Red, Green }
            Item: public entity { Name: Text Color: Color }
            """, CompileMode.Entities);
        await Assert.That(result.Success).IsTrue();

        var scaffolding = result.Files!.Single(f => f.FileName == "Poly.Types.cs").Source;
        await Assert.That(scaffolding).Contains("enum Color");
        await Assert.That(scaffolding).DoesNotContain("record DomainResult");
        await Assert.That(scaffolding).DoesNotContain("record DomainResult<T>");

        // Entity file references the runtime type without defining it.
        var item = result.Files!.Single(f => f.FileName == "Item.cs").Source;
        await Assert.That(item).Contains("DomainResult<Item>");
    }

    [Test]
    public async Task DslCompiler_AllMode_Sqlite_EmitsUseSqliteAndEnsureCreated() {
        // --mode all --dbms sqlite must emit UseSqlite + EnsureCreatedAsync
        // (matches the shipped demo Program.cs), not the generic InMemory fallback.
        var compiler = CompilerWithHttpHost();
        var sqlite = compiler.Compile(SampleDomain, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(sqlite.Success).IsTrue();
        var sqliteProg = sqlite.Files!.Single(f => f.FileName == "Program.cs").Source;
        await Assert.That(sqliteProg).Contains("UseSqlite");
        await Assert.That(sqliteProg).Contains("EnsureCreatedAsync");
        await Assert.That(sqliteProg).DoesNotContain("UseInMemoryDatabase");

        var generic = compiler.Compile(SampleDomain, CompileMode.All, DbmsPack.Generic);
        await Assert.That(generic.Success).IsTrue();
        var genericProg = generic.Files!.Single(f => f.FileName == "Program.cs").Source;
        await Assert.That(genericProg).Contains("UseInMemoryDatabase");
        await Assert.That(genericProg).DoesNotContain("UseSqlite");
    }

    [Test]
    public async Task DslCompiler_AllMode_EntityWithCollections_EmitsEmptyCollectionArgs() {
        // The POST endpoint + seed code construct root entities via Entity.Create(...),
        // one positional argument per public create slot (L-08b). Collection navigations are
        // not public create slots (#526): the constructor starts them empty.
        var compiler = CompilerWithHttpHost();
        var result = compiler.Compile("""
            domain Demo
            Token: public entity { Kind: Text }
            Box: public entity {
              Name: Text
              tokens: many Token
            }
            """, CompileMode.All, DbmsPack.Generic);
        await Assert.That(result.Success).IsTrue();

        var prog = HostSource(result);
        var handlers = result.Files!.Single(f => f.FileName == "DemoHandlers.cs").Source;
        await Assert.That(prog).Contains("await actions.CreateAsync(dto.Name!)");
        await Assert.That(handlers).Contains("Box.Create(name");
        await Assert.That(prog).Contains("Box.Create(\"Sample\")");
    }

    [Test]
    public async Task DslCompiler_Dto_IncludesEnumTypedScalarFromConstructorMetadata() {
        // The DTO carries the entity's Required scalar create slots (ESM.CreateSlots).
        // A scalar enum-typed prop (Genre) is part of that signature — the old
        // `_entities.Any(...)` filter would have EXCLUDED it (Genre is not an entity).
        var compiler = CompilerWithHttpHost();
        var result = compiler.Compile("""
            domain Demo
            Genre: public enum { Fiction, NonFiction }
            Book: public entity {
              Title: Text
              Genre: Genre
            }
            """, CompileMode.All, DbmsPack.Generic);
        await Assert.That(result.Success).IsTrue();

        var prog = HostSource(result);
        // Enum type maps to its own CLR name (Genre) with the allowed-value union declared
        // via [EnumDataType] — not excluded by entity-ness.
        await Assert.That(prog).Contains("public Demo.Genre? Genre { get; init; }");
        await Assert.That(prog).Contains("public string? Title { get; init; }");
        // L-07 (#558): the DTO and the POST endpoint read one fact, in DECLARATION
        // order — Title was declared before Genre. The expected order changed here
        // deliberately; ordinal order (Genre, Title) was the old, swap-prone shape.
        var titleAt = prog.IndexOf("public string? Title { get; init; }", StringComparison.Ordinal);
        var genreAt = prog.IndexOf("[EnumDataType(typeof(Demo.Genre))]", StringComparison.Ordinal);
        await Assert.That(titleAt).IsGreaterThanOrEqualTo(0);
        await Assert.That(genreAt).IsGreaterThanOrEqualTo(0);
        await Assert.That(titleAt).IsLessThan(genreAt)
            .Because("DTO members follow declaration order (Title before Genre)");
        // POST endpoint passes the DTO members into the handler in the same order.
        await Assert.That(prog).Contains("await actions.CreateAsync(dto.Title!, dto.Genre.Value)");
    }

    [Test]
    public async Task DslCompiler_ActionDto_EmitsImplicitRangeFromAssignTarget() {
        // Transport: an action parameter that flows directly into a range-constrained
        // property (assign Stock to amount) carries an IMPLICIT [Range] on its action DTO —
        // not declared in the DSL, but proven by the action's own effects. The endpoint
        // enforces the target's envelope at the API boundary.
        var compiler = CompilerWithHttpHost();
        var result = compiler.Compile("""
            domain Demo
            Book: public entity {
              Stock: Number range(0, 1000)

              Restock: public action (amount: Number) {
                assign Stock to amount
              }
            }
            """, CompileMode.All, DbmsPack.Generic);
        await Assert.That(result.Success).IsTrue();

        var prog = HostSource(result);
        await Assert.That(prog).Contains("public record RestockDto");
        await Assert.That(prog).Contains("[Range(0, 1000)]\n    public long Amount { get; init; }");
        // An action with no constrained target emits no [Range] on its params.
        var compiler2 = CompilerWithHttpHost();
        var result2 = compiler2.Compile("""
            domain Demo
            Book: public entity {
              Title: Text

              Rename: public action (value: Text) {
                assign Title to value
              }
            }
            """, CompileMode.All, DbmsPack.Generic);
        await Assert.That(result2.Success).IsTrue();
        var prog2 = HostSource(result2);
        await Assert.That(prog2).Contains("public record RenameDto");
        await Assert.That(prog2).DoesNotContain("[Range");
    }

    [Test]
    public async Task DslCompiler_Dtos_PropagateStringConstraints() {
        // Transport: length/pattern/required propagate onto DTO contracts like range.
        // Entity create DTOs carry the property's DECLARED constraints; action DTOs
        // derive them IMPLICITLY from the effects (a param assigned into a constrained
        // property inherits that property's envelope, merged by intersection).
        var compiler = CompilerWithHttpHost();
        var result = compiler.Compile("""
            domain Demo
            Book: public entity {
              Title: Text length(2, 50)
              Code: Text pattern("^[A-Z]{2}-[0-9]{3}$")
              Pages: Number range(1, 10000)

              Rename: public action (value: Text) {
                assign Title to value
              }

              SetCode: public action (value: Text) {
                assign Code to value
              }
            }
            """, CompileMode.All, DbmsPack.Generic);
        await Assert.That(result.Success).IsTrue();

        var prog = HostSource(result);
        // Entity DTO: declared + length.
        await Assert.That(prog).Contains("[Required]\n    [MinLength(2)]\n    [MaxLength(50)]\n    public string? Title { get; init; }");
        // Entity DTO: declared pattern.
        await Assert.That(prog).Contains("[RegularExpression(\"^[A-Z]{2}-[0-9]{3}$\")]\n    public string? Code { get; init; }");
        // Action DTO: required + length inherited from `assign Title to value`.
        await Assert.That(prog).Contains("[Required]\n    [MinLength(2)]\n    [MaxLength(50)]\n    public string Value { get; init; }");
        // Action DTO: pattern inherited from `assign Code to value`.
        await Assert.That(prog).Contains("[RegularExpression(\"^[A-Z]{2}-[0-9]{3}$\")]\n    public string Value { get; init; }");
    }

    [Test]
    public async Task DslCompiler_ActionDto_EnumTypedParamDeclaresAllowedUnion() {
        // Transport: an enum-typed action parameter's DTO member declares the enum union
        // via [EnumDataType(typeof(EnumName))] — the same propagation as the create DTO.
        var compiler = CompilerWithHttpHost();
        var result = compiler.Compile("""
            domain Demo
            Genre: public enum { Fiction, NonFiction }
            Book: public entity {
              Genre: Genre

              Categorize: public action (genre: Genre) {
                assign Genre to genre
              }
            }
            """, CompileMode.All, DbmsPack.Generic);
        await Assert.That(result.Success).IsTrue();

        var prog = HostSource(result);
        await Assert.That(prog).Contains("public record CategorizeDto\n{\n    [EnumDataType(typeof(Demo.Genre))]\n    public Demo.Genre Genre { get; init; }");
    }

    [Test]
    public async Task DslCompiler_DemoHttp_BodyMatchesDtoFromConstructorMetadata() {
        var compiler = CompilerWithHttpHost();
        var result = compiler.Compile("""
            domain Demo
            Item: public entity { Name: Text Qty: Number }
            """, CompileMode.All, DbmsPack.Generic);
        await Assert.That(result.Success).IsTrue();

        var http = result.Files!.Single(f => f.FileName == "demo.http").Source;
        // POST body lists the create-scalar props (Name, Qty), mirroring the DTO.
        await Assert.That(http).Contains("\"Name\": \"sample\"");
        await Assert.That(http).Contains("\"Qty\": 0");
    }

    [Test]
    public async Task OpenRange_VerifiedEnvelope_KeepsBoundOpen() {
        // Hardening: an open range bound (range(0, )) must stay open through the verified
        // envelope. Convert.ToDouble(null) returns 0 (not null), which previously collapsed
        // the max to 0 — emitting a bogus CHECK `qty <= 0` and [Range(0, 0)].
        var compiler = CompilerWithHttpHost();
        var result = compiler.Compile("""
            domain Demo
            Item: public entity { Qty: Number range(0, ) }
            """, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue();

        var db = result.Files!.Single(f => f.FileName == "DemoDbContext.cs").Source;
        await Assert.That(db).Contains("\\\"qty\\\" >= 0");
        await Assert.That(db).DoesNotContain("\\\"qty\\\" <= 0");

        var prog = HostSource(result);
        // Open max caps at the CLR type bound (long.MaxValue, exactly), never 0.
        await Assert.That(prog).Contains("[Range(typeof(long), \"0\", \"9223372036854775807\")]");
        await Assert.That(prog).DoesNotContain("[Range(0, 0)]");
    }

    [Test]
    public async Task ActionDto_ConditionalAssigns_EmitNoFalseRejectRange() {
        // Hardening: a param that flows into DIFFERENT targets on DIFFERENT branches has
        // no single provable envelope. The old code intersected the branch ranges — amount
        // would get [Range(0, 10)] (Bonus ∩ Stock) and falsely reject amount=100 which is
        // valid via the vip==2 branch (Stock accepts up to 1000). Fail-closed: no [Range].
        var compiler = CompilerWithHttpHost();
        var result = compiler.Compile("""
            domain Demo
            Book: public entity {
              Stock: Number range(0, 1000)
              Bonus: Number range(0, 10)

              Adjust: public action (amount: Number, vip: Number) {
                if (vip == 1) {
                  assign Bonus to amount
                }
                if (vip == 2) {
                  assign Stock to amount
                }
              }
            }
            """, CompileMode.All, DbmsPack.Generic);
        await Assert.That(result.Success).IsTrue();

        var prog = HostSource(result);
        await Assert.That(prog).Contains("public record AdjustDto");
        await Assert.That(prog).DoesNotContain("[Range(0, 10)]\n    public long Amount");
    }

    [Test]
    public async Task ActionDto_CreateInInitializer_PropagatesTargetRange() {
        // Hardening: a param that flows into a created related entity's constrained property
        // (create in lines { Qty: qty }) inherits the target's range on the action DTO.
        var compiler = CompilerWithHttpHost();
        var result = compiler.Compile("""
            domain Demo
            Order: public entity {
              lines: many Line

              AddLine: public action (qty: Number) {
                create in lines { Qty: qty }
              }
            }
            Line: public entity { Qty: Number range(1, 50) }
            """, CompileMode.All, DbmsPack.Generic);
        await Assert.That(result.Success).IsTrue();

        var prog = HostSource(result);
        await Assert.That(prog).Contains("[Range(1, 50)]\n    public long Qty { get; init; }");
    }
}