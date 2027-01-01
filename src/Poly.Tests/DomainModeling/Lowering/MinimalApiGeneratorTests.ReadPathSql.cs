using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1619 read-path lowering: SQL Server collation parity in generated policy predicates, read DTO
/// projections on GET routes, and simulator/printed agreement on the lowered collection guards.
/// </summary>
public partial class MinimalApiGeneratorTests {
    private const string CollationPolicyFixture = """
        domain ParitySql
        uses sqlite

        Record: public entity key(Id) {
          Id: Text unique length(1, 128) prefixed("rec_")
          status: Text optional
          code: Text length(40, 64)
          Admit: policy { status is "OPEN" }
          StatusNotOpen: policy { status != "OPEN" }
          NotBlank: policy { Length(code) == 40 }
        }
        """;

    private const string GuardParityFixture = """
        domain GuardParity
        uses persistence

        Entry: internal entity {
          code: Text default("")
        }

        Ledger: internal entity key(Id) {
          Id: Text unique
          entries: many Entry
          AddEntry: internal action (codeText: Text)
            require none entries where code == codeText
          {
            create in entries { code: codeText }
          }
        }
        """;

    [Test]
    public async Task SqlServerHandler_PolicyPredicatesUseBinaryCollationAndDataLength() {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(CollationPolicyFixture.Replace("uses sqlite", "uses sqlserver", StringComparison.Ordinal), CompileMode.All, DbmsPack.SqlServer);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var handlers = result.Files!.Single(f => f.FileName == "ParitySqlHandlers.cs").Source;

        await Assert.That(handlers).Contains("Latin1_General_100_BIN2");
        await Assert.That(handlers).Contains("EF.Functions.Collate");
        await Assert.That(handlers).Contains("EF.Functions.DataLength");
        await Assert.That(handlers).DoesNotContain("COLLATE BINARY");
        var admit = MethodSource(handlers, "AdmitAsync(string id", "\n    }\n");
        await Assert.That(admit).Contains("AsNoTracking()");
        await Assert.That(admit).Contains("Select(x => (bool?)");
        await Assert.That(admit).Contains("EF.Functions.Collate(x.Status, \"Latin1_General_100_BIN2\") == \"OPEN\"");
        await Assert.That(admit).DoesNotContain("Status != null");
        await Assert.That(admit).Contains("Latin1_General_100_BIN2");
        await Assert.That(admit).Contains("MissingTarget");
        await Assert.That(admit).Contains("EF.Functions.DataLength(x.Status) == Microsoft.EntityFrameworkCore.EF.Functions.DataLength(\"OPEN\")");
        var notOpen = MethodSource(handlers, "StatusNotOpenAsync(string id", "\n    }\n");
        await Assert.That(notOpen).Contains("Status == null ||");
        await Assert.That(notOpen).Contains("Latin1_General_100_BIN2");
        await Assert.That(notOpen).Contains("EF.Functions.DataLength(x.Status) != Microsoft.EntityFrameworkCore.EF.Functions.DataLength(\"OPEN\")");
        var notBlank = MethodSource(handlers, "NotBlankAsync(string id", "\n    }\n");
        await Assert.That(notBlank).Contains("EF.Functions.DataLength");
        await Assert.That(notBlank).Contains("/ 2");
    }

    private const string ExplicitStringColumnPolicyFixture = """
        domain ExplicitStringColumnSql
        uses sqlite

        NvarcharCode: internal entity key(Id) {
          Id: Text unique length(1, 128) prefixed("nvc_")
          code: Text column("CODE", "nvarchar(20)")
          NvarcharOpen: policy { code is "OPEN" }
          NvarcharLong: policy { Length(code) > 3 }
        }

        VarcharCode: internal entity key(Id) {
          Id: Text unique length(1, 128) prefixed("vcc_")
          code: Text column("CODE", "varchar(20)")
          VarcharOpen: policy { code is "OPEN" }
          VarcharLong: policy { Length(code) > 3 }
        }

        CharCode: internal entity key(Id) {
          Id: Text unique length(1, 128) prefixed("chc_")
          code: Text column("CODE", "char(20)")
          CharOpen: policy { code is "OPEN" }
          CharLong: policy { Length(code) > 3 }
        }

        TextCode: internal entity key(Id) {
          Id: Text unique length(1, 128) prefixed("txc_")
          code: Text column("CODE", "text")
          TextOpen: policy { code is "OPEN" }
          TextLong: policy { Length(code) > 3 }
        }

        UnknownCode: internal entity key(Id) {
          Id: Text unique length(1, 128) prefixed("unc_")
          code: Text column("CODE", "customtext(20)")
          UnknownOpen: policy { code is "OPEN" }
          UnknownLong: policy { Length(code) > 3 }
        }
        """;

    [Test]
    public async Task SqlServerHandler_ExplicitNonUnicodeStringColumnsRefuseDataLengthPushdown() {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(ExplicitStringColumnPolicyFixture.Replace("uses sqlite", "uses sqlserver", StringComparison.Ordinal),
                CompileMode.All, DbmsPack.SqlServer);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var handlers = result.Files!.Single(f => f.FileName == "ExplicitStringColumnSqlHandlers.cs").Source;

        // Explicit Unicode nvarchar keeps the exact DATALENGTH / 2 and BIN2 length-guard SQL pushdown.
        var nvarcharOpen = MethodSource(handlers, "NvarcharOpenAsync(string id", "\n    }\n");
        await Assert.That(nvarcharOpen).Contains("Select(x => (bool?)");
        await Assert.That(nvarcharOpen).Contains("Latin1_General_100_BIN2");
        await Assert.That(nvarcharOpen).Contains(
            "EF.Functions.DataLength(x.Code) == Microsoft.EntityFrameworkCore.EF.Functions.DataLength(\"OPEN\")");
        var nvarcharLong = MethodSource(handlers, "NvarcharLongAsync(string id", "\n    }\n");
        await Assert.That(nvarcharLong).Contains("Select(x => (bool?)");
        await Assert.That(nvarcharLong).Contains("EF.Functions.DataLength(x.Code)");
        await Assert.That(nvarcharLong).Contains("/ 2");

        // byte-counted or unknown declared text column types refuse SQL pushdown and fall back to C#.
        foreach (var (open, length) in new[] {
            ("VarcharOpenAsync(string id", "VarcharLongAsync(string id"),
            ("CharOpenAsync(string id", "CharLongAsync(string id"),
            ("TextOpenAsync(string id", "TextLongAsync(string id"),
            ("UnknownOpenAsync(string id", "UnknownLongAsync(string id"),
        }) {
            var openMethod = MethodSource(handlers, open, "\n    }\n");
            await Assert.That(openMethod).DoesNotContain("Select(x => (bool?)");
            await Assert.That(openMethod).DoesNotContain("EF.Functions.DataLength");
            await Assert.That(openMethod).DoesNotContain("EF.Functions.Collate");
            var lengthMethod = MethodSource(handlers, length, "\n    }\n");
            await Assert.That(lengthMethod).DoesNotContain("Select(x => (bool?)");
            await Assert.That(lengthMethod).DoesNotContain("EF.Functions.DataLength");
            await Assert.That(lengthMethod).DoesNotContain("/ 2");
        }
    }

    [Test]
    public async Task SqliteHandler_PolicyPredicatesUseBinaryCollationAndReadDtosProjectNoTracking() {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(CollationPolicyFixture, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var handlers = result.Files!.Single(f => f.FileName == "ParitySqlHandlers.cs").Source;
        await Assert.That(handlers).Contains("EF.Functions.Collate(x.Status, \"BINARY\")");
        await Assert.That(handlers).DoesNotContain("Latin1_General_100_BIN2");
        await Assert.That(handlers).DoesNotContain("x.Status.Length");
        var notBlankSqlite = MethodSource(handlers, "NotBlankAsync(string id", "\n    }\n");
        await Assert.That(notBlankSqlite).DoesNotContain("Select(x => (bool?)");
        await Assert.That(notBlankSqlite).Contains("entity.NotBlank()");

        var program = result.Files!.Single(f => f.FileName == "Program.cs").Source;
        var dtos = result.Files!.Single(f => f.FileName.EndsWith("Dtos.cs", StringComparison.Ordinal)).Source;
        await Assert.That(dtos).Contains("class RecordReadDto");
        var projections = result.Files!.Single(f => f.FileName == "ParitySqlProjections.cs").Source;
        await Assert.That(projections).Contains(
            "ToRecordReadDtoExpression = row => new RecordReadDto(row.Id, row.Status, row.Code);");
        await Assert.That(projections).Contains("extension(Record)");
        await Assert.That(projections).Contains(
            "public static System.Linq.Expressions.Expression<System.Func<Record, RecordReadDto>> ToRecordReadDto => ToRecordReadDtoExpression;");
        await Assert.That(projections).Contains("extension(System.Linq.IQueryable<Record> source)");
        await Assert.That(projections).DoesNotContain("this System.Linq.IQueryable");
        await Assert.That(program).Contains("db.Records.AsNoTracking().SelectRecordReadDto().ToListAsync()");
        await Assert.That(program).Contains("db.Records.AsNoTracking().Where(row => row.Id == id).SelectRecordReadDto().FirstOrDefaultAsync()");
        await Assert.That(program).DoesNotContain("db.Records.ToListAsync()");
        await Assert.That(program).DoesNotContain("db.Entry(");
    }

    private const string CallerScopeGuardFixture = """
        domain CallerScopeSql
        uses sqlite

        Tenant: internal entity key(Id) {
          Id: Text unique prefixed("ten_")
          entitlements: many Entitlement
          AnyWrongTenant: policy { any entitlements where tenant Id != Id }
          Open: internal action (entitlementRef: Entitlement)
            require entitlementRef tenant Id == Id
          {
          }
        }

        Entitlement: internal entity key(Id) {
          Id: Text unique prefixed("ent_")
          tenant: Tenant
        }
        """;

    [Test]
    public async Task PathPrefixGuard_ResolvesUnqualifiedRightOperandInCallerScope() {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(CallerScopeGuardFixture, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue().Because(result.Errors is null ? "" : string.Join("; ", result.Errors));
        var handlers = result.Files!.Single(f => f.FileName == "CallerScopeSqlHandlers.cs").Source;
        var policy = MethodSource(handlers, "AnyWrongTenantAsync(string id", "\n    }\n");
        await Assert.That(policy).Contains("item0.Tenant.Id");
        await Assert.That(policy).Contains("x.Id");
        await Assert.That(policy).DoesNotContain("item0.Tenant.Id, \"BINARY\") != Microsoft.EntityFrameworkCore.EF.Functions.Collate(item0.Tenant.Id");
        var tenant = result.Files!.Single(f => f.FileName == "Tenant.cs").Source;
        await Assert.That(tenant).Contains("entitlementRef.Tenant.Id != this.Id");
        await Assert.That(tenant).DoesNotContain("entitlementRef.Tenant.Id != entitlementRef.Tenant.Id");
    }

    [Test]
    public async Task CollectionGuard_SimulatorAndPrintedModuleAgreeOnFailureFields() {
        var scenario = ParityScenario.FromDsl(GuardParityFixture, "GuardParitySql");
        var outcomes = await scenario.AssertAgree(side => {
            var ledger = side.Create("Ledger", ("Id", "led_1"))!;
            side.Use(ledger);
            side.Invoke("AddEntry", ("codeText", "C1"));
            side.Invoke("AddEntry", ("codeText", "C1"));
        });
        await Assert.That(outcomes[^2].Success).IsTrue();
        await Assert.That(outcomes[^1].Success).IsFalse();
        await Assert.That(outcomes[^1].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[^1].FailurePath).IsEqualTo("Ledger.AddEntry");
        await Assert.That(outcomes[^1].FailureGuard).IsEqualTo("none entries where code == codeText");
        await Assert.That(outcomes[^1].Message).IsEqualTo("'AddEntry' blocked by guard 'none entries where code == codeText'.");
    }

    [Test]
    public async Task ReadDto_OmitsNonPublicProperty_AndPreservesPublicOrdering() {
        var domain = ParseDomain("""
            domain Shop
            Order: public entity key(Id) {
              Id: Text unique prefixed("ord_")
              Label: Text default("")
            }
            """);
        var analysis = TestCatalogs.Analyze(domain);
        var order = domain.Types.OfType<Entity>().Single(entity => entity.Name == "Order");
        var money = new Poly.DomainModeling.Ontology.ValueType("Money", [
            new Property("Amount", new DomainTypeReference("Number"), []),
        ], []);
        var withPrice = order with {
            Id = order.Id,
            Properties = [.. order.Properties, new Property("Price", new DomainTypeReference("Money"), [])],
        };
        var modified = domain with {
            Id = domain.Id,
            Types = [.. domain.Types.Select(type => ReferenceEquals(type, order) ? withPrice : type), money],
        };
        RuntimeAnalysisCache.Bind(modified, RuntimeAnalysisCache.Session(domain), analysis);
        var storage = analysis.GetMetadata<Poly.Extensions.Storage.StorageMappingMetadata>(domain)!.Storage;
        var behavior = BehaviorMetadata.From(domain, analysis);
        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)!.Aggregate;
        var generator = new MinimalApiGenerator(modified, analysis, storage, behavior, aggregate);
        var unit = generator.GenerateHostUnits("TDbCtx").Dtos;
        var dto = unit.FindType("OrderReadDto");
        await Assert.That(dto).IsNotNull();
        await Assert.That(dto!.FindProperty("Price")).IsNull();
        var names = dto.Properties!.Select(property => property.Name).ToList();
        await Assert.That(string.Join(",", names)).IsEqualTo("Id,Label");
        var program = generator.GenerateCompilationUnit("TDbCtx").Render();
        await Assert.That(program).Contains("SelectOrderReadDto()");
        var projections = generator.GenerateHostUnits("TDbCtx").Projections.Render();
        await Assert.That(projections).Contains("ToOrderReadDtoExpression = row => new OrderReadDto(row.Id, row.Label)");
        await Assert.That(projections).DoesNotContain("row.Price");
    }

    [Test]
    public async Task ReadDto_IncludesCurrentStageOnParentsAndChildren_AndProjectsDetailAndList() {
        var domain = ParseDomain("""
            domain Workflow
            Note: public entity {
              Body: Text
              Draft: stage { }
              Published: stage { }
            }
            Ticket: public entity key(Id) {
              Id: Text unique
              Title: Text
              notes: many Note
              Open: stage { Close: action { transition to Done } }
              Done: stage { }
            }
            """);
        var unit = IrUnit(domain);
        var ticketDto = unit.FindType("TicketReadDto");
        var noteDto = unit.FindType("NoteReadDto");
        await Assert.That(ticketDto).IsNotNull();
        await Assert.That(noteDto).IsNotNull();
        await Assert.That(string.Join(",", ticketDto!.Properties!.Select(p => p.Name)))
            .IsEqualTo("Id,Title,Notes,CurrentStage");
        await Assert.That(string.Join(",", noteDto!.Properties!.Select(p => p.Name)))
            .IsEqualTo("Body,CurrentStage");
        var stageType = ticketDto.FindProperty("CurrentStage")!.MemberType;
        await Assert.That(stageType is TypeReference).IsTrue();
        await Assert.That(((TypeReference)stageType).TypeName).IsEqualTo("TicketStage");

        var program = unit.Render();
        var detail = MethodSource(program, "app.MapGet(\"/api/tickets/{id}\"", "\n\n");
        var list = MethodSource(program, "app.MapGet(\"/api/tickets\"", "\n\n");
        foreach (var handler in new[] { detail, list }) {
            await Assert.That(handler).Contains("new TicketReadDto(");
            await Assert.That(handler).Contains("row.CurrentStage");
            // The dropped Notes navigation is still projected by foreign key in one query.
            await Assert.That(handler).Contains("db.Notes.Where(");
            await Assert.That(handler).Contains("new NoteReadDto(note.");
            await Assert.That(handler).Contains(".CurrentStage");
        }
    }

    [Test]
    public async Task DbContext_BumpVersionsResolvesVersionPropertyOnSharedBase() {
        var compiled = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Compile("domain Bump\nItem: entity { Name: Text unique }", CompileMode.Db, DbmsPack.Sqlite);
        await Assert.That(compiled.Success).IsTrue().Because(compiled.Errors is null ? "" : string.Join("; ", compiled.Errors));
        var context = compiled.Files!.Single(f => f.FileName == "BumpDbContext.cs").Source;
        var runtime = compiled.Files!.Single(f => f.FileName == "Poly.Runtime.cs").Source;
        await Assert.That(context).Contains(": PolyDbContext");
        await Assert.That(context).DoesNotContain("BumpVersions");
        await Assert.That(runtime).Contains("private static void BumpVersions(Microsoft.EntityFrameworkCore.DbContext context, string versionPropertyName)");
        await Assert.That(runtime).Contains("entityType.FindProperty(versionPropertyName)");
        await Assert.That(runtime).DoesNotContain("_versionProperties");
        await Assert.That(runtime).DoesNotContain("ContainsKey(entityType)");
        var bump = MethodSource(runtime, "private static void BumpVersions(Microsoft.EntityFrameworkCore.DbContext context, string versionPropertyName)", "\n            }\n\n            private static");
        await Assert.That(bump).Contains("entry.Property(versionProperty).CurrentValue");
        await Assert.That(bump).DoesNotContain("entry.Property(\"Version\")");
    }

    private static string MethodSource(string source, string signature, string nextSignature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        if (end < 0)
            end = source.Length;
        return source[start..end];
    }
}
