using Poly.Compilation;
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

        Record: entity key(Id) {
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

        Entry: entity {
          code: Text default("")
        }

        Ledger: entity key(Id) {
          Id: Text unique
          entries: many Entry
          AddEntry: action (codeText: Text)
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
        await Assert.That(admit).Contains("Status != null");
        await Assert.That(admit).Contains("Latin1_General_100_BIN2");
        await Assert.That(admit).Contains("MissingTarget");
        var notOpen = MethodSource(handlers, "StatusNotOpenAsync(string id", "\n    }\n");
        await Assert.That(notOpen).Contains("Status == null ||");
        await Assert.That(notOpen).Contains("Latin1_General_100_BIN2");
        var notBlank = MethodSource(handlers, "NotBlankAsync(string id", "\n    }\n");
        await Assert.That(notBlank).Contains("EF.Functions.DataLength");
        await Assert.That(notBlank).Contains("/ 2");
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

        var program = result.Files!.Single(f => f.FileName == "Program.cs").Source;
        await Assert.That(program).Contains("class RecordReadDto");
        await Assert.That(program).Contains("db.Records.AsNoTracking().Select(__row => new RecordReadDto(");
        await Assert.That(program).Contains("db.Records.AsNoTracking().Where(__row => __row.Id == id).Select(__row => new RecordReadDto(");
        await Assert.That(program).DoesNotContain("db.Records.ToListAsync()");
        await Assert.That(program).DoesNotContain("db.Entry(");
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
        await Assert.That(outcomes[^1].FailureGuard).IsEqualTo("none entries where code is codeText");
        await Assert.That(outcomes[^1].Message).IsEqualTo("'AddEntry' blocked by guard 'none entries where code is codeText'.");
    }

    [Test]
    public async Task DbContext_BumpVersionsUsesCachedVersionProperty() {
        var compiled = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Compile("domain Bump\nItem: entity { Name: Text unique }", CompileMode.Db, DbmsPack.Sqlite);
        await Assert.That(compiled.Success).IsTrue().Because(compiled.Errors is null ? "" : string.Join("; ", compiled.Errors));
        var context = compiled.Files!.Single(f => f.FileName == "BumpDbContext.cs").Source;
        var bump = MethodSource(context, "private void BumpVersions()", "\n    }\n");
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
