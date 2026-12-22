using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Tests.DomainModeling.Analysis;

using CompileMode = Poly.Compilation.CompileMode;
using Compiler = Poly.Compilation.HostCompilation;
using DbmsPack = Poly.Compilation.DbmsPack;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// In-process compile oracle for the full DslCompiler output (entities + Poly.Types +
/// DbContext + MinimalApi Program.cs) — Roslyn, no `dotnet` CLI. Surfaces generator
/// bugs (the CS1501 class) that shape/string assertions cannot.
/// </summary>
public class DslCompilerCompileOracleTests {
    private const string Dsl = """
        domain Library

        Book: entity {
          Title: Text
          ISBN: Text unique
          Pages: Number range(1, 10000)
        }

        Patron: entity {
          Name: Text
          Email: Text unique
          loans: many Loan
          CheckOut: action -> Loan {
            create in loans { DueDate: 30 }
          }
        }

        Loan: entity {
          DueDate: Number
          borrower: Patron
          Draft: stage {
            Return: action { transition to Done }
          }
          Done: stage { }
        }
        """;

    private static Compiler CompilerWithHttpHost() =>
        new Compiler(ProductCatalog.Create, ProductCatalog.ImplicitIds).AddHostId("http");

    private static async Task<Compiler.CompileResult> AssertSolutionCompiles(string? polyText = null, DbmsPack dbms = DbmsPack.Sqlite) {
        var result = CompilerWithHttpHost().Compile(polyText ?? Dsl, CompileMode.All, dbms);
        if (!result.Success)
            throw new InvalidOperationException(
                $"DslCompiler failed: {string.Join("; ", result.Errors ?? [])}");

        var csFiles = result.Files!.Where(f => f.FileName.EndsWith(".cs")).ToList();
        await Assert.That(csFiles.Count).IsGreaterThan(0);

        // Generated solution must also be warning-free (hosts use TreatWarningsAsErrors).
        await Assert.That(ErrorsAndWarnings(csFiles)).IsEmpty();
        return result;
    }

    /// <summary>
    /// The one provider this test project does not reference, by its signature. The in-memory host is
    /// compiled against the real package from its emitted project in the integration suite.
    /// </summary>
    private const string InMemoryProvider = """
        namespace Microsoft.EntityFrameworkCore;
        internal static class InMemoryProvider {
            public static DbContextOptionsBuilder UseInMemoryDatabase(this DbContextOptionsBuilder options, string name) => options;
        }
        """;

    /// <summary>No implicit usings: every emitted file names its own, so it compiles in any project.</summary>
    private static string[] ErrorsAndWarnings(IReadOnlyList<(string FileName, string Source)> csFiles) {
        var compilation = CSharpCompilation.Create(
            "DslCompileSmoke",
            csFiles.Append((FileName: "InMemoryProvider.cs", Source: InMemoryProvider))
                .Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.FileName)),
            RoslynReferences.Host,
            new CSharpCompilationOptions(csFiles.Any(f => f.FileName == "Program.cs")
                ? OutputKind.ConsoleApplication
                : OutputKind.DynamicallyLinkedLibrary));
        return [.. compilation.GetDiagnostics()
            .Where(d => d.Severity is Microsoft.CodeAnalysis.DiagnosticSeverity.Error or Microsoft.CodeAnalysis.DiagnosticSeverity.Warning)
            .Select(d => $"{d.Location.SourceTree?.FilePath}: {d}")];
    }

    /// <summary>Every shipped document <c>poly build</c> accepts, with the libraries it declares, compiles as written.</summary>
    [Test]
    public async Task Compile_EveryCorpusDocument_NeedsNoImplicitUsings() {
        var compiler = Poly.Compilation.HostCompilation.CreateCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);
        var failures = new List<string>();
        var hosts = 0;
        var libraries = 0;
        foreach (var file in CorpusVerdictSweepTests.PolyFiles()) {
            var result = compiler.Compile(await File.ReadAllTextAsync(Path.Combine(GoldenDomains.RepoRoot, file)), file);
            if (!result.Succeeded)
                continue;
            var csFiles = result.Files.Where(f => f.FileName.EndsWith(".cs", StringComparison.Ordinal)).ToList();
            _ = csFiles.Any(f => f.FileName == "Program.cs") ? hosts++ : libraries++;
            failures.AddRange(ErrorsAndWarnings(csFiles).Take(3).Select(d => $"{file}: {d}"));
        }
        await Assert.That(string.Join("\n", failures)).IsEmpty();
        await Assert.That(hosts).IsGreaterThan(0);
        await Assert.That(libraries).IsGreaterThan(0);
    }

    [Test]
    public async Task Compile_All_Sqlite_EmitsCompilableSolution() {
        await AssertSolutionCompiles();
    }

    [Test]
    public async Task Compile_All_SqlServer_EmitsCompilableSolution() {
        // #1237: a SQL Server HTTP host emits UseSqlServer and compiles against the SQL Server
        // provider package now referenced by the test project. SQL Server requires a length on
        // unique text columns, so this domain bounds its unique keys.
        const string poly = """
            domain Library

            Book: entity {
              Title: Text
              ISBN: Text unique length(1, 20)
              Pages: Number range(1, 10000)
            }
            """;
        var result = await AssertSolutionCompiles(poly, DbmsPack.SqlServer);
        var program = result.Files!.Single(f => f.FileName == "Program.cs").Source;
        await Assert.That(program).Contains("UseSqlServer");
    }

    /// <summary>#1335: a SQL Server host with required and optional Duration ticks conversion and a
    /// declared-precision Decimal compiles warning-free.</summary>
    [Test]
    public async Task Compile_All_SqlServer_DurationTicksAndDeclaredDecimal_EmitsCompilableSolution() {
        const string poly = """
            domain Timing
            uses temporal
            uses sqlserver

            Job: entity {
              Title: Text
              Span: Duration
              Deadline: Duration optional
              Price: Decimal column("price", "decimal(38, 28)")
            }
            """;
        var result = await AssertSolutionCompiles(poly, DbmsPack.SqlServer);
        var db = result.Files!.Single(f => f.FileName.EndsWith("DbContext.cs", StringComparison.Ordinal)).Source;
        await Assert.That(db).Contains(".HasColumnType(\"bigint\").HasConversion(v => v.Ticks, v => new TimeSpan(v))");
        await Assert.That(db).Contains(".HasColumnType(\"decimal(38, 28)\")");
    }

    /// <summary>
    /// #562: a unique key that is not Text. The save-time conflict mapping compares it the way the port's
    /// key is encoded (both sides <c>ToString()</c>), and the host must stay warning-free with a provider
    /// whose exception type it never names (CS1701 is what naming it costs).
    /// </summary>
    [Test]
    public async Task Compile_NonTextUniqueKeys_EmitsCompilableSolution() {
        const string poly = """
            domain Metering

            Reading: entity {
              Serial: Text unique
              Value: Decimal unique
              ReadingNo: Number unique
            }
            """;
        await AssertSolutionCompiles(poly);
    }

    [Test]
    [Arguments("docs/probes/fleet-eval/09-transport/warehouse.poly")]
    [Arguments("docs/probes/fleet-eval/09-transport/orders.poly")]
    [Arguments("docs/probes/fleet-eval/09-transport/clinic.poly")]
    [Arguments("docs/probes/fleet-eval/12-mcp/mcp-library.poly")]
    [Arguments("docs/missions/evolve-2026-10-13/library.poly")]
    [Arguments("docs/probes/dogfood/university.poly")]
    [Arguments("docs/probes/dogfood/crm.poly")]
    [Arguments("docs/probes/dogfood/hotel.poly")]
    [Arguments("docs/probes/dogfood/simulate-create-type.poly")]
    [Arguments("docs/probes/dogfood/simulate-create-in.poly")]
    [Arguments("docs/probes/dogfood/simulate-create-create-in.poly")]
    public async Task Compile_All_DemoDomains_EmitCompilableSolution(string relativePath) {
        var root = GoldenDomains.RepoRoot;
        var poly = await File.ReadAllTextAsync(Path.Combine(root, relativePath));
        await AssertSolutionCompiles(poly);
    }

    [Test]
    public async Task Compile_All_BoundContractDomain_EmitCompilableSolution() {
        // #421: a root action bound to a surface-only in-solution contract compiles away —
        // no {Contract}Adapters type and no adapter invoke. The local action and the contract
        // value type are emitted. The child's Ledger entity never becomes a public route.
        const string poly = """
            domain Shop

            Order: entity {
              Number: Text unique
              Pay: action (request: ChargeRequest) {
              }
            }

            Billing: contract internal billing v1 {
              ChargeRequest: value {
                Amount: Number
                Currency: Text
              }
              Charge: outbound operation ChargeRequest
            }

            ChargeOrder: bind Billing Charge to Pay request
            """;
        var result = CompilerWithHttpHost().Compile(poly, CompileMode.All, DbmsPack.Sqlite);
        await Assert.That(result.Success).IsTrue();

        var order = result.Files!.Single(f => f.FileName == "Order.cs").Source;
        await Assert.That(order.Contains("BillingAdapters", StringComparison.Ordinal)).IsFalse();
        await Assert.That(order).Contains("internal DomainResult Pay(ChargeRequest request)");
        var types = result.Files!.Single(f => f.FileName == "Poly.Types.cs").Source;
        await Assert.That(types.Contains("class BillingAdapters", StringComparison.Ordinal)).IsFalse();
        await Assert.That(types).Contains("ChargeRequest");
        var program = result.Files!.Single(f => f.FileName == "Program.cs").Source;
        await Assert.That(program.Contains("/api/ledgers")).IsFalse();

        await AssertSolutionCompiles(poly);
    }

    [Test]
    public async Task Compile_All_PropertyNamedCreated_EmitsCompilableSolution() {
        // #927 / #516: `Created` is an ordinary property name. The factory takes `created`, its effective value is
        // `__created`, and the instance local must meet neither.
        await AssertSolutionCompiles("""
            domain Tasks
            uses temporal

            Task: entity {
              Created: Date
              OptDue: Date optional
            }
            """);
    }
}