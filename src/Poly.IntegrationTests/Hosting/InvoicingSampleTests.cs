using System.Text;
using System.Text.Json;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// The invoicing sample (demo/invoicing): the SDK builds its model into a host, and that host answers the
/// lifecycle and the refusals documented in demo/invoicing/README.md. Answers are asserted by status, media
/// type, and the problem's title, elementPath and guard; message text is never asserted.
/// </summary>
public class InvoicingSampleTests {
    private const string Customer = """{"Code":"ACME","Name":"Acme","Email":"ap@acme.test","CreditLimit":1000}""";
    private const string Draft = """{"Number":"INV-0001","Currency":"EUR"}""";
    private const string Invoice = "/api/customers/ACME/invoices/INV-0001";

    private static string SampleDirectory => Path.Combine(GoldenDomains.RepoRoot, "demo", "invoicing");

    private static string Model() => File.ReadAllText(Path.Combine(SampleDirectory, "invoicing.poly"));

    [After(Class)]
    public static async Task NoRecordedChildSurvivesTheClass() {
        var alive = PackOracle.RecordedChildPids.Where(PackOracle.IsProcessAlive).ToArray();
        await Assert.That(alive).IsEmpty();
    }

    [Test]
    [Category("OracleFull")]
    [Timeout(480_000)]
    public async Task SampleProject_BuiltByTheSdk_ServesTheInvoiceLifecycle(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var project = Path.Combine(SampleDirectory, "Invoicing.csproj");
        var build = await PolyProcess.RunAsync(new ChildSpec("build",
            [project, "-c", configuration, "-nodeReuse:false", "-p:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(6),
        });
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout);

        var dll = Path.Combine(SampleDirectory, "bin", configuration, "net11.0", "Invoicing.dll");
        var app = new CompiledApp(Path.GetDirectoryName(dll)!, dll, "Invoicing", "sdk");
        await using var oracle = await PackOracle.BootAppAsync(app);

        await Seed(oracle);
        using (var added = await Post(oracle, $"{Invoice}/addline", """{"Description":"Work","Quantity":4,"UnitPrice":150.25}"""))
            await ExpectStatus(added, 200);
        using (var issued = await Post(oracle, $"{Invoice}/issue", "{}"))
            await ExpectStatus(issued, 200);
        using (var first = await Post(oracle, $"{Invoice}/recordpayment", """{"Reference":"W1","Amount":300}"""))
            await ExpectStatus(first, 200);
        using (var second = await Post(oracle, $"{Invoice}/recordpayment", """{"Reference":"W2","Amount":301}"""))
            await ExpectStatus(second, 200);
        using (var closed = await Post(oracle, $"{Invoice}/close", "{}"))
            await ExpectStatus(closed, 200);

        using var get = await oracle.Client.GetAsync(Invoice);
        await ExpectStatus(get, 200);
        using var json = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        var root = json.RootElement;
        await Assert.That(root.GetProperty("currentStage").GetString()).IsEqualTo("Paid");
        await Assert.That(root.GetProperty("balance").GetDecimal()).IsEqualTo(0m);
        var references = root.GetProperty("payments").EnumerateArray().Select(p => p.GetProperty("reference").GetString());
        await Assert.That(string.Join(",", references)).IsEqualTo("W1,W2");
    }

    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task BrokenRules_AnswerProblemDetails_AndLeaveTheInvoiceUnchanged(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(new PackOracleDomain("Invoicing", Model(), "/api/customers"));

        using (var badEmail = await Post(oracle, "/api/customers", """{"Code":"BAD","Name":"Bad","Email":"nope","CreditLimit":1000}"""))
            await ExpectProblem(badEmail, 400, "Pattern", "Customer.Email", null);

        await Seed(oracle);
        using (var duplicate = await Post(oracle, "/api/customers/ACME/draftinvoice", Draft))
            await ExpectProblem(duplicate, 409, "Unique", "Customer.DraftInvoice.Invoice.Number", null);

        using (var empty = await Post(oracle, $"{Invoice}/issue", "{}"))
            await ExpectProblem(empty, 422, "Policy", "Invoice.Issue", "HasLines");

        using (var zero = await Post(oracle, $"{Invoice}/addline", """{"Description":"Work","Quantity":0,"UnitPrice":100}"""))
            await ExpectProblem(zero, 400, "Range", "Invoice.AddLine.InvoiceLine.Quantity", null);

        using (var added = await Post(oracle, $"{Invoice}/addline", """{"Description":"Work","Quantity":4,"UnitPrice":150.25}"""))
            await ExpectStatus(added, 200);
        using (var issued = await Post(oracle, $"{Invoice}/issue", "{}"))
            await ExpectStatus(issued, 200);
        using (var late = await Post(oracle, $"{Invoice}/addline", """{"Description":"Late","Quantity":1,"UnitPrice":1}"""))
            await ExpectProblem(late, 409, "Stage", "Invoice.AddLine", "Draft");

        using (var overpay = await Post(oracle, $"{Invoice}/recordpayment", """{"Reference":"W1","Amount":900}"""))
            await ExpectProblem(overpay, 400, "Range", "Invoice.Balance", null);
        await AssertInvoice(oracle, balance: 601m, payments: []);

        using (var paid = await Post(oracle, $"{Invoice}/recordpayment", """{"Reference":"W2","Amount":600}"""))
            await ExpectStatus(paid, 200);
        using (var close = await Post(oracle, $"{Invoice}/close", "{}"))
            await ExpectProblem(close, 422, "Policy", "Invoice.Close", "Settled");
        using (var cancel = await Post(oracle, $"{Invoice}/cancel", "{}"))
            await ExpectProblem(cancel, 422, "Policy", "Invoice.Cancel", "Untouched");
    }

    [Test]
    [Category("OracleFull")]
    [Timeout(600_000)]
    public async Task EditedRule_ChangesTheLiveAnswer(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string rule = "WithinCreditLimit: policy { Total <= customer CreditLimit }";
        const string edited = "WithinCreditLimit: policy { Total <= customer CreditLimit * 1.5 }";
        var model = Model();
        await Assert.That(model.Contains(rule)).IsTrue();
        var relaxed = model.Replace(rule, edited);
        await Assert.That(relaxed).IsNotEqualTo(model);

        await using (var asWritten = await PackOracle.BootAsync(new PackOracleDomain("Invoicing", model, "/api/customers"))) {
            await Seed(asWritten);
            using var response = await IssueOverCreditLimit(asWritten);
            await ExpectProblem(response, 422, "Policy", "Invoice.Issue", "WithinCreditLimit");
        }

        await using var changed = await PackOracle.BootAsync(new PackOracleDomain("Invoicing", relaxed, "/api/customers"));
        await Seed(changed);
        using var answer = await IssueOverCreditLimit(changed);
        await ExpectStatus(answer, 200);
        await AssertInvoice(changed, stage: "Issued");
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> Post(PackOracle oracle, string path, string body) =>
        oracle.Client.PostAsync(path, Json(body));

    private static async Task Seed(PackOracle oracle) {
        using (var customer = await Post(oracle, "/api/customers", Customer))
            await ExpectStatus(customer, 201);
        using (var draft = await Post(oracle, "/api/customers/ACME/draftinvoice", Draft))
            await ExpectStatus(draft, 200);
    }

    /// <summary>Two lines of 600 (a total of 1200) against a credit limit of 1000, then issue.</summary>
    private static async Task<HttpResponseMessage> IssueOverCreditLimit(PackOracle oracle) {
        using (var added = await Post(oracle, $"{Invoice}/addline", """{"Description":"Work","Quantity":2,"UnitPrice":600}"""))
            await ExpectStatus(added, 200);
        return await Post(oracle, $"{Invoice}/issue", "{}");
    }

    private static async Task ExpectStatus(HttpResponseMessage response, int status) =>
        await Assert.That((int)response.StatusCode).IsEqualTo(status);

    private static async Task ExpectProblem(HttpResponseMessage response, int status, string title, string? elementPath, string? guard) {
        await ExpectStatus(response, status);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        string? Text(string name) => root.TryGetProperty(name, out var value) ? value.GetString() : null;
        await Assert.That(root.GetProperty("status").GetInt32()).IsEqualTo(status);
        await Assert.That(root.GetProperty("title").GetString()).IsEqualTo(title);
        await Assert.That(Text("elementPath")).IsEqualTo(elementPath);
        await Assert.That(Text("guard")).IsEqualTo(guard);
    }

    /// <summary>The invoice as the host reports it: balance, the payment references, and the current stage when given.</summary>
    private static async Task AssertInvoice(PackOracle oracle, decimal? balance = null, string[]? payments = null, string? stage = null) {
        using var response = await oracle.Client.GetAsync(Invoice);
        await ExpectStatus(response, 200);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        if (balance is not null)
            await Assert.That(root.GetProperty("balance").GetDecimal()).IsEqualTo(balance.Value);
        if (payments is not null) {
            var references = root.GetProperty("payments").EnumerateArray().Select(p => p.GetProperty("reference").GetString());
            await Assert.That(string.Join(",", references)).IsEqualTo(string.Join(",", payments));
        }
        if (stage is not null)
            await Assert.That(root.GetProperty("currentStage").GetString()).IsEqualTo(stage);
    }
}
