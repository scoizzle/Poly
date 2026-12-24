using System.Text.Json.Nodes;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling.Samples;

/// <summary>
/// The Fulfillment sample end to end: fulfillment.poly, its checked-in generated library, and the compiled CLI over it,
/// run as a process. Every expected number is worked out by hand from the rules in fulfillment.poly.
/// </summary>
public class FulfillmentCliTests {
    private const string Cli = "Poly.Samples.Fulfillment.Cli";
    private const string Library = "Fulfillment";

    private static readonly string _sample = Path.Combine(HostingTestSupport.RepoRoot(), "src", "Poly.Samples.Fulfillment");

    [Test]
    public async Task SubmitAndShip_FromFile_PricesChargesAndWithdrawsStock() {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "request.json");
        await File.WriteAllTextAsync(path, Request("""
            {"reference":"SO-1","customer":"ACME","level":"Express","tracking":"1Z999",
             "lines":[{"sku":"BOLT-10","quantity":10}],"steps":["submit","ship"]}
            """));

        var run = await PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles(Cli).Dll, [path]));

        await Assert.That(run.ExitCode).IsEqualTo(0);
        await Assert.That(run.Stderr).IsEmpty();
        var result = JsonNode.Parse(run.Stdout)!;
        var order = result["orders"]![0]!;
        await Assert.That(Text(order["stage"])).IsEqualTo("Shipped");
        await Assert.That(Text(order["tracking"])).IsEqualTo("1Z999");
        await Assert.That(order["rejection"]).IsNull();
        await AssertPrice(order, subtotal: 25m, discount: 0m, shipping: 19.95m, total: 44.95m);
        await AssertStock(result, "BOLT-10", available: 490, reserved: 0);
        await Assert.That(Owed(result)).IsEqualTo(44.95m);
    }

    [Test]
    public async Task SameRequest_RunTwice_PrintsTheSameExactJson() {
        const string request = """
            {"customers":[{"code":"ACME","creditLimit":5000,"owed":0}],
             "stock":[{"sku":"BOLT-10","unitPrice":2.5,"available":60,"reorderPoint":50}],
             "orders":[
               {"reference":"SO-1","customer":"ACME","level":"Express","tracking":"1Z999",
                "lines":[{"sku":"BOLT-10","quantity":10}],"steps":["submit","ship"]}]}
            """;
        const string expected = """
            {
              "orders": [
                {
                  "reference": "SO-1",
                  "stage": "Shipped",
                  "level": "Express",
                  "subtotal": 25.0,
                  "discount": 0,
                  "shipping": 19.95,
                  "total": 44.95,
                  "tracking": "1Z999",
                  "lines": [
                    {
                      "sku": "BOLT-10",
                      "quantity": 10,
                      "unitPrice": 2.5,
                      "amount": 25.0
                    }
                  ],
                  "rejection": null
                }
              ],
              "customers": [
                {
                  "code": "ACME",
                  "creditLimit": 5000,
                  "owed": 44.95
                }
              ],
              "stock": [
                {
                  "sku": "BOLT-10",
                  "available": 50,
                  "reserved": 0,
                  "needsReorder": true
                }
              ],
              "rejections": []
            }

            """;

        var first = await RunAsync(request);
        var second = await RunAsync(request);

        await Assert.That(first.Stdout).IsEqualTo(expected.ReplaceLineEndings("\n"));
        await Assert.That(second.Stdout).IsEqualTo(first.Stdout);
        await Assert.That((first.ExitCode, second.ExitCode)).IsEqualTo((0, 0));
    }

    [Test]
    // 500 * 0.05 = 25, and Standard ships free from 100.
    [Arguments("UNIT", 500, "Standard", "500", "25", "0", "475")]
    [Arguments("UNIT", 499, "Standard", "499", "0", "0", "499")]
    // 1000 * 0.1 = 100.
    [Arguments("UNIT", 1000, "Standard", "1000", "100", "0", "900")]
    // 500.1 * 0.05 = 25.005: away from zero gives 25.01, to even gives 25.00.
    [Arguments("ODD", 1, "Standard", "500.1", "25.01", "0", "475.09")]
    [Arguments("UNIT", 100, "Standard", "100", "0", "0", "100")]
    [Arguments("UNIT", 99, "Standard", "99", "0", "7.5", "106.5")]
    [Arguments("UNIT", 100, "Express", "100", "0", "19.95", "119.95")]
    [Arguments("UNIT", 100, "Overnight", "100", "0", "45.5", "145.5")]
    public async Task Quote_PricesByTierAndServiceLevel(
        string sku, int quantity, string level, string subtotal, string discount, string shipping, string total) {
        var run = await RunAsync($$"""
            {"customers":[{"code":"ACME","creditLimit":5000}],
             "stock":[{"sku":"UNIT","unitPrice":1,"available":5000},{"sku":"ODD","unitPrice":500.1,"available":5}],
             "orders":[{"reference":"Q-1","customer":"ACME","level":"{{level}}","lines":[{"sku":"{{sku}}","quantity":{{quantity}}}]}]}
            """);

        await Assert.That(run.ExitCode).IsEqualTo(0);
        var result = JsonNode.Parse(run.Stdout)!;
        var order = result["orders"]![0]!;
        await Assert.That(Text(order["stage"])).IsEqualTo("Draft");
        await AssertPrice(order, Money(subtotal), Money(discount), Money(shipping), Money(total));
        await Assert.That(Owed(result)).IsEqualTo(0m).Because("a quote takes no credit");
    }

    [Test]
    public async Task Submit_OverCreditLimit_IsRejectedByWithinCredit() {
        // 10 * 2.5 + 7.5 = 32.5 against a limit of 32.
        var result = await RejectedAsync("""
            {"customers":[{"code":"ACME","creditLimit":32}],
             "stock":[{"sku":"BOLT-10","unitPrice":2.5,"available":500}],
             "orders":[{"reference":"SO-1","customer":"ACME","lines":[{"sku":"BOLT-10","quantity":10}],"steps":["submit"]}]}
            """);

        await AssertRejection(result["orders"]![0]!, "submit", "Policy", "Order.Submit", "WithinCredit");
        await Assert.That(Owed(result)).IsEqualTo(0m);
        await AssertStock(result, "BOLT-10", available: 500, reserved: 0);
    }

    [Test]
    public async Task Submit_CreditUsedByAnEarlierOrder_RejectsOnlyTheLaterOrder() {
        // Each order totals 32.5; the limit of 60 covers one, and the third, 2.5 + 7.5 = 10, still fits.
        var result = await RejectedAsync("""
            {"customers":[{"code":"ACME","creditLimit":60}],
             "stock":[{"sku":"BOLT-10","unitPrice":2.5,"available":500}],
             "orders":[
               {"reference":"SO-1","customer":"ACME","lines":[{"sku":"BOLT-10","quantity":10}],"steps":["submit"]},
               {"reference":"SO-2","customer":"ACME","lines":[{"sku":"BOLT-10","quantity":10}],"steps":["submit"]},
               {"reference":"SO-3","customer":"ACME","lines":[{"sku":"BOLT-10","quantity":1}],"steps":["submit"]}]}
            """);

        var orders = result["orders"]!.AsArray();
        await Assert.That(string.Join(',', orders.Select(order => Text(order!["stage"])))).IsEqualTo("Allocated,Draft,Allocated");
        await AssertRejection(orders[1]!, "submit", "Policy", "Order.Submit", "WithinCredit");
        await Assert.That(Owed(result)).IsEqualTo(42.5m);
        await AssertStock(result, "BOLT-10", available: 489, reserved: 11);
    }

    [Test]
    public async Task Submit_WithNoLines_IsRejectedByHasLines() {
        var result = await RejectedAsync(Request("""{"reference":"SO-1","customer":"ACME","steps":["submit"]}"""));

        await AssertRejection(result["orders"]![0]!, "submit", "Policy", "Order.Submit", "HasLines");
    }

    [Test]
    public async Task Submit_OversellOnTheSecondLine_RollsBackTheChargeAndTheFirstReservation() {
        var result = await RejectedAsync(Request("""
            {"reference":"SO-1","customer":"ACME","lines":[{"sku":"BOLT-10","quantity":10},{"sku":"NUT-10","quantity":4}],"steps":["submit"]}
            """));

        var order = result["orders"]![0]!;
        await AssertRejection(order, "submit", "Policy", "Order.Submit.OrderLine.Reserve", "StockAvailable");
        await Assert.That(Text(order["stage"])).IsEqualTo("Draft");
        await Assert.That(Owed(result)).IsEqualTo(0m);
        await AssertStock(result, "BOLT-10", available: 500, reserved: 0);
        await AssertStock(result, "NUT-10", available: 3, reserved: 0);
    }

    [Test]
    public async Task AddLine_QuantityZero_IsRejectedByQuantityInRange() {
        var result = await RejectedAsync(Request("""{"reference":"SO-1","customer":"ACME","lines":[{"sku":"BOLT-10","quantity":0}],"steps":["submit"]}"""));

        var order = result["orders"]![0]!;
        await AssertRejection(order, "addLine", "Policy", "Order.AddLine.OrderLine.Create", "QuantityInRange");
        await Assert.That(order["lines"]!.AsArray()).IsEmpty();
    }

    [Test]
    public async Task Stock_SkuOutsideThePattern_IsRejectedAndNoOrderRuns() {
        var result = await RejectedAsync("""
            {"customers":[{"code":"ACME","creditLimit":5000}],
             "stock":[{"sku":"NUT-10","unitPrice":1,"available":3},{"sku":"bolt 10","unitPrice":2.5,"available":500}],
             "orders":[{"reference":"SO-1","customer":"ACME","lines":[{"sku":"NUT-10","quantity":1}],"steps":["submit"]}]}
            """);

        await AssertSetupRejection(result, "stock[1]", "Pattern", "StockItem.Sku");
        await Assert.That(result["orders"]!.AsArray()).IsEmpty();
        await AssertStock(result, "NUT-10", available: 3, reserved: 0);
    }

    [Test]
    public async Task Customer_MissingCreditLimit_IsRequired() {
        var result = await RejectedAsync("""{"customers":[{"code":"ACME"}]}""");

        await AssertSetupRejection(result, "customers[0]", "Required", "Customer.CreditLimit");
    }

    [Test]
    public async Task Order_MissingReference_PrintsOnlyItsReferenceAndRejection() {
        var result = await RejectedAsync(Request("""{"customer":"ACME"}"""));

        var order = result["orders"]![0]!;
        await AssertRejection(order, "create", "Required", "Order.Reference", guard: null);
        await Assert.That(string.Join(',', order.AsObject().Select(member => member.Key))).IsEqualTo("reference,rejection");
    }

    [Test]
    public async Task Ship_TrackingTooShort_IsRejected() {
        var result = await RejectedAsync(Request("""
            {"reference":"SO-1","customer":"ACME","tracking":"ab","lines":[{"sku":"BOLT-10","quantity":10}],"steps":["submit","ship"]}
            """));

        await AssertRejection(result["orders"]![0]!, "ship", "Policy", "Order.Ship", "TrackingValid");
    }

    [Test]
    public async Task Ship_OnADraftOrder_IsAStageRejection() {
        var result = await RejectedAsync(Request("""
            {"reference":"SO-1","customer":"ACME","tracking":"1Z999","lines":[{"sku":"BOLT-10","quantity":10}],"steps":["ship"]}
            """));

        var order = result["orders"]![0]!;
        await AssertRejection(order, "ship", "Stage", "Order.Ship", "Allocated");
        await Assert.That(order["tracking"]).IsNull();
        await AssertStock(result, "BOLT-10", available: 500, reserved: 0);
    }

    [Test]
    public async Task Cancel_AfterSubmit_RestoresStockAndCredit() {
        // The first order stays allocated, so the restored numbers are the cancelled order's alone.
        var run = await RunAsync(Request("""
            {"reference":"SO-1","customer":"ACME","lines":[{"sku":"BOLT-10","quantity":10}],"steps":["submit"]},
            {"reference":"SO-2","customer":"ACME","lines":[{"sku":"BOLT-10","quantity":20}],"steps":["submit","cancel"]}
            """));

        await Assert.That(run.ExitCode).IsEqualTo(0);
        var result = JsonNode.Parse(run.Stdout)!;
        await Assert.That(Text(result["orders"]![1]!["stage"])).IsEqualTo("Cancelled");
        await Assert.That(Owed(result)).IsEqualTo(32.5m);
        await AssertStock(result, "BOLT-10", available: 490, reserved: 10);
    }

    [Test]
    [Arguments("""{"orders":[""")]
    [Arguments("null")]
    [Arguments("""{"orders":[null]}""")]
    [Arguments("""{"orders":[{"reference":"SO-1","priority":1}]}""")]
    [Arguments("""{"orders":[{"reference":"SO-1","steps":["pay"]}]}""")]
    [Arguments("""{"orders":[{"reference":"SO-1","tracking":"1Z999","steps":["submit, ship"]}]}""")]
    [Arguments("""{"orders":[{"reference":"SO-1","tracking":"1Z999","steps":[0]}]}""")]
    [Arguments("""{"orders":[{"reference":"SO-1","level":"Standard, Express"}]}""")]
    [Arguments("""{"orders":[{"reference":"SO-1","level":1}]}""")]
    [Arguments("""{"orders":[{"reference":"SO-1","lines":[{"sku":"NOPE","quantity":1}]}]}""")]
    [Arguments("""{"stock":[{"sku":"NUT-10","unitPrice":1,"available":3}],"orders":[{"reference":"SO-1","lines":[{"sku":"NUT-10"}]}]}""")]
    [Arguments("""{"orders":[{"reference":"SO-1","customer":"NOPE"}]}""")]
    [Arguments("""{"orders":[{"reference":"SO-1"},{"reference":"SO-1"}]}""")]
    [Arguments("""{"customers":[{"code":"ACME"},{"code":"ACME"}]}""")]
    [Arguments("""{"stock":[{"sku":"NUT-10"},{"sku":"NUT-10"}]}""")]
    [Arguments("""{"orders":[{"reference":"SO-1","steps":["ship"]}]}""")]
    public async Task BadRequest_ExitsTwoWithOneErrorLine(string request) => await AssertBadInput(await RunAsync(request));

    [Test]
    public async Task BadUsage_ExitsTwoWithOneErrorLine() {
        string[][] usages = [[], ["-", "--format", "xml"], ["-", "--format"], ["-", "extra.json"], ["--verbose"], ["no-such-file.json"]];
        foreach (var args in usages)
            await AssertBadInput(await PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles(Cli).Dll, args) { StdinText = "{}" }));
    }

    [Test]
    public async Task TextFormat_FromStdin_PrintsMoneyWithTwoDecimals() {
        var run = await RunAsync(Request("""
            {"reference":"SO-1","customer":"ACME","level":"Overnight","lines":[{"sku":"BOLT-10","quantity":10}],"steps":["submit"]}
            """), "--format", "text");

        await Assert.That(run.ExitCode).IsEqualTo(0);
        await Assert.That(run.Stdout).IsEqualTo("""
            Order SO-1: Allocated, Overnight
              BOLT-10 10 x 2.50 = 25.00
              subtotal 25.00, discount 0.00, shipping 45.50, total 70.50
            Customer ACME: owes 70.50 of 5000.00
            Stock BOLT-10: 490 available, 10 reserved
            Stock NUT-10: 3 available, 0 reserved

            """.ReplaceLineEndings("\n"));
    }

    [Test]
    public async Task PolyBuild_OfTheSample_ReproducesTheCheckedInLibrary() {
        using var temp = new TempDirectory();

        var build = await PolyProcess.BuildAsync(Path.Combine(_sample, "fulfillment.poly"), temp.Path);

        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stderr);
        var expected = ReadTree(Path.Combine(_sample, Library));
        var actual = ReadTree(Path.Combine(temp.Path, Library));
        await Assert.That(expected).IsNotEmpty();
        await Assert.That(string.Join('\n', actual.Keys)).IsEqualTo(string.Join('\n', expected.Keys));
        foreach (var (name, content) in expected)
            await Assert.That(actual[name]).IsEqualTo(content).Because($"{name} is poly build output; regenerate it");
    }

    [Test]
    public async Task DomainChange_ReachesTheUnchangedCli() {
        const string rate = "Subtotal >= 1000 -> Subtotal * 0.1,";
        var request = Request("""{"reference":"Q-1","customer":"ACME","lines":[{"sku":"BOLT-10","quantity":400}]}""");
        using var temp = new TempDirectory();
        var poly = await File.ReadAllTextAsync(Path.Combine(_sample, "fulfillment.poly"));
        await Assert.That(poly.Split(rate).Length).IsEqualTo(2).Because("the 10% rate appears exactly once");
        var changed = Path.Combine(temp.Path, "fulfillment.poly");
        await File.WriteAllTextAsync(changed, poly.Replace(rate, "Subtotal >= 1000 -> Subtotal * 0.2,", StringComparison.Ordinal));
        var build = await PolyProcess.BuildAsync(changed, temp.Path);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stderr);

        var app = Directory.CreateDirectory(Path.Combine(temp.Path, "app")).FullName;
        var (dll, runtimeConfig) = PolyProcess.HostFiles(Cli);
        foreach (var file in new[] { dll, runtimeConfig, Path.ChangeExtension(dll, ".deps.json") })
            File.Copy(file, Path.Combine(app, Path.GetFileName(file)));
        await CompileLibrary(Path.Combine(temp.Path, Library), Path.Combine(app, Library + ".dll"));

        var before = await RunAsync(request);
        var after = await PolyProcess.RunAsync(new ChildSpec(Path.Combine(app, Cli + ".dll"), ["-"]) { StdinText = request });

        await Assert.That((before.ExitCode, after.ExitCode)).IsEqualTo((0, 0)).Because(after.Stderr);
        await AssertPrice(JsonNode.Parse(before.Stdout)!["orders"]![0]!, subtotal: 1000m, discount: 100m, shipping: 0m, total: 900m);
        await AssertPrice(JsonNode.Parse(after.Stdout)!["orders"]![0]!, subtotal: 1000m, discount: 200m, shipping: 0m, total: 800m);
    }

    /// <summary>Compiles generated sources under the library's identity, version included, so the built CLI binds to them.</summary>
    private static async Task CompileLibrary(string sources, string output) {
        // The SDK stamps 1.0.0.0 by default, and the runtime refuses a lower version than the CLI was built against.
        var trees = Directory.GetFiles(sources, "*.cs").Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file))
            .Append(CSharpSyntaxTree.ParseText("[assembly: System.Reflection.AssemblyVersion(\"1.0.0.0\")]"));
        // The platform set includes this suite's own references, the sample library among them; keep the shared framework only.
        var framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var compilation = CSharpCompilation.Create(Library, trees,
            RoslynReferences.Platform.Where(reference => Path.GetDirectoryName(reference.Display) == framework),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var emitted = compilation.Emit(output);
        await Assert.That(emitted.Success).IsTrue()
            .Because(string.Join('\n', emitted.Diagnostics.Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)));
    }

    /// <summary>A request with credit of 5000, 500 bolts at 2.5 and 3 nuts at 1.</summary>
    private static string Request(string orders) => $$"""
        {"customers":[{"code":"ACME","creditLimit":5000}],
         "stock":[{"sku":"BOLT-10","unitPrice":2.5,"available":500},{"sku":"NUT-10","unitPrice":1,"available":3}],
         "orders":[{{orders}}]}
        """;

    private static Task<ProcessResult> RunAsync(string request, params string[] options) =>
        PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles(Cli).Dll, ["-", .. options]) { StdinText = request });

    private static async Task<JsonNode> RejectedAsync(string request) {
        var run = await RunAsync(request);
        await Assert.That(run.ExitCode).IsEqualTo(1).Because(run.Stderr);
        return JsonNode.Parse(run.Stdout)!;
    }

    private static async Task AssertBadInput(ProcessResult run) {
        await Assert.That(run.ExitCode).IsEqualTo(2);
        await Assert.That(run.Stdout).IsEmpty();
        await Assert.That(run.Stderr.TrimEnd().Split('\n').Length).IsEqualTo(1).Because(run.Stderr);
        await Assert.That(run.Stderr.Trim()).IsNotEmpty();
    }

    private static async Task AssertPrice(JsonNode order, decimal subtotal, decimal discount, decimal shipping, decimal total) =>
        await Assert.That((Number(order["subtotal"]), Number(order["discount"]), Number(order["shipping"]), Number(order["total"])))
            .IsEqualTo((subtotal, discount, shipping, total));

    private static async Task AssertStock(JsonNode result, string sku, long available, long reserved) {
        var item = result["stock"]!.AsArray().Single(entry => Text(entry!["sku"]) == sku)!;
        await Assert.That((item["available"]!.GetValue<long>(), item["reserved"]!.GetValue<long>())).IsEqualTo((available, reserved));
    }

    private static async Task AssertRejection(JsonNode order, string step, string kind, string elementPath, string? guard) {
        var rejection = order["rejection"]!;
        await Assert.That((Text(rejection["step"]), Text(rejection["kind"]), Text(rejection["elementPath"]), Text(rejection["guard"])))
            .IsEqualTo((step, kind, elementPath, guard));
    }

    private static async Task AssertSetupRejection(JsonNode result, string subject, string kind, string elementPath) {
        var rejection = result["rejections"]!.AsArray().Single()!;
        await Assert.That((Text(rejection["subject"]), Text(rejection["kind"]), Text(rejection["elementPath"])))
            .IsEqualTo((subject, kind, elementPath));
    }

    private static string? Text(JsonNode? node) => node?.GetValue<string>();

    private static decimal Number(JsonNode? node) => node!.GetValue<decimal>();

    private static decimal Money(string text) => decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

    private static decimal Owed(JsonNode result) => Number(result["customers"]![0]!["owed"]);

    // Top level only: poly build writes no subdirectory, and the SDK's bin and obj sit beside the checked-in files.
    private static SortedDictionary<string, string> ReadTree(string directory) => new(
        Directory.EnumerateFiles(directory).ToDictionary(
            file => Path.GetRelativePath(directory, file).Replace('\\', '/'),
            file => File.ReadAllText(file).ReplaceLineEndings("\n")), StringComparer.Ordinal);

    private sealed class TempDirectory : IDisposable {
        public string Path { get; } = Directory.CreateTempSubdirectory("poly-fulfillment-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
