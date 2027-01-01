using System.Text.Json;
using System.Text.RegularExpressions;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// End-to-end <c>poly build --verify-compile</c> of a directory workspace with a non-HTTP sibling domain and
/// an HTTP + SQLite domain using it: contract files, client project, solution entry and verified compilation.
/// </summary>
[ParallelLimiter<ChildProcessTestLimit>]
public class WorkspaceHttpContractIntegrationTests {
    private const string Billing = """
        domain Billing

        Meter: public enum { Documents, Writes }

        UsageCharge: public value {
          Meter: Meter
          Quantity: Number
        }

        Entitlement: public entity key(Id) {
          Id: Text
          Limit: Number default(0)
          View: public action (request: UsageCharge) { assign Limit to request.Quantity }
        }
        """;

    private const string Orders = """
        domain Orders
        uses sqlite
        uses http
        uses billing

        Order: public entity key(Id) {
          Id: Text
          Label: Text
          entitlement: Entitlement optional
          Counter: Number default(0)
          Record: public action (charge: UsageCharge) { assign Counter to charge.Quantity }
        }
        """;

    private static Task<ProcessResult> Poly(params string[] args) =>
        PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, args) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });

    [Test]
    public async Task Build_VerifyCompile_EmitsContractsClientAndVerifiesEveryProject() {
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "billing.poly"), Billing);
        await File.WriteAllTextAsync(Path.Combine(dir, "orders.poly"), Orders);
        var output = Path.Combine(dir, "out");

        var build = await Poly("build", dir, "--out", output, "--verify-compile");

        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);
        await Assert.That(build.Stdout).Contains("compile verification passed");
        await Assert.That(build.Stderr).DoesNotContain("compile verification failed");

        foreach (var path in new[] {
                     "ApiContract/operations.json",
                     "ApiContract/openapi.json",
                     "ApiClient/ApiClient.csproj",
                     "ApiClient/ApiContracts.g.cs",
                     "ApiClient/ApiClient.g.cs",
                 })
            await Assert.That(File.Exists(Path.Combine(output, path))).IsTrue().Because(path);

        var solution = await File.ReadAllTextAsync(Path.Combine(output, "PolyWorkspace.slnx"));
        await Assert.That(solution).Contains("ApiClient/ApiClient.csproj");

        var program = await File.ReadAllTextAsync(Path.Combine(output, "Orders", "Program.cs"));
        var routes = Regex.Matches(program, "app\\.Map(Get|Post)\\(\"([^\"]+)\"")
            .Select(match => $"{match.Groups[1].Value.ToUpperInvariant()} {match.Groups[2].Value}")
            .ToHashSet(StringComparer.Ordinal);
        using var operations = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(output, "ApiContract", "operations.json")));
        var manifestRoutes = operations.RootElement.GetProperty("operations").EnumerateArray()
            .Select(operation =>
                $"{operation.GetProperty("method").GetString()} {operation.GetProperty("path").GetString()}")
            .ToHashSet(StringComparer.Ordinal);
        await Assert.That(manifestRoutes).IsEquivalentTo(routes);
    }

    [Test]
    public async Task Build_VerifyCompile_NamedConstrainedEntityPropertyEmitsScalarClientType() {
        const string shop = """
            domain Shop
            uses sqlite
            uses http

            Sku: public Text length(2, 12) pattern("^[A-Z0-9-]+$")

            Item: public entity key(Id) {
              Id: Text
              Sku: Sku
              Alt: Sku optional
              Label: Text
            }
            """;
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "shop.poly"), shop);
        var output = Path.Combine(dir, "out");

        var build = await Poly("build", dir, "--out", output, "--verify-compile");

        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);
        await Assert.That(build.Stdout).Contains("compile verification passed");
        using var operations = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(output, "ApiContract", "operations.json")));
        var item = operations.RootElement.GetProperty("types").EnumerateArray()
            .Single(type => type.GetProperty("name").GetString() == "Item");
        var sku = item.GetProperty("properties").EnumerateArray()
            .Single(property => property.GetProperty("name").GetString() == "sku");
        await Assert.That(sku.GetProperty("type").GetString()).IsEqualTo("string");
        var alt = item.GetProperty("properties").EnumerateArray()
            .Single(property => property.GetProperty("name").GetString() == "alt");
        await Assert.That(alt.GetProperty("type").GetString()).IsEqualTo("string?");
        var contracts = await File.ReadAllTextAsync(Path.Combine(output, "ApiClient", "ApiContracts.g.cs"));
        await Assert.That(contracts).Contains("public string Sku { get; init; }");
        await Assert.That(contracts).Contains("public string? Alt { get; init; }");
        await Assert.That(contracts).DoesNotContain("public Sku Sku");
    }
}