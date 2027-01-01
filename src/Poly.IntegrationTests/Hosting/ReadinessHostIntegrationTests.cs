using Poly.Extensions.Storage;
using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// Readiness #1926 generated-Host regressions: facts-action subscription hooks dispatch across
/// domains in the shared transaction and a clean Release build has no dead subscription-version
/// field (#1919), every persistent producer registered by the composition Host gets its schema
/// even without seeds (#1920), and cross-domain missing targets plus malformed value bodies map
/// to canonical ProblemDetails (#1921).
/// </summary>
[ParallelLimiter<ChildProcessTestLimit>]
public sealed class ReadinessHostIntegrationTests {
    private static async Task<string> BuildWorkspaceAsync(
        string directory, string output, params (string File, string Source)[] documents) {
        foreach (var (file, source) in documents)
            await File.WriteAllTextAsync(Path.Combine(directory, file), source);

        var build = await PolyProcess.BuildAsync(directory, output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        var solutionBuild = await PolyProcess.RunAsync(new ChildSpec("build",
            [Path.Combine(output, "PolyWorkspace.slnx"), "-c", "Release", "-warnaserror", .. PolyProcess.IsolatedBuildSwitches]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        var solutionLog = solutionBuild.Stdout + solutionBuild.Stderr;
        await Assert.That(solutionBuild.ExitCode).IsEqualTo(0).Because(solutionLog);
        await Assert.That(solutionLog.Contains(": warning ", StringComparison.OrdinalIgnoreCase)).IsFalse().Because(solutionLog);

        var hostDll = Directory.EnumerateFiles(Path.Combine(output, "Host", "bin", "Release"), "Host.dll", SearchOption.AllDirectories)
            .SingleOrDefault();
        await Assert.That(hostDll).IsNotNull().Because("the Release Host project must produce Host.dll");
        return hostDll!;
    }

    private static async Task RunHarnessAsync(string directory, string hostDll, string programSource) {
        var harness = Path.Combine(directory, "Harness");
        Directory.CreateDirectory(harness);
        await File.WriteAllTextAsync(Path.Combine(harness, "Harness.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>disable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../out/Host/Host.csproj" />
                <PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="{{PersistenceEmitLibrary.EntityFrameworkCoreVersion}}" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), programSource);

        // Release, as the workspace was built: the harness's Host reference is then already up to date instead of
        // a second, Debug build of every generated project.
        var run = await PolyProcess.RunAsync(new ChildSpec("run",
            ["--project", Path.Combine(harness, "Harness.csproj"), "-c", "Release", .. PolyProcess.IsolatedRunSwitches, "--", hostDll]) {
            Env = PolyProcess.Children.Env(new Dictionary<string, string?> {
                ["HARNESS_DOTNET"] = PackOracle.LauncherPath(),
            }),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stdout.Trim()).IsEqualTo("ok");
    }

    private const string HarnessUsings = """
        using System;
        using System.Diagnostics;
        using System.IO;
        using System.Linq;
        using System.Net;
        using System.Net.Http;
        using System.Net.Http.Json;
        using System.Net.Sockets;
        using System.Text;
        using System.Text.Json;
        using System.Threading.Tasks;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        """;

    private const string HarnessCommon = """

        internal static class HarnessSupport {
            public static void Check(bool condition, string message) {
                if (!condition) throw new Exception(message);
            }

            public static void ExecuteScript(SqliteConnection connection, string script) {
                using var command = connection.CreateCommand();
                command.CommandText = script;
                command.ExecuteNonQuery();
            }

            public static int FreePort() {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                return port;
            }

            public static string? JsonString(JsonElement root, string propertyName) {
                foreach (var property in root.EnumerateObject()) {
                    if (!string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    return property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString()
                        : property.Value.ToString();
                }
                return null;
            }

            public static async Task StopAsync(Process process) {
                if (process.HasExited)
                    return;
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }

            public static async Task<Process> StartHostAsync(string hostDll, string baseUrl, Action<ProcessStartInfo> configure) {
                var dotnet = Environment.GetEnvironmentVariable("HARNESS_DOTNET") ?? "dotnet";
                var info = new ProcessStartInfo(dotnet) {
                    WorkingDirectory = Path.GetDirectoryName(hostDll)!,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = false,
                };
                info.ArgumentList.Add(hostDll);
                info.Environment["ASPNETCORE_URLS"] = baseUrl;
                info.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
                info.Environment["DOTNET_gcServer"] = "0";
                configure(info);
                var host = Process.Start(info) ?? throw new Exception("Could not start generated Host.");
                return host;
            }

            public static async Task WaitReadyAsync(Process host, HttpClient client, string path, Func<Task<string>> logs) {
                var deadline = DateTime.UtcNow.AddSeconds(30);
                var ready = false;
                while (DateTime.UtcNow < deadline && !ready) {
                    if (host.HasExited) {
                        var text = await logs();
                        throw new Exception($"Generated Host exited with {host.ExitCode} before listening.\n{text}");
                    }
                    try {
                        using var probe = await client.GetAsync(path);
                        ready = true;
                    }
                    catch (HttpRequestException) {
                        await Task.Delay(150);
                    }
                    catch (TaskCanceledException) {
                        await Task.Delay(150);
                    }
                }
                if (!ready) {
                    await StopAsync(host);
                    var text = await logs();
                    throw new TimeoutException("Generated Host did not listen within 30 seconds.\n" + text);
                }
            }
        }
        """;

    private const string SubscriptionOrders = """
        domain Orders
        uses sqlite

        OrderLine: entity {
          Qty: Number range(1, 100)
        }

        Order: public entity key(Reference) {
          Reference: Text length(1, 40)
          PlacedFlag: Boolean default(false)
          lines: many OrderLine
          HasLines: policy { count lines > 0 }
          AddLine: public action (qty: Number) { create in lines { Qty: qty } }
          Draft: stage {
            Place: public action require HasLines {
              transition to Placed
              assign PlacedFlag to true
            }
          }
          Placed: stage { }
        }
        """;

    private const string SubscriptionInventory = """
        domain Inventory
        uses sqlite
        uses orders

        Reservation: public entity key(Id) {
          Id: Text length(1, 40)
          order: Order
          Confirmed: Boolean default(false)
          when order Placed { assign Confirmed to true }
        }
        """;

    private const string SubscriptionBff = """
        domain Bff
        uses orders
        uses inventory
        uses http

        OrderView: public view (orderReference: Order.Reference) {
          route GET "/api/orders/{orderReference}"
          order: Order where Reference == orderReference
          ref: order.Reference
          placed: order.PlacedFlag
        }

        OrderOps: public entity {
          order: Order
          PlaceOrder: public action -> OrderView {
            route POST "/api/orders/{orderReference}/place"
            invoke order.Place
          }
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_FactsSubscription_DispatchesCrossDomainHandlerAndBuildsWarningFreeRelease(
        CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        var output = Path.Combine(directory, "out");
        var hostDll = await BuildWorkspaceAsync(directory, output,
            ("orders.poly", SubscriptionOrders),
            ("inventory.poly", SubscriptionInventory),
            ("bff.poly", SubscriptionBff));

        const string program = HarnessUsings + "using Inventory;\nusing Orders;\n" + HarnessCommon + """

            internal static class Program {
                private static async Task Main(string[] args) {
                    var hostDll = args[0];
                    var directory = Path.Combine(Path.GetTempPath(), "polyws_1919_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    Process? host = null;
                    try {
                        var dbPath = Path.Combine(directory, "shared.sqlite");
                        var connectionString = "Data Source=" + dbPath;
                        var ordersOptions = new DbContextOptionsBuilder<OrdersDbContext>().UseSqlite(connectionString).Options;
                        var inventoryOptions = new DbContextOptionsBuilder<InventoryDbContext>().UseSqlite(connectionString).Options;
                        using (var connection = new SqliteConnection(connectionString)) {
                            connection.Open();
                            using (var orders = new OrdersDbContext(ordersOptions))
                                HarnessSupport.ExecuteScript(connection, orders.Database.GenerateCreateScript());
                            using (var inventory = new InventoryDbContext(inventoryOptions))
                                HarnessSupport.ExecuteScript(connection, inventory.Database.GenerateCreateScript());
                        }
                        using (var db = new OrdersDbContext(ordersOptions)) {
                            var actions = new OrderActions(db);
                            var created = await actions.CreateAsync("ORD-1");
                            HarnessSupport.Check(created.IsSuccess, "order create failed: " + created.ErrorMessage);
                            var added = await actions.AddLineAsync("ORD-1", 2);
                            HarnessSupport.Check(added.IsSuccess, "order add line failed: " + added.ErrorMessage);
                        }
                        using (var db = new InventoryDbContext(inventoryOptions)) {
                            var reservation = Reservation.Create(id: "RES-1", orderReference: "ORD-1");
                            HarnessSupport.Check(reservation.IsSuccess, "reservation create failed: " + reservation.ErrorMessage);
                            db.Set<Reservation>().Add(reservation.Value);
                            await db.SaveChangesAsync();
                        }

                        var baseUrl = "http://127.0.0.1:" + HarnessSupport.FreePort();
                        host = await HarnessSupport.StartHostAsync(hostDll, baseUrl, info => {
                            info.Environment["ConnectionStrings__Orders"] = connectionString;
                            info.Environment["ConnectionStrings__Inventory"] = connectionString;
                        });
                        var stdout = host.StandardOutput.ReadToEndAsync();
                        var stderr = host.StandardError.ReadToEndAsync();
                        Task<string> Logs() => Task.FromResult(stdout.Result + stderr.Result);
                        using var client = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };
                        await HarnessSupport.WaitReadyAsync(host, client, "/api/orders/ORD-1", Logs);

                        using (var response = await client.PostAsync("/api/orders/ORD-1/place", content: null)) {
                            var body = await response.Content.ReadAsStringAsync();
                            HarnessSupport.Check(response.StatusCode == HttpStatusCode.OK,
                                $"POST place returned {(int)response.StatusCode}: {body}");
                        }
                        using (var db = new OrdersDbContext(ordersOptions)) {
                            var order = db.Set<Order>().Single(row => row.Reference == "ORD-1");
                            HarnessSupport.Check(order.PlacedFlag && order.CurrentStage.ToString() == "Placed",
                                $"producer did not commit: flag={order.PlacedFlag} stage={order.CurrentStage}");
                        }
                        using (var db = new InventoryDbContext(inventoryOptions)) {
                            var reservation = db.Set<Reservation>().Single(row => row.Id == "RES-1");
                            HarnessSupport.Check(reservation.Confirmed,
                                "cross-domain subscription handler was not dispatched");
                        }
                        Console.WriteLine("ok");
                    }
                    finally {
                        if (host is not null)
                            await HarnessSupport.StopAsync(host);
                        try { Directory.Delete(directory, recursive: true); }
                        catch (IOException) { }
                    }
                }
            }
            """;
        await RunHarnessAsync(directory, hostDll, program);
    }

    private const string UnseededAuthoring = """
        domain Authoring
        uses sqlite

        Document: public entity key(Id) {
          Id: Text length(1, 20)
          Title: Text length(1, 80)
        }
        """;

    private const string UnseededBff = """
        domain Bff
        uses authoring
        uses http

        DocumentView: public view (documentId: Document.Id) {
          route GET "/api/documents/{documentId}"
          document: Document where Id == documentId
          id: document.Id
          title: document.Title
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_UnseededProducerView_HostCreatesSchemaAndServes(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        var output = Path.Combine(directory, "out");
        var hostDll = await BuildWorkspaceAsync(directory, output,
            ("authoring.poly", UnseededAuthoring),
            ("bff.poly", UnseededBff));

        const string program = HarnessUsings + "using Authoring;\n" + HarnessCommon + """

            internal static class Program {
                private static async Task Main(string[] args) {
                    var hostDll = args[0];
                    var directory = Path.Combine(Path.GetTempPath(), "polyws_1920_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    Process? host = null;
                    try {
                        var dbPath = Path.Combine(directory, "authoring.sqlite");
                        var connectionString = "Data Source=" + dbPath;
                        var options = new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite(connectionString).Options;
                        var baseUrl = "http://127.0.0.1:" + HarnessSupport.FreePort();
                        host = await HarnessSupport.StartHostAsync(hostDll, baseUrl, info => {
                            info.Environment["ConnectionStrings__Authoring"] = connectionString;
                        });
                        var stdout = host.StandardOutput.ReadToEndAsync();
                        var stderr = host.StandardError.ReadToEndAsync();
                        Task<string> Logs() => Task.FromResult(stdout.Result + stderr.Result);
                        using var client = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };
                        await HarnessSupport.WaitReadyAsync(host, client, "/api/documents/doc1", Logs);

                        using (var missing = await client.GetAsync("/api/documents/doc1")) {
                            var body = await missing.Content.ReadAsStringAsync();
                            HarnessSupport.Check(missing.StatusCode == HttpStatusCode.NotFound,
                                $"GET missing document returned {(int)missing.StatusCode}: {body}");
                        }
                        using (var db = new AuthoringDbContext(options)) {
                            var created = Document.Create(id: "doc1", title: "Document One");
                            HarnessSupport.Check(created.IsSuccess, "document create failed: " + created.ErrorMessage);
                            db.Set<Document>().Add(created.Value);
                            await db.SaveChangesAsync();
                        }
                        using (var found = await client.GetAsync("/api/documents/doc1")) {
                            var body = await found.Content.ReadAsStringAsync();
                            HarnessSupport.Check(found.StatusCode == HttpStatusCode.OK,
                                $"GET document returned {(int)found.StatusCode}: {body}");
                            using var json = JsonDocument.Parse(body);
                            HarnessSupport.Check(HarnessSupport.JsonString(json.RootElement, "id") == "doc1", body);
                            HarnessSupport.Check(HarnessSupport.JsonString(json.RootElement, "title") == "Document One", body);
                        }
                        using (var db = new AuthoringDbContext(options)) {
                            var schemaId = await db.Database
                                .SqlQueryRaw<int>("SELECT user_version AS Value FROM pragma_user_version")
                                .SingleAsync();
                            HarnessSupport.Check(schemaId > 0, "Host schema creation did not stamp a SQLite schema id.");
                        }
                        Console.WriteLine("ok");
                    }
                    finally {
                        if (host is not null)
                            await HarnessSupport.StopAsync(host);
                        try { Directory.Delete(directory, recursive: true); }
                        catch (IOException) { }
                    }
                }
            }
            """;
        await RunHarnessAsync(directory, hostDll, program);
    }

    private const string FailureCatalog = """
        domain Catalog
        uses sqlite

        PriceChange: public value {
          Price: Decimal range(0, 100000)
        }

        Product: public entity key(Sku) {
          Sku: Text length(1, 40)
          Price: Decimal range(0, 100000)
          SetPrice: public action (change: PriceChange) { assign Price to change.Price }
        }

        seed Catalog {
          Product natural Sku {
            Sku: "SKU-001"
            Price: 5
          }
        }
        """;

    private const string FailureBff = """
        domain Bff
        uses catalog
        uses http

        ProductView: public view (productSku: Product.Sku) {
          route GET "/api/products/{productSku}"
          product: Product where Sku == productSku
          sku: product.Sku
          price: product.Price
        }

        CatalogOps: public entity {
          product: Product
          SetPrice: public action (change: PriceChange) -> ProductView {
            route PUT "/api/catalog/products/{productSku}/price"
            invoke product.SetPrice(change: change)
          }
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_MissingTargetMalformedBodyAndViewFault_MapToProblemDetails(
        CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        var output = Path.Combine(directory, "out");
        var hostDll = await BuildWorkspaceAsync(directory, output,
            ("catalog.poly", FailureCatalog),
            ("bff.poly", FailureBff));

        const string program = HarnessUsings + HarnessCommon + """
            internal static class Program {
                private static async Task Main(string[] args) {
                    var hostDll = args[0];
                    var directory = Path.Combine(Path.GetTempPath(), "polyws_1921_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    Process? host = null;
                    try {
                        var dbPath = Path.Combine(directory, "catalog.sqlite");
                        var connectionString = "Data Source=" + dbPath;
                        var baseUrl = "http://127.0.0.1:" + HarnessSupport.FreePort();
                        host = await HarnessSupport.StartHostAsync(hostDll, baseUrl, info => {
                            info.Environment["ConnectionStrings__Catalog"] = connectionString;
                        });
                        var stdout = host.StandardOutput.ReadToEndAsync();
                        var stderr = host.StandardError.ReadToEndAsync();
                        Task<string> Logs() => Task.FromResult(stdout.Result + stderr.Result);
                        using var client = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };
                        await HarnessSupport.WaitReadyAsync(host, client, "/api/products/SKU-001", Logs);

                        static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
                        static async Task<JsonDocument> ProblemAsync(HttpResponseMessage response, int status, string code, string elementPath) {
                            var body = await response.Content.ReadAsStringAsync();
                            HarnessSupport.Check((int)response.StatusCode == status,
                                $"Expected {status} Problem, got {(int)response.StatusCode}: {body}");
                            HarnessSupport.Check(response.Content.Headers.ContentType?.MediaType == "application/problem+json",
                                $"Expected application/problem+json, got '{response.Content.Headers.ContentType?.MediaType}': {body}");
                            var json = JsonDocument.Parse(body);
                            HarnessSupport.Check(HarnessSupport.JsonString(json.RootElement, "code") == code,
                                $"Expected Problem code '{code}', got {body}");
                            HarnessSupport.Check(HarnessSupport.JsonString(json.RootElement, "elementPath") == elementPath,
                                $"Expected Problem elementPath '{elementPath}', got {body}");
                            return json;
                        }

                        using (var missingTarget = await client.PutAsync(
                            "/api/catalog/products/SKU-999/price", Json("{\"price\":5}"))) {
                            using var problem = await ProblemAsync(missingTarget, 404,
                                "Catalog.Product.sku.MissingTarget", "CatalogOps.SetPrice.Product.sku");
                        }
                        using (var missingField = await client.PutAsync(
                            "/api/catalog/products/SKU-001/price", Json("{}"))) {
                            using var problem = await ProblemAsync(missingField, 400,
                                "Bff.change.Price.Required", "change.Price");
                        }
                        using (var wrongType = await client.PutAsync(
                            "/api/catalog/products/SKU-001/price", Json("{\"price\":\"lots\"}"))) {
                            using var problem = await ProblemAsync(wrongType, 400,
                                "Bff.change.Price.Argument", "change.Price");
                        }
                        using (var valid = await client.PutAsync(
                            "/api/catalog/products/SKU-001/price", Json("{\"price\":7}"))) {
                            var body = await valid.Content.ReadAsStringAsync();
                            HarnessSupport.Check(valid.StatusCode == HttpStatusCode.OK,
                                $"PUT valid price returned {(int)valid.StatusCode}: {body}");
                        }
                        using (var connection = new SqliteConnection(connectionString)) {
                            connection.Open();
                            HarnessSupport.ExecuteScript(connection, "DROP TABLE Products;");
                        }
                        using (var faulted = await client.GetAsync("/api/products/SKU-001")) {
                            var body = await faulted.Content.ReadAsStringAsync();
                            HarnessSupport.Check((int)faulted.StatusCode == 500,
                                $"GET view after fault returned {(int)faulted.StatusCode}: {body}");
                            HarnessSupport.Check(faulted.Content.Headers.ContentType?.MediaType == "application/problem+json",
                                $"Expected view fault application/problem+json, got '{faulted.Content.Headers.ContentType?.MediaType}': {body}");
                        }
                        Console.WriteLine("ok");
                    }
                    finally {
                        if (host is not null)
                            await HarnessSupport.StopAsync(host);
                        try { Directory.Delete(directory, recursive: true); }
                        catch (IOException) { }
                    }
                }
            }
            """;
        await RunHarnessAsync(directory, hostDll, program);
    }

    private const string SharedSeedAuthoring = """
        domain Authoring
        uses sqlite

        Tenant: public entity key(Alias) {
          Alias: Text unique length(1, 40)
          Name: Text
        }

        seed Startup {
          Tenant natural Alias {
            Alias: "t1"
            Name: "Tenant One"
          }
        }
        """;

    private const string SharedSeedBilling = """
        domain Billing
        uses sqlite

        Invoice: public entity key(Id) {
          Id: Text length(1, 40)
          Total: Number default(0)
        }
        """;

    private const string SharedSeedBff = """
        domain Bff
        uses authoring
        uses billing
        uses http

        TenantView: public view (tenantAlias: Tenant.Alias) {
          route GET "/api/tenants/{tenantAlias}"
          tenant: Tenant where Alias == tenantAlias
          alias: tenant.Alias
          name: tenant.Name
        }

        InvoiceView: public view (invoiceId: Invoice.Id) {
          route GET "/api/invoices/{invoiceId}"
          invoice: Invoice where Id == invoiceId
          id: invoice.Id
          total: invoice.Total
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltWorkspace_SharedSqliteWithSeedAndNonSeedDomain_RestartsCleanly(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var directory = HostingTestSupport.TempDir();
        var output = Path.Combine(directory, "out");
        var hostDll = await BuildWorkspaceAsync(directory, output,
            ("authoring.poly", SharedSeedAuthoring),
            ("billing.poly", SharedSeedBilling),
            ("bff.poly", SharedSeedBff));

        const string program = HarnessUsings + "using Microsoft.Extensions.DependencyInjection;\nusing Microsoft.Extensions.Logging;\nusing Poly.Generated.Host;\n" + HarnessCommon + """
            internal static class Program {
                private static async Task Main(string[] args) {
                    _ = args;
                    var directory = Path.Combine(Path.GetTempPath(), "polyws_shared_restart_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try {
                        var connectionString = "Data Source=" + Path.Combine(directory, "shared.sqlite");
                        Environment.SetEnvironmentVariable("ConnectionStrings__Authoring", connectionString);
                        Environment.SetEnvironmentVariable("ConnectionStrings__Billing", connectionString);

                        async Task RunHostAsync() {
                            var baseUrl = "http://127.0.0.1:" + HarnessSupport.FreePort();
                            var app = CompositionHost.Build(
                                ["--urls", baseUrl],
                                services => services.AddLogging(logging => logging.ClearProviders()));
                            try {
                                await app.StartAsync();
                                using var client = new HttpClient {
                                    BaseAddress = new Uri(baseUrl),
                                    Timeout = TimeSpan.FromSeconds(10),
                                };
                                using (var tenant = await client.GetAsync("/api/tenants/t1")) {
                                    var body = await tenant.Content.ReadAsStringAsync();
                                    HarnessSupport.Check(tenant.StatusCode == HttpStatusCode.OK,
                                        $"GET seeded tenant returned {(int)tenant.StatusCode}: {body}");
                                    using var json = JsonDocument.Parse(body);
                                    HarnessSupport.Check(HarnessSupport.JsonString(json.RootElement, "alias") == "t1", body);
                                }
                                using (var invoice = await client.GetAsync("/api/invoices/i1")) {
                                    var body = await invoice.Content.ReadAsStringAsync();
                                    HarnessSupport.Check(invoice.StatusCode == HttpStatusCode.NotFound,
                                        $"GET missing invoice returned {(int)invoice.StatusCode}: {body}");
                                }
                                await app.StopAsync();
                            }
                            finally {
                                await app.DisposeAsync();
                            }
                        }

                        await RunHostAsync();
                        await RunHostAsync();
                        Console.WriteLine("ok");
                    }
                    finally {
                        try { Directory.Delete(directory, recursive: true); }
                        catch (IOException) { }
                    }
                }
            }
            """;
        await RunHarnessAsync(directory, hostDll, program);
    }

}
