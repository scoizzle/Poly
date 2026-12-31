using System.Text.Json.Nodes;

using Poly.Compilation;
using Poly.DomainModeling.Queries;
using Poly.Extensions.Product;

using Poly.Hosting;

namespace Poly.Tests.Hosting;

public class PolyCliTests {
    private sealed class ThrowingReader : TextReader {
        public override string? ReadLine() => throw new InvalidOperationException("stdin was read");
        public override string ReadToEnd() => throw new InvalidOperationException("stdin was read");
        public override int Read() => throw new InvalidOperationException("stdin was read");
    }

    private static (int Exit, string Out, string Err) Run(string[] args, string? stdin = null) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(args, stdin is null ? new ThrowingReader() : new StringReader(stdin), stdin is not null, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string Write(string dir, string name, string text) {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>What the product catalog's libraries say a session over <paramref name="ids"/> needs.</summary>
    private static string Requirement(params string[] ids) =>
        CSharpHostDependencies.Requirement(DomainSession.Create(ids, new SessionOptions(ProductCatalog.Catalog, [])));

    [Test]
    public async Task Check_Errors_ExitsOneAndWritesNothing() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "broken.poly", HostingTestSupport.ManyErrors(2));
        var (exit, stdout, _) = Run(["check", path]);
        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(stdout).Contains($"{path}:");
        await Assert.That(stdout).Contains(": error DMEFF011: ");
        await Assert.That(Directory.GetFileSystemEntries(dir).Length).IsEqualTo(1);
        await Assert.That(Directory.Exists("poly-out")).IsFalse();
    }

    [Test]
    public async Task Check_WarningsOnly_ExitsZeroUnlessWarnAsError() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "hotel.poly", HostingTestSupport.Hotel());
        var (exit, stdout, _) = Run(["check", path]);
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).Contains(": warning DMREL002: ");
        await Assert.That(stdout).DoesNotContain("DMAS001");
        await Assert.That(Run(["check", path, "--warn-as-error"]).Exit).IsEqualTo(1);
        await Assert.That(Run(["check", path, "--fail-on-warning"]).Exit).IsEqualTo(1);
        await Assert.That(Run(["check", path, "--verbosity", "hint"]).Out).Contains("DMAS001");
    }

    [Test]
    public async Task Json_AndText_NameTheSameCodes() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "broken.poly", HostingTestSupport.ManyErrors(12));
        var text = Run(["check", path]).Out;
        var report = JsonNode.Parse(Run(["check", path, "--format", "json"]).Out)!.AsObject();
        var diagnostics = report["diagnostics"]!.AsArray();
        await Assert.That(diagnostics.Count).IsGreaterThanOrEqualTo(12);
        var summary = report["summary"]!.AsObject();
        await Assert.That(summary["total"]!.GetValue<int>()).IsEqualTo(diagnostics.Count);
        await Assert.That(summary["errors"]!.GetValue<int>())
            .IsEqualTo(diagnostics.Count(d => d!["severity"]!.GetValue<string>() == "error"));
        await Assert.That(summary["warnings"]!.GetValue<int>())
            .IsEqualTo(diagnostics.Count(d => d!["severity"]!.GetValue<string>() == "warning"));
        // Text shows errors and warnings by default; JSON is never filtered.
        var shown = diagnostics.Select(d => DiagnosticFormat.FromJson(d!)).Where(d => d.IsError || d.IsWarning).ToList();
        var textLines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(textLines.Length).IsEqualTo(shown.Count);
        await Assert.That(diagnostics.Count).IsGreaterThan(shown.Count);
        for (var i = 0; i < shown.Count; i++)
            await Assert.That(textLines[i]).IsEqualTo(DiagnosticFormat.Text(shown[i]));
        await Assert.That(shown.Any(d => d.IsError)).IsTrue();
    }

    /// <summary>The checked-in sample domains are the CLI gate: neither may regress into warnings.</summary>
    [Test]
    public async Task Check_CheckedInSampleDomains_HaveZeroWarnings() {
        foreach (var relative in new[] { "src/Poly.RestApi/library.poly", "src/Poly.Samples.Fulfillment/fulfillment.poly" }) {
            var path = Path.Combine(HostingTestSupport.RepoRoot(), relative);
            var run = Run(["check", path, "--warn-as-error", "--format", "json"]);
            await Assert.That(run.Exit).IsEqualTo(0).Because($"{relative}: {run.Err}{run.Out}");
            var summary = JsonNode.Parse(run.Out)!["summary"]!;
            await Assert.That(summary["warnings"]!.GetValue<int>()).IsEqualTo(0).Because(relative);
            await Assert.That(summary["errors"]!.GetValue<int>()).IsEqualTo(0).Because(relative);
        }
    }

    [Test]
    public async Task Build_WritesDomainDirectory() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);
        var outDir = Path.Combine(dir, "out");
        var (exit, _, _) = Run(["build", path, "--out", outDir]);
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(File.Exists(Path.Combine(outDir, "Orders", "Order.cs"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(outDir, "Orders", "Poly.Types.cs"))).IsTrue();
    }

    /// <summary>
    /// The build summary says what the written project needs (#490, #1237, #1328): no runtime
    /// reference, and the loaded vendor's own package.
    /// </summary>
    [Test]
    public async Task Build_SuccessSummary_NamesTheCompileDependencies() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "compiled.poly", "domain Compiled\nuses sqlite\n\nWidget: entity {\n  Name: Text\n}\n");
        var outDir = Path.Combine(dir, "out");
        var (exit, stdout, _) = Run(["build", path, "--out", outDir]);
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).Contains(Requirement("sqlite"));
        await Assert.That(stdout).Contains("Microsoft.EntityFrameworkCore.Sqlite");
        await Assert.That(stdout).DoesNotContain("Poly.Runtime");
    }

    [Test]
    public async Task Build_SqliteHttpHost_SummaryNamesSqliteProvider() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "sqlite-http.poly", "domain SqliteHttp\nuses http\nuses sqlite\n\nItem: entity {\n  Name: Text length(1, 20)\n}\n");
        var outDir = Path.Combine(dir, "out");
        var (exit, stdout, _) = Run(["build", path, "--out", outDir]);
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).Contains(Requirement("http", "sqlite"));
        await Assert.That(stdout).Contains("Microsoft.EntityFrameworkCore.Sqlite");
        await Assert.That(stdout).DoesNotContain("Microsoft.EntityFrameworkCore.Relational");
    }

    [Test]
    public async Task Build_GenericHttpHost_SummaryNamesInMemoryAndRelational() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "generic-http.poly", "domain GenHttp\nuses http\nuses persistence\n\nItem: entity {\n  Name: Text length(1, 20)\n}\n");
        var outDir = Path.Combine(dir, "out");
        var (exit, stdout, _) = Run(["build", path, "--out", outDir]);
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(File.Exists(Path.Combine(outDir, "GenHttp", "Program.cs"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(outDir, "GenHttp", "GenHttpDbContext.cs"))).IsTrue();
        await Assert.That(stdout).Contains(Requirement("http", "persistence"));
        await Assert.That(stdout).Contains("Microsoft.EntityFrameworkCore.InMemory");
        await Assert.That(stdout).Contains("Microsoft.EntityFrameworkCore.Relational");
    }

    [Test]
    public async Task Build_SqlServerHttpHost_SummaryNamesSqlServerProvider() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "sqlserver-http.poly", "domain SqlHttp\nuses http\nuses sqlserver\n\nItem: entity {\n  Name: Text length(1, 20)\n}\n");
        var outDir = Path.Combine(dir, "out");
        var (exit, stdout, _) = Run(["build", path, "--out", outDir]);
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).Contains(Requirement("http", "sqlserver"));
        await Assert.That(stdout).Contains("Microsoft.EntityFrameworkCore.SqlServer");
        await Assert.That(stdout).DoesNotContain("Microsoft.EntityFrameworkCore.Sqlite");
        await Assert.That(stdout).DoesNotContain("Microsoft.EntityFrameworkCore.Relational");
    }

    [Test]
    public async Task Build_ArtifactFilter_KeepsEachUnitsCatalog() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "alpha.poly", "domain Alpha\nuses sqlite\n\nWidget: entity {\n  Name: Text\n}\n");
        Write(dir, "beta.poly", "domain Beta\nuses sqlite\n\nGadget: entity {\n  Name: Text\n}\n");
        var outDir = Path.Combine(dir, "out");
        var (exit, _, _) = Run(["build", dir, "--out", outDir, "--artifact", "file"]);
        await Assert.That(exit).IsEqualTo(0);
        var alpha = Directory.GetFiles(Path.Combine(outDir, "Alpha")).Select(Path.GetFileName).ToList();
        await Assert.That(alpha).Contains("Widget.cs");
        await Assert.That(alpha).DoesNotContain("Gadget.cs");
        await Assert.That(alpha.Any(name => name!.Contains("Beta"))).IsFalse();
        var beta = Directory.GetFiles(Path.Combine(outDir, "Beta")).Select(Path.GetFileName).ToList();
        await Assert.That(beta).Contains("Gadget.cs");
        await Assert.That(beta).DoesNotContain("Widget.cs");
    }

    [Test]
    public async Task Json_CheckIsEnvelopeAndBuildWritesPathsToStderr() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);
        var check = JsonNode.Parse(Run(["check", path, "--format", "json"]).Out)!.AsObject();
        await Assert.That(check["diagnostics"]).IsTypeOf<JsonArray>();
        await Assert.That(check["summary"]).IsTypeOf<JsonObject>();

        var outDir = Path.Combine(dir, "out");
        var (exit, _, err) = Run(["build", path, "--out", outDir, "--format", "json"]);
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(err).Contains(Path.Combine(outDir, "Orders", "Order.cs"));
    }

    [Test]
    public async Task Build_ArtifactFilter_WritesOnlyThatType() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);
        var outDir = Path.Combine(dir, "out");
        var (exit, _, _) = Run(["build", path, "--out", outDir, "--artifact", "analysis-report"]);
        await Assert.That(exit).IsEqualTo(0);
        var files = Directory.GetFiles(Path.Combine(outDir, "Orders")).Select(Path.GetFileName).ToList();
        files.Remove(ProjectOutput.ManifestFileName);
        await Assert.That(files.Count).IsEqualTo(1);
        await Assert.That(files[0]!).EndsWith(".analysis-report.json");
        await Assert.That(Run(["build", path, "--out", outDir, "--artifact", "nope"]).Exit).IsEqualTo(1);
    }

    [Test]
    public async Task Build_PathCollision_FailsClosedWritingNothing() {
        var dir = HostingTestSupport.TempDir();
        var first = Path.Combine(dir, "first");
        var second = Path.Combine(dir, "second");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        Write(first, "a.poly", HostingTestSupport.Orders);
        Write(second, "b.poly", HostingTestSupport.Orders);
        var outDir = Path.Combine(dir, "out");
        var (exit, stdout, _) = Run(["build", first, second, "--out", outDir]);
        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(stdout).Contains("both write");
        await Assert.That(Directory.Exists(outDir)).IsFalse();
    }

    [Test]
    public async Task Directory_IsNotRecursive() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "a.poly", HostingTestSupport.Orders);
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        Write(Path.Combine(dir, "sub"), "bad.poly", "not a domain @");
        var (exit, _, _) = Run(["check", dir]);
        await Assert.That(exit).IsEqualTo(0);
    }

    [Test]
    public async Task NoPaths_TtyStdin_PrintsUsageWithoutReadingStdin() {
        var (exit, _, err) = Run(["check"]);
        var help = Run(["check", "--help"]).Out;
        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(err).Contains(help);
    }

    [Test]
    public async Task NoPaths_PipedStdin_IsOneDocument() {
        var ok = Run(["check"], HostingTestSupport.Orders);
        await Assert.That(ok.Exit).IsEqualTo(0);
        var bad = Run(["check"], HostingTestSupport.ManyErrors(1));
        await Assert.That(bad.Exit).IsEqualTo(1);
        await Assert.That(bad.Out).Contains("<stdin>:");
    }

    [Test]
    public async Task RemovedFlags_AreUsageErrors() {
        await Assert.That(Run(["build", "x.poly", "--mode", "db"]).Exit).IsEqualTo(1);
        await Assert.That(Run(["build", "x.poly", "--dbms", "sqlite"]).Exit).IsEqualTo(1);
        await Assert.That(Run(["check", "x.poly", "--seed", "nope"]).Err).Contains("Unknown seed");
    }

    [Test]
    public async Task Check_TargetFlag_ForwardsTheHostFact() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "posix.poly", "domain Shop\nuses posix\n\nOrder: entity { Total: Number }\n");

        // C-07 (ruling Q9): windows is not a shipped target, so the shipped catalog reports it as
        // unknown (DSL0005). The DMCON004 wrong-target behaviour is kept under test in
        // PolyCompileTests on a catalog that declares windows.
        var windows = Run(["check", path, "--target", "windows"]);
        await Assert.That(windows.Exit).IsEqualTo(1);
        await Assert.That(windows.Out).Contains("DSL0005");
        await Assert.That(windows.Out).Contains("windows");

        var posix = Run(["check", path, "--target", "posix"]);
        await Assert.That(posix.Exit).IsEqualTo(0);
    }

    [Test]
    public async Task Check_BogusTarget_ExitsOneListingKnownTargets() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);

        var control = Run(["check", path]);
        var bogus = Run(["check", path, "--target", "bogus"]);

        await Assert.That(control.Exit).IsEqualTo(0);
        await Assert.That(bogus.Exit).IsEqualTo(1);
        await Assert.That(bogus.Out).Contains("error DSL0005: Unknown host target 'bogus'. Known targets: posix.");
        await Assert.That(bogus.Out).Contains($"{path}:1:1: error DSL0005");
        await Assert.That(bogus.Err).DoesNotContain(Run(["check", "--help"]).Out);
    }

    [Test]
    public async Task Check_BogusTarget_TwoFiles_GivesOneRecordPerFile() {
        var dir = HostingTestSupport.TempDir();
        var a = Write(dir, "a.poly", HostingTestSupport.Orders);
        var b = Write(dir, "b.poly", HostingTestSupport.Orders);

        var records = JsonNode.Parse(Run(["check", a, b, "--target", "bogus", "--format", "json"]).Out)!.AsObject()["diagnostics"]!.AsArray();

        await Assert.That(records.Count).IsEqualTo(2);
        var parsed = records.Select(r => DiagnosticFormat.FromJson(r!)).ToList();
        await Assert.That(parsed.All(r => r.Code == "DSL0005")).IsTrue();
        await Assert.That(parsed.Select(r => r.File).OrderBy(f => f, StringComparer.Ordinal))
            .IsEquivalentTo(new[] { a, b }.OrderBy(f => f, StringComparer.Ordinal));
    }

    [Test]
    public async Task Build_WindowsTarget_IsErrorAndWritesNothing() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);
        var okOut = Path.Combine(dir, "ok-out");
        var badOut = Path.Combine(dir, "bad-out");

        var control = Run(["build", path, "--out", okOut, "--target", "posix"]);
        var windows = Run(["build", path, "--out", badOut, "--target", "windows"]);

        await Assert.That(control.Exit).IsEqualTo(0);
        await Assert.That(File.Exists(Path.Combine(okOut, "Orders", "Order.cs"))).IsTrue();
        await Assert.That(windows.Exit).IsEqualTo(1);
        await Assert.That(windows.Out).Contains("DSL0005");
        await Assert.That(Directory.Exists(badOut)).IsFalse();
    }

    [Test]
    public async Task Check_BogusTarget_Json_IsOneUnplacedErrorRecord() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);

        var records = JsonNode.Parse(Run(["check", path, "--target", "bogus", "--format", "json"]).Out)!.AsObject()["diagnostics"]!.AsArray();

        await Assert.That(records.Count).IsEqualTo(1);
        var record = DiagnosticFormat.FromJson(records[0]!);
        await Assert.That(record.Code).IsEqualTo("DSL0005");
        await Assert.That(record.Severity).IsEqualTo("error");
        await Assert.That(record.Placed).IsFalse();
        await Assert.That(record.File).IsEqualTo(path);
    }

    [Test]
    public async Task Usage_NamesTargetFlag_AndNoUnshippedTarget() {
        var (rootExit, _, rootErr) = Run([]);
        var rootHelp = Run(["--help"]).Out;
        var (checkExit, checkOut, _) = Run(["check", "--help"]);
        var (buildExit, buildOut, _) = Run(["build", "--help"]);

        await Assert.That(rootExit).IsEqualTo(1);
        await Assert.That(rootHelp).IsNotEmpty();
        await Assert.That(rootErr).Contains(rootHelp);
        await Assert.That(rootErr).Contains("build");
        await Assert.That(checkExit).IsEqualTo(0);
        await Assert.That(buildExit).IsEqualTo(0);
        await Assert.That(checkOut).Contains("--target");
        await Assert.That(checkOut).Contains("--format");
        await Assert.That(checkOut).Contains("summary counts");
        await Assert.That(checkOut).Contains("--fail-on-warning");
        await Assert.That(buildOut).Contains("--target");
        await Assert.That(checkOut).DoesNotContain("windows");
        await Assert.That(buildOut).DoesNotContain("windows");
    }

    /// <summary>C-07 pin: a known target is a host fact; it needs no loaded library to be accepted.</summary>
    [Test]
    public async Task Check_KnownTarget_NoLibraryLoaded_IsClean() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);

        var control = Run(["check", path]);
        var withTarget = Run(["check", path, "--target", "posix"]);

        await Assert.That(control.Exit).IsEqualTo(0);
        await Assert.That(withTarget.Exit).IsEqualTo(0);
        await Assert.That(withTarget.Out).IsEqualTo(control.Out);
    }

    /// <summary>C-07 pin: a blank target at the CLI stays a usage error, not a compile diagnostic.</summary>
    [Test]
    public async Task Target_Blank_IsAUsageErrorWithExitOne() {
        var blank = Run(["check", "--target", " "]);
        await Assert.That(blank.Exit).IsEqualTo(1);
        await Assert.That(blank.Err).Contains("--target needs a value");
        await Assert.That(blank.Out).DoesNotContain("DSL");
    }

    [Test]
    public async Task Target_NeedsANonBlankValue() {
        await Assert.That(Run(["check", "--target"]).Err).Contains("--target needs a value");
        await Assert.That(Run(["check", "--target", " "]).Err).Contains("--target needs a value");
    }

    /// <summary>
    /// C-03 R1: a document that lists no <c>uses</c> loads the implicit set
    /// <c>[storage, persistence]</c>, so <c>unique</c> is a database unique index with save-time
    /// mapping (no create-time probe) and the wired catalog writes the DbContext.
    /// </summary>
    [Test]
    public async Task Build_NoUsesUniqueProperty_EmitsTheDatabaseUniqueIndex() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);
        var outDir = Path.Combine(dir, "out");
        var (exit, _, _) = Run(["build", path, "--out", outDir]);
        await Assert.That(exit).IsEqualTo(0);

        var order = File.ReadAllText(Path.Combine(outDir, "Orders", "Order.cs"));
        await Assert.That(order).DoesNotContain("ExistsWithNumber");
        await Assert.That(order).DoesNotContain("db.Exists(");
        var dbContext = File.ReadAllText(Path.Combine(outDir, "Orders", "OrdersDbContext.cs"));
        await Assert.That(dbContext).Contains("b.HasIndex(x => x.Number).IsUnique()");
        var handlers = File.ReadAllText(Path.Combine(outDir, "Orders", "OrdersHandlers.cs"));
        await Assert.That(handlers).Contains("Unique constraint violated: 'Number' value is already used on another 'Order'.");
    }

    /// <summary>
    /// C-04 F3 (replaces the FX1 pin, whose expectation was wrong once the seeds fold):
    /// <c>--seed authoring</c> is an alias for the implicit set, so it writes the DbContext just
    /// as an omitted <c>--seed</c> does; <c>--seed language</c> loads no persistence and writes none.
    /// </summary>
    [Test]
    public async Task Build_ExplicitSeedAuthoring_IsTheImplicitSet() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.UniquelessOrders);

        var explicitOut = Path.Combine(dir, "explicit");
        var (explicitExit, _, _) = Run(["build", path, "--out", explicitOut, "--seed", "authoring"]);
        await Assert.That(explicitExit).IsEqualTo(0);
        await Assert.That(File.Exists(Path.Combine(explicitOut, "Orders", "OrdersDbContext.cs"))).IsTrue();

        var implicitOut = Path.Combine(dir, "implicit");
        var (implicitExit, _, _) = Run(["build", path, "--out", implicitOut]);
        await Assert.That(implicitExit).IsEqualTo(0);
        await Assert.That(File.Exists(Path.Combine(implicitOut, "Orders", "OrdersDbContext.cs"))).IsTrue();

        var languageOut = Path.Combine(dir, "language");
        var (languageExit, _, _) = Run(["build", path, "--out", languageOut, "--seed", "language"]);
        await Assert.That(languageExit).IsEqualTo(0);
        await Assert.That(File.Exists(Path.Combine(languageOut, "Orders", "OrdersDbContext.cs"))).IsFalse();
    }

    private const string WorkspaceBilling = """
        domain Billing

        ChargeRequest: public value {
          Amount: Number
          Currency: Text
        }

        Ledger: public entity key(Id) {
          Id: Text
          Charge: public action (request: ChargeRequest) {
          }
        }
        """;

    private const string WorkspaceMcp = """
        domain Mcp
        uses billing

        Meter: entity {
          Id: Text
          ledger: Ledger optional
          Charge: action (request: ChargeRequest) {
            invoke ledger.Charge(request: request)
          }
        }
        """;

    [Test]
    public async Task Check_DirectoryWorkspace_ResolvesSiblingUses() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", WorkspaceBilling);
        Write(dir, "mcp.poly", WorkspaceMcp);

        var run = Run(["check", dir, "--warn-as-error"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err + run.Out);
        await Assert.That(run.Out).Contains("poly: checked 2 input(s): no diagnostics.");
    }

    [Test]
    public async Task Build_DirectoryWorkspace_WritesEachDomainAndTheSiblingContractTypes() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", WorkspaceBilling);
        Write(dir, "mcp.poly", WorkspaceMcp);
        var outDir = Path.Combine(dir, "out");

        var run = Run(["build", dir, "--out", outDir]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err + run.Out);
        await Assert.That(File.Exists(Path.Combine(outDir, "Billing", "Ledger.cs"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(outDir, "Mcp", "Meter.cs"))).IsTrue();
        // Every scaffolding type was contract-owned: no empty Poly.Types.cs is emitted (#1582).
        await Assert.That(File.Exists(Path.Combine(outDir, "Mcp", "Poly.Types.cs"))).IsFalse();
        var aliases = File.ReadAllText(Path.Combine(outDir, "Mcp", "GlobalUsings.cs"));
        await Assert.That(aliases).Contains("ChargeRequest = global::Poly.Generated.Billing.ChargeRequest");
        var contract = File.ReadAllText(Path.Combine(outDir, "Contracts", "Billing.cs"));
        await Assert.That(contract).Contains("public readonly record struct ChargeRequest");
        await Assert.That(contract).Contains("public required string Currency { get; init; }");
        await Assert.That(contract).DoesNotContain("default!");
    }

    [Test]
    public async Task CheckAndBuild_DirectoryWorkspace_PublicEnumAndReadOnlyReference() {
        const string billing = """
            domain Billing

            Meter: public enum { Documents, Writes }

            UsageCharge: public value {
              Meter: Meter
              Quantity: Number
            }

            Entitlement: public entity key(Id) {
              Id: Text
              Limit: Number
              View: public action (request: UsageCharge) {
              }
              Update: public action (request: UsageCharge) {
                assign Limit to Limit
              }
            }
            """;
        const string mcp = """
            domain Mcp
            uses billing

            EntitlementQuery: value {
              Entitlement: EntitlementRef
            }
            Quota: entity {
              Id: Text
              entitlement: Entitlement optional
              Meter: Meter
              Last: Meter default(Documents)
              View: action (request: UsageCharge) {
                invoke entitlement.View(request: request)
              }
              Ask: action (query: EntitlementQuery) { }
            }
            """;
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", billing);
        Write(dir, "mcp.poly", mcp);
        var outDir = Path.Combine(dir, "out");

        var check = Run(["check", dir, "--warn-as-error"]);
        await Assert.That(check.Exit).IsEqualTo(0).Because(check.Err + check.Out);

        var build = Run(["build", dir, "--out", outDir]);
        await Assert.That(build.Exit).IsEqualTo(0).Because(build.Err + build.Out);
        var types = File.ReadAllText(Path.Combine(outDir, "Mcp", "Poly.Types.cs"));
        await Assert.That(types).DoesNotContain("public enum Meter");
        await Assert.That(types).DoesNotContain("public record EntitlementRef");
        var aliases = File.ReadAllText(Path.Combine(outDir, "Mcp", "GlobalUsings.cs"));
        await Assert.That(aliases).Contains("Meter = global::Poly.Generated.Billing.Meter");
        await Assert.That(aliases).Contains("EntitlementRef = global::Poly.Generated.Billing.EntitlementRef");
        var contract = File.ReadAllText(Path.Combine(outDir, "Contracts", "Billing.cs"));
        await Assert.That(contract).Contains("public enum Meter");
        await Assert.That(contract).Contains("public readonly record struct EntitlementRef");
        await Assert.That(contract).Contains("public required long Quantity { get; init; }");
        await Assert.That(contract).DoesNotContain("default!");
    }

    [Test]
    public async Task Build_DirectoryWorkspace_Cycle_ExitsOneAndWritesNothing() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "a.poly", "domain Alpha\nuses beta\n\nThing: entity { Name: Text }\n");
        Write(dir, "b.poly", "domain Beta\nuses alpha\n\nThing: entity { Name: Text }\n");
        var outDir = Path.Combine(dir, "out");

        var run = Run(["build", dir, "--out", outDir]);

        await Assert.That(run.Exit).IsEqualTo(1);
        await Assert.That(run.Out).Contains("DSL0004");
        await Assert.That(run.Out).Contains("cycle");
        await Assert.That(Directory.Exists(outDir)).IsFalse();
    }

    [Test]
    public async Task Check_DirectoryWorkspace_UnknownUses_ListsSiblingAndLibraryIds() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", "domain Billing\n\nThing: entity { Name: Text }\n");
        Write(dir, "mcp.poly", "domain Mcp\nuses nope\n\nThing: entity { Name: Text }\n");

        var run = Run(["check", dir]);

        await Assert.That(run.Exit).IsEqualTo(1);
        await Assert.That(run.Out).Contains($"{Path.Combine(dir, "mcp.poly")}:2:6: error DSL0002: ");
        await Assert.That(run.Out).Contains("billing");
        await Assert.That(run.Out).Contains("http");
        await Assert.That(run.Out).Contains("tests");
    }

    [Test]
    public async Task Check_DirectoryWorkspace_DuplicateDomainNames_ExitsOne() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "one.poly", "domain Billing\n\nOne: entity { Name: Text }\n");
        Write(dir, "two.poly", "domain billing\n\nTwo: entity { Name: Text }\n");

        var run = Run(["check", dir]);

        await Assert.That(run.Exit).IsEqualTo(1);
        await Assert.That(run.Out).Contains("DSL0004");
        await Assert.That(run.Out).Contains("more than one");
    }

    [Test]
    public async Task Check_DirectoryWorkspace_LibraryIdCollision_ExitsOne() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "http.poly", "domain Http\n\nThing: entity { Name: Text }\n");

        var run = Run(["check", dir]);

        await Assert.That(run.Exit).IsEqualTo(1);
        await Assert.That(run.Out).Contains("DSL0004");
        await Assert.That(run.Out).Contains("collides");
        await Assert.That(run.Out).Contains("'http'");
    }

    [Test]
    public async Task Check_DirectoryWorkspace_StaleFingerprintPin_ReportsDmcon010() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", WorkspaceBilling);
        var stale = new string('0', 64);
        Write(dir, "mcp.poly", $$"""
            domain Mcp
            uses billing {{stale}}

            Meter: entity { Id: Text }
            """);

        var run = Run(["check", dir]);

        await Assert.That(run.Exit).IsEqualTo(1);
        await Assert.That(run.Out).Contains("DMCON010");
        await Assert.That(run.Out).Contains(stale);
    }

    [Test]
    public async Task Check_SingleFileWithSiblingUses_StillReportsDsl0002() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", WorkspaceBilling);
        var mcp = Write(dir, "mcp.poly", "domain Mcp\nuses billing\n\nMeter: entity { Id: Text }\n");

        var run = Run(["check", mcp]);

        await Assert.That(run.Exit).IsEqualTo(1);
        await Assert.That(run.Out).Contains("DSL0002");
        await Assert.That(run.Out).Contains("billing");
    }

    [Test]
    public async Task Check_UnknownUses_ReportsDsl0002() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "x.poly", "domain D\nuses nope\nA: entity {\n  X: Text\n}\n");
        var (exit, stdout, _) = Run(["check", path]);
        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(stdout).Contains($"{path}:2:6: error DSL0002: ");
    }

    [Test]
    public async Task ValueOptions_WithoutValue_AreUsageErrors() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "broken.poly", HostingTestSupport.ManyErrors(1));

        foreach (var args in new[] {
            new[] { "build", path, "--out" },
            new[] { "check", path, "--seed" },
            new[] { "check", path, "--format" },
            new[] { "check", path, "--verbosity" },
        }) {
            var (exit, stdout, _) = Run(args);
            await Assert.That(exit).IsEqualTo(1).Because(string.Join(' ', args));
            await Assert.That(stdout).IsEmpty().Because(string.Join(' ', args));
        }
    }

    [Test]
    public async Task AtPrefixedFileName_IsAPath_NotAResponseFile() {
        const string name = "@at.poly";
        File.WriteAllText(name, HostingTestSupport.Orders);
        try {
            var (exit, stdout, _) = Run(["check", name]);
            await Assert.That(exit).IsEqualTo(0);
            await Assert.That(stdout).Contains("poly: checked 1 input(s):");
        }
        finally {
            File.Delete(name);
        }
    }

    [Test]
    public async Task RepeatedSingleValueOptions_LastWins() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);

        var format = Run(["check", path, "--format", "text", "--format", "json"]);
        await Assert.That(format.Exit).IsEqualTo(0);
        await Assert.That(JsonNode.Parse(format.Out)).IsTypeOf<JsonObject>();

        var target = Run(["check", path, "--target", "windows", "--target", "posix"]);
        await Assert.That(target.Exit).IsEqualTo(0);

        var seed = Run(["check", path, "--seed", "language", "--seed", "authoring"]);
        await Assert.That(seed.Exit).IsEqualTo(0);

        var hotel = Write(dir, "hotel.poly", HostingTestSupport.Hotel());
        var verbosity = Run(["check", hotel, "--verbosity", "info", "--verbosity", "hint"]);
        await Assert.That(verbosity.Exit).IsEqualTo(0);
        await Assert.That(verbosity.Out).Contains("DMAS001");

        var firstOut = Path.Combine(dir, "first");
        var lastOut = Path.Combine(dir, "last");
        var build = Run(["build", path, "--out", firstOut, "--out", lastOut]);
        await Assert.That(build.Exit).IsEqualTo(0);
        await Assert.That(File.Exists(Path.Combine(lastOut, "Orders", "Order.cs"))).IsTrue();
        await Assert.That(Directory.Exists(firstOut)).IsFalse();
    }

    [Test]
    public async Task UnknownOptions_AreUsageErrors_NotPaths() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);
        var outDir = Path.Combine(dir, "out");

        var buildHelp = Run(["build", "--help"]).Out;
        var checkHelp = Run(["check", "--help"]).Out;
        var bogus = Run(["build", path, "--out", outDir, "--bogus"]);
        await Assert.That(bogus.Exit).IsEqualTo(1);
        await Assert.That(bogus.Out).IsEmpty();
        await Assert.That(bogus.Err).Contains(buildHelp);
        await Assert.That(Directory.Exists(outDir)).IsFalse();

        var artifact = Run(["check", path, "--artifact", "file"]);
        await Assert.That(artifact.Exit).IsEqualTo(1);
        await Assert.That(artifact.Out).IsEmpty();
        await Assert.That(artifact.Err).Contains(checkHelp);

        // A real file named like an option is still a usage error, never a path.
        const string dashedName = "--bogus.poly";
        File.WriteAllText(dashedName, HostingTestSupport.Orders);
        try {
            var dashed = Run(["check", dashedName]);
            await Assert.That(dashed.Exit).IsEqualTo(1);
            await Assert.That(dashed.Out).IsEmpty();
            await Assert.That(dashed.Err).Contains(checkHelp);
        }
        finally {
            File.Delete(dashedName);
        }
    }

    [Test]
    public async Task Build_WithoutOut_RunsTheCompile() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "broken.poly", HostingTestSupport.ManyErrors(1));

        var (exit, stdout, _) = Run(["build", path]);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(stdout).Contains("DMEFF011");
    }

    [Test]
    public async Task Build_NoPaths_PipedStdin_RunsTheCompile() {
        var (exit, stdout, _) = Run(["build"], HostingTestSupport.ManyErrors(1));

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(stdout).Contains("DMEFF011");
    }

    [Test]
    public async Task Build_ShortOutAlias_IsTheSameAsOut() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);
        var outDir = Path.Combine(dir, "short-out");

        var run = Run(["build", path, "-o", outDir]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err + run.Out);
        await Assert.That(File.Exists(Path.Combine(outDir, "Orders", "Order.cs"))).IsTrue();
    }

    [Test]
    public async Task Check_TextSuccess_PrintsCheckedLineWithWarnings() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "hotel.poly", HostingTestSupport.Hotel());

        var run = Run(["check", path]);

        await Assert.That(run.Exit).IsEqualTo(0);
        await Assert.That(run.Out).Contains("poly: checked 1 input(s): no errors, ");
        await Assert.That(run.Out).Contains("warning(s).");
        var json = Run(["check", path, "--format", "json"]);
        await Assert.That(json.Out).DoesNotContain("poly: checked");
    }

    [Test]
    public async Task UnknownOptions_AreNamedAndSuggestTheNearestOption() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);
        var outDir = Path.Combine(dir, "out");

        var typo = Run(["build", path, "--ou", outDir]);
        await Assert.That(typo.Exit).IsEqualTo(1);
        await Assert.That(typo.Out).IsEmpty();
        await Assert.That(typo.Err).Contains("Unknown option '--ou'");
        await Assert.That(typo.Err).Contains("--out");

        var shortOption = Run(["build", path, "--out", outDir, "-x"]);
        await Assert.That(shortOption.Exit).IsEqualTo(1);
        await Assert.That(shortOption.Err).Contains("Unknown option '-x'");
        await Assert.That(Directory.Exists(outDir)).IsFalse();
    }

    [Test]
    public async Task Simulate_InvalidSeed_IsAUsageErrorWithoutAStackTrace() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.UniquelessOrders);
        var help = Run(["simulate", "--help"]).Out;
        await Assert.That(help).DoesNotContain("omit:");
        await Assert.That(help).Contains("implicit set");

        var omit = Run(["simulate", path, "--steps", "[]", "--seed", "omit"]);
        await Assert.That(omit.Exit).IsEqualTo(1);
        await Assert.That(omit.Err).Contains("Unknown seed 'omit'");
        await Assert.That(omit.Err).Contains("authoring");
        await Assert.That(omit.Err).Contains("language");
        await Assert.That(omit.Err).DoesNotContain("unexpected failure");
        await Assert.That(omit.Err).DoesNotContain("   at ");

        var valid = Run(["simulate", path, "--steps", "[]", "--seed", "language"]);
        await Assert.That(valid.Exit).IsEqualTo(0).Because(valid.Err + valid.Out);
    }

    [Test]
    public async Task Simulate_StepsBareFilePath_NamesTheAtFileForm() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);
        var stepsPath = Write(dir, "steps.json", "[]");

        var bare = Run(["simulate", path, "--steps", stepsPath]);
        await Assert.That(bare.Exit).IsEqualTo(1);
        await Assert.That(bare.Err).Contains($"@{stepsPath}");

        var invalid = Run(["simulate", path, "--steps", "notjson"]);
        await Assert.That(invalid.Exit).IsEqualTo(1);
        await Assert.That(invalid.Err).Contains("@file");

        var atFile = Run(["simulate", path, "--steps", "@" + stepsPath]);
        await Assert.That(atFile.Exit).IsEqualTo(0).Because(atFile.Err + atFile.Out);
    }

    [Test]
    public async Task Build_HttpHost_SuccessSummary_NamesDotnetRoot() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "hosted.poly", "domain Hosted\nuses http\nuses persistence\n\nItem: entity {\n  Name: Text\n}\n");
        var outDir = Path.Combine(dir, "out");

        var run = Run(["build", path, "--out", outDir]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err + run.Out);
        await Assert.That(run.Out).Contains("DOTNET_ROOT");
    }

    [Test]
    public async Task Eval_NegativeSnippet_IsAValueNotAnUnknownOption() {
        var run = Run(["eval", "--expr", "-1", "--format", "json"]);

        await Assert.That(run.Exit).IsEqualTo(0).Because(run.Err + run.Out);
        await Assert.That(JsonNode.Parse(run.Out)!["value"]!.ToString()).IsEqualTo("-1");
    }

    private static List<string> SnapshotTree(string root) {
        var result = new List<string>();
        foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories)) {
            var relative = Path.GetRelativePath(root, file);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            result.Add($"{relative}:{digest}");
        }
        foreach (var directory in Directory.GetDirectories(root, "*", SearchOption.AllDirectories))
            result.Add($"{Path.GetRelativePath(root, directory)}/:<dir>");
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    [Test]
    public async Task Build_WarnAsErrorWithWarnings_ExitsOneAndLeavesOutputUntouched() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "hotel.poly", HostingTestSupport.Hotel());
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(Path.Combine(outDir, "Hotel"));
        Write(Path.Combine(outDir, "Hotel"), "Prior.cs", "// prior artifact\n");
        var before = SnapshotTree(outDir);

        var (exit, stdout, _) = Run(["build", path, "--warn-as-error", "--out", outDir]);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(stdout).Contains("warning DMREL002: ");
        await Assert.That(stdout).DoesNotContain("poly: wrote");
        await Assert.That(SnapshotTree(outDir)).IsEquivalentTo(before);
    }

    [Test]
    public async Task Build_WarnAsErrorWithWarnings_Json_ReportsNoWrittenPathAndLeavesOutputUntouched() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "hotel.poly", HostingTestSupport.Hotel());
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(Path.Combine(outDir, "Hotel"));
        Write(Path.Combine(outDir, "Hotel"), "Prior.cs", "// prior artifact\n");
        var before = SnapshotTree(outDir);

        var (exit, stdout, stderr) = Run(["build", path, "--warn-as-error", "--out", outDir, "--format", "json"]);

        await Assert.That(exit).IsEqualTo(1);
        var diagnostics = JsonNode.Parse(stdout)!.AsArray();
        var parsed = diagnostics.Select(d => DiagnosticFormat.FromJson(d!)).ToList();
        await Assert.That(parsed.Any(d => d.Code == "DMREL002" && d.IsWarning)).IsTrue();
        await Assert.That(stderr).DoesNotContain("wrote");
        await Assert.That(stderr).DoesNotContain(outDir);
        await Assert.That(SnapshotTree(outDir)).IsEquivalentTo(before);
    }

    [Test]
    public async Task Build_WithWarningsAndNoWarnAsError_WritesAndExitsZero() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "hotel.poly", HostingTestSupport.Hotel());
        var outDir = Path.Combine(dir, "out");

        var (exit, stdout, _) = Run(["build", path, "--out", outDir]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).Contains("warning DMREL002: ");
        await Assert.That(stdout).Contains("poly: wrote ");
        await Assert.That(File.Exists(Path.Combine(outDir, "Hotel", "Room.cs"))).IsTrue();
    }

    [Test]
    public async Task Build_WarnAsErrorWithNoWarnings_WritesAndExitsZero() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);
        var outDir = Path.Combine(dir, "out");

        var (exit, stdout, _) = Run(["build", path, "--warn-as-error", "--out", outDir]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).Contains("poly: wrote ");
        await Assert.That(File.Exists(Path.Combine(outDir, "Orders", "Order.cs"))).IsTrue();
    }

    [Test]
    public async Task TrailingValueLessRepeats_AreUsageErrors() {
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "orders.poly", HostingTestSupport.Orders);
        var outDir = Path.Combine(dir, "out");

        var trailingOut = Run(["build", path, "--out", outDir, "--out"]);
        await Assert.That(trailingOut.Exit).IsEqualTo(1);
        await Assert.That(trailingOut.Out).IsEmpty();
        await Assert.That(Directory.Exists(outDir)).IsFalse();

        var trailingSeed = Run(["check", path, "--seed", "authoring", "--seed"]);
        await Assert.That(trailingSeed.Exit).IsEqualTo(1);
        await Assert.That(trailingSeed.Out).IsEmpty();

        var trailingArtifact = Run(["build", path, "--out", outDir, "--artifact", "file", "--artifact"]);
        await Assert.That(trailingArtifact.Exit).IsEqualTo(1);
        await Assert.That(trailingArtifact.Out).IsEmpty();
        await Assert.That(Directory.Exists(outDir)).IsFalse();
    }

    [Test]
    public async Task Build_ArtifactFilter_EveryDocumentExportMatchesTheCatalogArtifact() {
        const string doc = """
            domain Parity
            uses temporal

            Order: entity {
              Total: Number range(0, 100)
              Due: DateTime
              Note: Text optional
              InTime: policy { Due > Now }
            }
            """;
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "parity.poly", doc);
        var compiled = new PolyCompiler(
                ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(doc, "parity.poly");
        await Assert.That(compiled.Succeeded).IsTrue()
            .Because(string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));

        foreach (var type in DocumentExportArtifact.Types) {
            var outDir = Path.Combine(dir, "out-" + type);
            var (exit, _, _) = Run(["build", path, "--out", outDir, "--artifact", type]);
            await Assert.That(exit).IsEqualTo(0).Because(type);
            var files = Directory.GetFiles(Path.Combine(outDir, "Parity"))
                .Where(static file => Path.GetFileName(file) != ProjectOutput.ManifestFileName).ToArray();
            await Assert.That(files.Length).IsEqualTo(1).Because(type);
            await Assert.That(Path.GetFileName(files[0]))
                .IsEqualTo(DocumentExportArtifact.FileName("Parity", type));
            var artifact = DocumentExportArtifact.Find(compiled.Catalog!, "Parity", type);
            await Assert.That(artifact).IsNotNull().Because(type);
            await Assert.That(await File.ReadAllTextAsync(files[0]))
                .IsEqualTo(DocumentExportArtifact.Text(artifact!)).Because(type);
        }

        var defaultOut = Path.Combine(dir, "out-default");
        var (defaultExit, _, _) = Run(["build", path, "--out", defaultOut]);
        await Assert.That(defaultExit).IsEqualTo(0);
        var defaults = Directory.GetFiles(Path.Combine(defaultOut, "Parity")).Select(Path.GetFileName).ToList();
        await Assert.That(defaults).Contains("Order.cs");
        foreach (var type in DocumentExportArtifact.Types)
            await Assert.That(defaults).DoesNotContain(DocumentExportArtifact.FileName("Parity", type));
    }

    [Test]
    public async Task Build_ArtifactFilter_NonDocumentStringArtifactsStillFailClosed() {
        const string doc = """
            domain Tt
            uses persistence
            uses tests
            Order: entity {
              Total: Number
              Open: stage {
                Close: action { transition to Closed }
              }
              Closed: stage { }
            }
            """;
        var dir = HostingTestSupport.TempDir();
        var path = Write(dir, "tt.poly", doc);

        foreach (var type in new[] { "test-file", "test-unsupported" }) {
            var outDir = Path.Combine(dir, "out-" + type);
            var (exit, _, _) = Run(["build", path, "--out", outDir, "--artifact", type]);
            await Assert.That(exit).IsEqualTo(1).Because(type);
            await Assert.That(Directory.Exists(outDir)).IsFalse().Because(type);
        }
    }

    private const string V13Authoring = """
        domain Authoring

        ProposalAcceptedPayload: public value {
          documentId: Text
          revision: Number
        }

        Proposal: public entity key(Id) {
          Id: Text
          Open: stage {
            Accept: public action (request: ProposalAcceptedPayload) {
              transition to Accepted
            }
          }
          Accepted: stage { }
        }

        """;

    private const string V13Realtime = """
        domain Realtime
        uses authoring

        DocumentFeed: entity {
          Id: Text
          proposal: Proposal optional
          Revision: Number default(0)
          DocumentId: Text default("")
          when proposal Accepted {
            assign Revision to 7
          }
        }
        """;

    private const string V13Billing = """
        domain Billing

        Meter: public enum { Documents, Writes }

        UsageCharge: public value {
          Meter: Meter
          Quantity: Number
        }

        Entitlement: public entity key(Id) {
          Id: Text
          Limit: Number
          View: public action (request: UsageCharge) {
          }
        }
        """;

    private const string V13Mcp = """
        domain Mcp
        uses billing

        Quota: entity {
          Id: Text
          entitlement: Entitlement optional
          LastLimit: Number default(0)
          Check: action (request: UsageCharge) {
            assign LastLimit to 5
            invoke entitlement.View(request: request)
          }
        }
        """;

    [Test]
    public async Task Build_DirectoryWorkspace_WritesContractsHostAndPerDomainReferences() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "authoring.poly", V13Authoring);
        Write(dir, "realtime.poly", V13Realtime);
        Write(dir, "billing.poly", V13Billing);
        Write(dir, "mcp.poly", V13Mcp);
        var outDir = Path.Combine(dir, "out");

        var (exit, stdout, stderr) = Run(["build", dir, "--out", outDir]);

        await Assert.That(exit).IsEqualTo(0).Because(stdout + stderr);
        await Assert.That(File.Exists(Path.Combine(outDir, "Contracts", "Contracts.csproj"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(outDir, "Contracts", "Authoring.cs"))).IsTrue();
        var authoringContract = File.ReadAllText(Path.Combine(outDir, "Contracts", "Authoring.cs"));
        await Assert.That(authoringContract).Contains("ProposalAcceptedPayload");
        await Assert.That(File.ReadAllText(Path.Combine(outDir, "Contracts", "Billing.cs")))
            .Contains("public enum Meter");

        await Assert.That(File.Exists(Path.Combine(outDir, "Host", "Host.csproj"))).IsTrue();
        var host = File.ReadAllText(Path.Combine(outDir, "Host", "WorkspaceHost.cs"));
        await Assert.That(host).DoesNotContain("WorkspaceExecutionContext");
        await Assert.That(host).DoesNotContain("EventDispatcher");
        var integration = File.ReadAllText(Path.Combine(outDir, "Host", "WorkspaceIntegration.cs"));
        await Assert.That(integration).Contains("DocumentFeedProposalAcceptedSubscriberAdapter");
        await Assert.That(integration).Contains("SubscriberAdapter");
        await Assert.That(host).DoesNotContain("WorkspaceOutbox");
        await Assert.That(host).DoesNotContain("IOutbox");
        var contracts = File.ReadAllText(Path.Combine(outDir, "Contracts", "Contracts.cs"));
        await Assert.That(contracts).Contains("TransactionalOutbox");
        await Assert.That(contracts).Contains("TransactionalOutboxBoundary");
        await Assert.That(contracts).Contains("ThirdPartyApi");
        await Assert.That(contracts).Contains("CrossServiceRelay");
        await Assert.That(contracts).DoesNotContain("OwnedInProcess");
        await Assert.That(contracts).DoesNotContain("OutboxIntent");
        await Assert.That(host).DoesNotContain("OperationsAdapter");
        await Assert.That(integration).Contains("BillingEntitlementAccessAdapter");
        await Assert.That(integration).DoesNotContain("OperationsAdapter");
        await Assert.That(integration).DoesNotContain("ContractOperations");
        await Assert.That(File.Exists(Path.Combine(outDir, "PolyWorkspace.slnx"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(outDir, "poly-workspace.manifest"))).IsTrue();

        var realtimeProject = File.ReadAllText(Path.Combine(outDir, "Realtime", "Realtime.csproj"));
        await Assert.That(realtimeProject).Contains("../Contracts/Contracts.csproj");
        await Assert.That(realtimeProject).DoesNotContain("../Authoring/Authoring.csproj");
        await Assert.That(realtimeProject).DoesNotContain("../Billing/Billing.csproj");
        var billingProject = File.ReadAllText(Path.Combine(outDir, "Billing", "Billing.csproj"));
        await Assert.That(billingProject).Contains("../Contracts/Contracts.csproj");
        await Assert.That(billingProject).Contains("../Poly.Runtime/Poly.Runtime.csproj");
        await Assert.That(billingProject).DoesNotContain("../Authoring/Authoring.csproj");
        var mcpProject = File.ReadAllText(Path.Combine(outDir, "Mcp", "Mcp.csproj"));
        await Assert.That(mcpProject).Contains("../Contracts/Contracts.csproj");
        // Each domain keeps its own project and DbContext; no sibling project reference leaks state.
        await Assert.That(File.Exists(Path.Combine(outDir, "Billing", "BillingDbContext.cs"))).IsTrue();
        await Assert.That(File.ReadAllText(Path.Combine(outDir, "Billing", "BillingDbContext.cs")))
            .DoesNotContain("DocumentFeed");
        await Assert.That(File.Exists(Path.Combine(outDir, "Authoring", "AuthoringDbContext.cs"))).IsTrue();
        await Assert.That(File.ReadAllText(Path.Combine(outDir, "Authoring", "AuthoringDbContext.cs")))
            .DoesNotContain("Entitlement");
        await Assert.That(File.Exists(Path.Combine(outDir, "Mcp", "Entitlement.cs"))).IsFalse();
    }

    [Test]
    public async Task Simulate_DirectoryWorkspace_DeliversEventAndRunsReadQuery() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "authoring.poly", V13Authoring);
        Write(dir, "realtime.poly", V13Realtime);
        Write(dir, "billing.poly", V13Billing);
        Write(dir, "mcp.poly", V13Mcp);
        var steps = """
            [
              {"op":"create","domain":"authoring","entity":"Proposal","properties":{"Id":"p1"},"as":"p"},
              {"op":"create","domain":"realtime","entity":"DocumentFeed","properties":{"Id":"p1","proposalId":"p1","DocumentId":"doc_1"},"as":"f"},
              {"op":"create","domain":"billing","entity":"Entitlement","properties":{"Id":"e1","Limit":10},"as":"e"},
              {"op":"create","domain":"mcp","entity":"Quota","properties":{"Id":"q1","entitlementId":"e1"},"as":"q"},
              {"op":"invoke","domain":"authoring","instanceId":"p","action":"Accept","args":{"request":{"documentId":"doc_1","revision":42}}},
              {"op":"invoke","domain":"mcp","instanceId":"q","action":"Check","args":{"request":{"Meter":"Documents","Quantity":3}}},
              {"op":"get","domain":"realtime","instanceId":"f"}
            ]
            """;

        var (exit, stdout, stderr) = Run(["simulate", dir, "--steps", steps, "--format", "json"]);

        await Assert.That(exit).IsEqualTo(0).Because(stdout + stderr);
        var report = JsonNode.Parse(stdout)!;
        await Assert.That(report["ok"]!.GetValue<bool>()).IsTrue();
        var trace = report["trace"]!.AsArray();
        var invoke = trace.Single(entry => (string?)entry!["op"] == "invoke"
            && (string?)entry!["domain"] == "authoring")!;
        await Assert.That(invoke["subscriptionFacts"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That((string?)invoke["subscriptionFacts"]![0]!["observableName"]).IsEqualTo("Accepted");
        await Assert.That((string?)invoke["subscriptionFacts"]![0]!["subscriptionId"]).Contains("Realtime.DocumentFeed");
        await Assert.That((string?)invoke["subscriptionDeliveries"]![0]!["consumerDomain"]).IsEqualTo("Realtime");
        await Assert.That((bool)invoke["subscriptionDeliveries"]![0]!["ok"]!).IsTrue();
        var get = trace.Single(entry => (string?)entry!["op"] == "get")!;
        await Assert.That((string?)get["message"]!).Contains("Revision=7");
    }

    [Test]
    public async Task Simulate_DirectoryWorkspace_DefaultSynchronousDispatch_DrainIsNoOpForOwnedInProcess() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "authoring.poly", V13Authoring);
        Write(dir, "realtime.poly", V13Realtime);
        var steps = """
            [
              {"op":"create","domain":"authoring","entity":"Proposal","properties":{"Id":"p1"},"as":"p"},
              {"op":"create","domain":"realtime","entity":"DocumentFeed","properties":{"Id":"p1","proposalId":"p1","DocumentId":"doc_1"},"as":"f"},
              {"op":"invoke","domain":"authoring","instanceId":"p","action":"Accept","args":{"request":{"documentId":"doc_1","revision":42}}},
              {"op":"get","domain":"realtime","instanceId":"f"},
              {"op":"drain"}
            ]
            """;

        var (exit, stdout, stderr) = Run(["simulate", dir, "--steps", steps, "--format", "json"]);

        await Assert.That(exit).IsEqualTo(0).Because(stdout + stderr);
        var trace = JsonNode.Parse(stdout)!["trace"]!.AsArray();
        var invoke = trace.Single(entry => (string?)entry!["op"] == "invoke")!;
        await Assert.That((bool)invoke["ok"]!).IsTrue();
        await Assert.That(invoke["subscriptionDeliveries"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That((bool)invoke["subscriptionDeliveries"]![0]!["ok"]!).IsTrue();
        var get = trace.Single(entry => (string?)entry!["op"] == "get")!;
        await Assert.That((string?)get["message"]!).Contains("Revision=7");
        var drain = trace.Single(entry => (string?)entry!["op"] == "drain")!;
        await Assert.That((bool)drain["ok"]!).IsTrue();
        await Assert.That((string?)drain["message"]!).Contains("No pending external relay subscription facts");
    }

    [Test]
    public async Task Simulate_SynchronousHandlerFailure_MarksStepFailedAndExitsNonZero() {
        const string failing = """
            domain Zeta
            uses authoring

            AuditLog: entity {
              Id: Text
              proposal: Proposal optional
              Revision: Number default(0)
              DocumentId: Text default("")
              Never: policy { Revision < 0 }
              Fail: action require Never {
                assign Revision to 3
              }
              when proposal Accepted {
                invoke Fail
              }
            }
            """;
        var dir = HostingTestSupport.TempDir();
        Write(dir, "authoring.poly", V13Authoring);
        Write(dir, "zeta.poly", failing);
        var steps = """
            [
              {"op":"create","domain":"authoring","entity":"Proposal","properties":{"Id":"p1"},"as":"p"},
              {"op":"create","domain":"zeta","entity":"AuditLog","properties":{"Id":"p1","proposalId":"p1","DocumentId":"doc_1"},"as":"f"},
              {"op":"invoke","domain":"authoring","instanceId":"p","action":"Accept","args":{"request":{"documentId":"doc_1","revision":42}}}
            ]
            """;

        var (exit, stdout, stderr) = Run(["simulate", dir, "--steps", steps, "--format", "json"]);

        await Assert.That(exit).IsEqualTo(1).Because(stdout + stderr);
        var trace = JsonNode.Parse(stdout)!["trace"]!.AsArray();
        var invoke = trace.Single(entry => (string?)entry!["op"] == "invoke")!;
        await Assert.That((bool)invoke["ok"]!).IsFalse();
        await Assert.That(invoke["subscriptionDeliveries"]!.AsArray().Count).IsEqualTo(1);
        await Assert.That((bool)invoke["subscriptionDeliveries"]![0]!["ok"]!).IsFalse();
    }

    [Test]
    public async Task Simulate_ExplicitDeferredExternalRelay_RequiresDrainStep() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "authoring.poly", V13Authoring);
        Write(dir, "realtime.poly", V13Realtime);
        var steps = """
            [
              {"op":"create","domain":"authoring","entity":"Proposal","properties":{"Id":"p1"},"as":"p"},
              {"op":"create","domain":"realtime","entity":"DocumentFeed","properties":{"Id":"p1","proposalId":"p1","DocumentId":"doc_1"},"as":"f"},
              {"op":"invoke","domain":"authoring","instanceId":"p","action":"Accept","args":{"request":{"documentId":"doc_1","revision":42}}},
              {"op":"get","domain":"realtime","instanceId":"f"},
              {"op":"drain"},
              {"op":"get","domain":"realtime","instanceId":"f"}
            ]
            """;

        var (exit, stdout, stderr) = Run(["simulate", dir, "--steps", steps, "--defer", "--format", "json"]);

        await Assert.That(exit).IsEqualTo(0).Because(stdout + stderr);
        var trace = JsonNode.Parse(stdout)!["trace"]!.AsArray();
        var gets = trace.Where(entry => (string?)entry!["op"] == "get").Select(entry => (string)entry!["message"]!).ToList();
        await Assert.That(gets[0]).Contains("Revision=0");
        await Assert.That(gets[1]).Contains("Revision=7");
        var drain = trace.Single(entry => (string?)entry!["op"] == "drain")!;
        await Assert.That((bool)drain["ok"]!).IsTrue();
    }

    [Test]
    public async Task Build_DirectoryWorkspace_LowercaseOwnerAndDecimalPayload_MapsContractTypes() {
        const string billing = """
            domain billing
            Unit: public enum { Day, Month }
            Money: public value {
              Amount: Decimal
              At: Date
              Ref: Uuid
              Unit: Unit
            }
            Ledger: public entity key(Id) {
              Id: Text
              Charge: public action (request: Money) { }
            }
            """;
        const string mcp = """
            domain mcp
            uses billing
            Wallet: entity {
              Id: Text
              ledger: Ledger optional
              Last: Text default("")
              Check: action (request: Money) {
                assign Last to "ok"
                invoke ledger.Charge(request: request)
              }
            }
            """;
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", billing);
        Write(dir, "mcp.poly", mcp);
        var outDir = Path.Combine(dir, "out");

        var (exit, stdout, stderr) = Run(["build", dir, "--out", outDir]);

        await Assert.That(exit).IsEqualTo(0).Because(stdout + stderr);
        var contracts = File.ReadAllText(Path.Combine(outDir, "Contracts", "Billing.cs"));
        await Assert.That(contracts).Contains("namespace Poly.Generated.Billing;");
        await Assert.That(contracts).Contains("public required decimal Amount");
        await Assert.That(contracts).Contains("public required DateOnly At");
        await Assert.That(contracts).Contains("public required Guid Ref");
        var aliases = File.ReadAllText(Path.Combine(outDir, "mcp", "GlobalUsings.cs"));
        await Assert.That(aliases).Contains("global using Money = global::Poly.Generated.Billing.Money;");
        await Assert.That(aliases).DoesNotContain("global::Poly.Generated.billing.");
        var integration = File.ReadAllText(Path.Combine(outDir, "Host", "WorkspaceIntegration.cs"));
        await Assert.That(integration).Contains("BillingLedgerAccessAdapter");
        await Assert.That(integration).DoesNotContain("global::Poly.Generated.billing.");
        await Assert.That(integration).DoesNotContain("global::Poly.Generated.mcp.");
    }
}
