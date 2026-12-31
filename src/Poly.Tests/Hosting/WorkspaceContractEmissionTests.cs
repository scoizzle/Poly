using System.Text.Json;
using System.Text.RegularExpressions;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Hosting;

/// <summary>
/// Workspace HTTP contract emission: a directory workspace with at least one <c>uses http</c> domain
/// writes the operation manifest, OpenAPI document and C# API client at the output root and tracks
/// them in <c>poly-workspace.manifest</c>.
/// </summary>
public sealed class WorkspaceContractEmissionTests {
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
          lines: many Line
          Counter: Number default(0)
          Record: public action (charge: UsageCharge) { assign Counter to charge.Quantity }
          AddLine: public action (q: Number) -> Line { create in lines { Qty: q } }
        }

        Line: public entity key(Id) {
          Id: Text unique prefixed("line_")
          Qty: Number
          order: Order
        }
        """;

    private static readonly string[] ContractPaths = [
        HttpContractEmitter.OperationsPath,
        HttpContractEmitter.OpenApiPath,
        HttpContractEmitter.ProjectPath,
        HttpContractEmitter.ContractsPath,
        HttpContractEmitter.ClientPath,
    ];

    private static (int Exit, string Out, string Err) Build(string dir, string outDir) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(["build", dir, "--out", outDir], TextReader.Null, false, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static void Write(string dir, string name, string text) {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name), text);
    }

    private static HashSet<string> ManifestFiles(string outDir) {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, WorkspaceOutput.ManifestFileName)));
        return manifest.RootElement.GetProperty("files").EnumerateArray()
            .Select(item => item.GetString()!)
            .ToHashSet(StringComparer.Ordinal);
    }

    [Test]
    public async Task DirectoryWorkspace_WithHttpDomain_WritesContractsClientAndSolutionEntry() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", Billing);
        Write(dir, "orders.poly", Orders);
        var outDir = Path.Combine(dir, "out");

        var build = Build(dir, outDir);
        await Assert.That(build.Exit).IsEqualTo(0).Because(build.Out + build.Err);

        foreach (var path in ContractPaths)
            await Assert.That(File.Exists(Path.Combine(outDir, path))).IsTrue().Because(path);
        await Assert.That(File.ReadAllText(Path.Combine(outDir, HttpContractEmitter.ProjectPath)))
            .Contains("<TargetFramework>net11.0</TargetFramework>");

        var solution = File.ReadAllText(Path.Combine(outDir, "PolyWorkspace.slnx"));
        await Assert.That(solution).Contains("<Project Path=\"ApiClient/ApiClient.csproj\" />");

        var manifest = ManifestFiles(outDir);
        foreach (var path in ContractPaths)
            await Assert.That(manifest.Contains(path)).IsTrue().Because(path);

        using var operations = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, HttpContractEmitter.OperationsPath)));
        await Assert.That(operations.RootElement.GetProperty("version").GetInt32()).IsEqualTo(1);
        await Assert.That(operations.RootElement.GetProperty("namespace").GetString()).IsEqualTo("Poly.Generated.Client");
        using var openApi = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, HttpContractEmitter.OpenApiPath)));
        await Assert.That(openApi.RootElement.GetProperty("openapi").GetString()).IsEqualTo("3.1.0");

        var contracts = File.ReadAllText(Path.Combine(outDir, HttpContractEmitter.ContractsPath));
        var client = File.ReadAllText(Path.Combine(outDir, HttpContractEmitter.ClientPath));
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("WorkspaceApiClient", [
            ("ApiContracts.g.cs", contracts),
            ("ApiClient.g.cs", client),
        ]);
        await Assert.That(string.Join("\n", diagnostics.Select(diagnostic => diagnostic.ToString()))).IsEqualTo("");
    }

    [Test]
    public async Task Rebuild_IsByteIdentical_AndRemovingHttpRemovesContractFiles() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", Billing);
        Write(dir, "orders.poly", Orders);
        var outDir = Path.Combine(dir, "out");

        await Assert.That(Build(dir, outDir).Exit).IsEqualTo(0);
        var first = ContractPaths.ToDictionary(path => path, path => File.ReadAllBytes(Path.Combine(outDir, path)));
        var firstSolution = File.ReadAllText(Path.Combine(outDir, "PolyWorkspace.slnx"));

        await Assert.That(Build(dir, outDir).Exit).IsEqualTo(0);
        foreach (var path in ContractPaths)
            await Assert.That(File.ReadAllBytes(Path.Combine(outDir, path))).IsEquivalentTo(first[path]).Because(path);
        await Assert.That(File.ReadAllText(Path.Combine(outDir, "PolyWorkspace.slnx"))).IsEqualTo(firstSolution);

        Write(dir, "orders.poly", Orders.Replace("uses http\n", "", StringComparison.Ordinal));
        await Assert.That(Build(dir, outDir).Exit).IsEqualTo(0);
        foreach (var path in ContractPaths)
            await Assert.That(File.Exists(Path.Combine(outDir, path))).IsFalse().Because(path);
        var solution = File.ReadAllText(Path.Combine(outDir, "PolyWorkspace.slnx"));
        await Assert.That(solution).DoesNotContain("ApiClient/ApiClient.csproj");
        var manifest = ManifestFiles(outDir);
        foreach (var path in ContractPaths)
            await Assert.That(manifest.Contains(path)).IsFalse().Because(path);
    }

    [Test]
    public async Task DirectoryWorkspace_WithoutHttpDomain_WritesNoContractsAndLeavesSolutionUnchanged() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", Billing);
        Write(dir, "orders.poly", Orders.Replace("uses http\n", "", StringComparison.Ordinal));
        var outDir = Path.Combine(dir, "out");

        var build = Build(dir, outDir);
        await Assert.That(build.Exit).IsEqualTo(0).Because(build.Out + build.Err);

        foreach (var path in ContractPaths)
            await Assert.That(File.Exists(Path.Combine(outDir, path))).IsFalse().Because(path);
        await Assert.That(File.ReadAllText(Path.Combine(outDir, "PolyWorkspace.slnx"))).IsEqualTo(
            "<Solution>\n"
            + "  <Project Path=\"Poly.Runtime/Poly.Runtime.csproj\" />\n"
            + "  <Project Path=\"Contracts/Contracts.csproj\" />\n"
            + "  <Project Path=\"Host/Host.csproj\" />\n"
            + "  <Project Path=\"Billing/Billing.csproj\" />\n"
            + "  <Project Path=\"Orders/Orders.csproj\" />\n"
            + "</Solution>\n");
        var manifest = ManifestFiles(outDir);
        foreach (var path in ContractPaths)
            await Assert.That(manifest.Contains(path)).IsFalse().Because(path);
    }

    [Test]
    public async Task Manifest_OperationsMatchGeneratedRoutes_AndIncludeImportedTypes() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", Billing);
        Write(dir, "orders.poly", Orders);
        var outDir = Path.Combine(dir, "out");

        var build = Build(dir, outDir);
        await Assert.That(build.Exit).IsEqualTo(0).Because(build.Out + build.Err);

        var program = File.ReadAllText(Path.Combine(outDir, "Orders", "Program.cs"));
        var routes = Regex.Matches(program, "app\\.Map(Get|Post)\\(\"([^\"]+)\"")
            .Select(match => $"{match.Groups[1].Value.ToUpperInvariant()} {match.Groups[2].Value}")
            .ToHashSet(StringComparer.Ordinal);

        using var operations = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, HttpContractEmitter.OperationsPath)));
        var root = operations.RootElement;
        var manifestRoutes = root.GetProperty("operations").EnumerateArray()
            .Select(operation => $"{operation.GetProperty("method").GetString()} {operation.GetProperty("path").GetString()}")
            .ToHashSet(StringComparer.Ordinal);
        await Assert.That(manifestRoutes).IsEquivalentTo(routes);

        var typeNames = root.GetProperty("types").EnumerateArray()
            .Select(type => type.GetProperty("name").GetString()!)
            .ToHashSet(StringComparer.Ordinal);
        await Assert.That(typeNames.Contains("Meter")).IsTrue();
        await Assert.That(typeNames.Contains("UsageCharge")).IsTrue();

        var detail = root.GetProperty("operations").EnumerateArray()
            .Single(operation => operation.GetProperty("operationId").GetString() == "OrdersGetOrderAsync");
        await Assert.That(detail.GetProperty("notFoundNull").GetString()).IsEqualTo("orders.order_not_found");
    }

    [Test]
    public async Task Manifest_EveryOperationHasClientMethod_MatchingGeneratedRoutes() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", Billing);
        Write(dir, "orders.poly", Orders);
        var outDir = Path.Combine(dir, "out");

        var build = Build(dir, outDir);
        await Assert.That(build.Exit).IsEqualTo(0).Because(build.Out + build.Err);

        var program = File.ReadAllText(Path.Combine(outDir, "Orders", "Program.cs"));
        var routes = Regex.Matches(program, "app\\.Map(Get|Post)\\(\"([^\"]+)\"")
            .Select(match => $"{match.Groups[1].Value.ToUpperInvariant()} {match.Groups[2].Value}")
            .ToHashSet(StringComparer.Ordinal);

        using var operations = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, HttpContractEmitter.OperationsPath)));
        var manifestOperations = operations.RootElement.GetProperty("operations").EnumerateArray()
            .Select(operation => (
                Id: operation.GetProperty("operationId").GetString()!,
                Route: $"{operation.GetProperty("method").GetString()} {operation.GetProperty("path").GetString()}"))
            .ToList();
        var client = File.ReadAllText(Path.Combine(outDir, HttpContractEmitter.ClientPath));
        var clientMethods = Regex.Matches(client, @"public async \S+ (\w+)\(")
            .Select(match => match.Groups[1].Value)
            .ToList();

        await Assert.That(clientMethods.Count).IsEqualTo(manifestOperations.Count);
        await Assert.That(clientMethods.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(clientMethods.Count);
        foreach (var operation in manifestOperations) {
            await Assert.That(clientMethods.Contains(operation.Id)).IsTrue().Because(operation.Id);
            await Assert.That(routes.Contains(operation.Route)).IsTrue().Because(operation.Route);
        }
    }

    [Test]
    public async Task DirectoryWorkspace_TwoHttpDomains_DisambiguatesCollidingNames() {
        const string alpha = "domain Alpha\nuses sqlite\nuses http\n\nWidget: public entity key(Id) {\n  Id: Text\n  Name: Text\n}\n";
        const string beta = "domain Beta\nuses sqlite\nuses http\n\nWidget: public entity key(Id) {\n  Id: Text\n  Name: Text\n}\n";
        var dir = HostingTestSupport.TempDir();
        Write(dir, "alpha.poly", alpha);
        Write(dir, "beta.poly", beta);
        var outDir = Path.Combine(dir, "out");

        var build = Build(dir, outDir);
        await Assert.That(build.Exit).IsEqualTo(0).Because(build.Out + build.Err);

        using var operations = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, HttpContractEmitter.OperationsPath)));
        var root = operations.RootElement;
        var typeNames = root.GetProperty("types").EnumerateArray()
            .Select(type => type.GetProperty("name").GetString()!)
            .ToHashSet(StringComparer.Ordinal);
        await Assert.That(typeNames.Contains("AlphaWidget")).IsTrue();
        await Assert.That(typeNames.Contains("BetaWidget")).IsTrue();
        var operationIds = root.GetProperty("operations").EnumerateArray()
            .Select(operation => operation.GetProperty("operationId").GetString()!)
            .ToList();
        await Assert.That(operationIds.Count).IsEqualTo(operationIds.Distinct(StringComparer.Ordinal).Count());
        await Assert.That(operationIds).Contains("AlphaGetWidgetAsync");
        await Assert.That(operationIds).Contains("BetaGetWidgetAsync");
        var operationDomains = root.GetProperty("operations").EnumerateArray()
            .Select(operation => operation.GetProperty("domain").GetString()!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        await Assert.That(operationDomains).IsEquivalentTo(["Alpha", "Beta"]);

        // Two hosts mount the same route, so one combined OpenAPI document would repeat keys.
        await Assert.That(File.Exists(Path.Combine(outDir, HttpContractEmitter.OpenApiPath))).IsFalse();
        foreach (var domain in new[] { "Alpha", "Beta" }) {
            var openApiPath = Path.Combine(outDir, HttpContractEmitter.OpenApiPathFor(domain));
            await Assert.That(File.Exists(openApiPath)).IsTrue();
            using var openApi = JsonDocument.Parse(File.ReadAllText(openApiPath));
            var paths = openApi.RootElement.GetProperty("paths");
            foreach (var path in paths.EnumerateObject()) {
                foreach (var method in path.Value.EnumerateObject()) {
                    if (method.Name is not ("get" or "put" or "post" or "delete" or "patch" or "head" or "options"))
                        continue;
                    await Assert.That(method.Value.GetProperty("x-poly-domain").GetString()).IsEqualTo(domain);
                }
            }
        }

        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("TwoDomainApiClient", [
            ("ApiContracts.g.cs", File.ReadAllText(Path.Combine(outDir, HttpContractEmitter.ContractsPath))),
            ("ApiClient.g.cs", File.ReadAllText(Path.Combine(outDir, HttpContractEmitter.ClientPath))),
        ]);
        await Assert.That(string.Join("\n", diagnostics.Select(diagnostic => diagnostic.ToString()))).IsEqualTo("");
    }

    [Test]
    public async Task OperationIds_AreStableWhenCollidingDomainAndActionAreAdded() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", Billing);
        Write(dir, "orders.poly", Orders);
        var outDir = Path.Combine(dir, "out");

        await Assert.That(Build(dir, outDir).Exit).IsEqualTo(0);

        Dictionary<string, string> OperationIds(string output) {
            using var operations = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(output, HttpContractEmitter.OperationsPath)));
            return operations.RootElement.GetProperty("operations").EnumerateArray()
                .ToDictionary(
                    operation => $"{operation.GetProperty("domain").GetString()} " +
                        $"{operation.GetProperty("method").GetString()} " +
                        operation.GetProperty("path").GetString(),
                    operation => operation.GetProperty("operationId").GetString()!,
                    StringComparer.Ordinal);
        }

        HashSet<string> ClientMethods(string output) =>
            Regex.Matches(File.ReadAllText(Path.Combine(output, HttpContractEmitter.ClientPath)),
                    @"public async \S+ (\w+)\(")
                .Select(match => match.Groups[1].Value)
                .ToHashSet(StringComparer.Ordinal);

        var baselineIds = OperationIds(outDir);
        var baselineMethods = ClientMethods(outDir);
        await Assert.That(baselineIds.Values).Contains("OrdersOrderRecordAsync");
        await Assert.That(baselineMethods).Contains("OrdersOrderRecordAsync");

        const string warehouse = "domain Warehouse\nuses sqlite\nuses http\n\n" +
            "Parcel: public entity key(Id) {\n  Id: Text\n  Label: Text\n  Record: public action { assign Label to \"recorded\" }\n}\n";
        Write(dir, "warehouse.poly", warehouse);
        await Assert.That(Build(dir, outDir).Exit).IsEqualTo(0);
        var withDomain = OperationIds(outDir);
        var withDomainMethods = ClientMethods(outDir);
        foreach (var (key, id) in baselineIds)
            await Assert.That(withDomain[key]).IsEqualTo(id).Because(key);
        foreach (var method in baselineMethods)
            await Assert.That(withDomainMethods.Contains(method)).IsTrue().Because(method);
        await Assert.That(withDomain.Values).Contains("WarehouseParcelRecordAsync");

        var ordersWithCollidingAction = Orders.Replace(
            "  AddLine: public action (q: Number) -> Line { create in lines { Qty: q } }\n}",
            "  AddLine: public action (q: Number) -> Line { create in lines { Qty: q } }\n}\n\n" +
            "Refund: public entity key(Id) {\n  Id: Text\n  Label: Text\n  Record: public action { assign Label to \"recorded\" }\n}\n",
            StringComparison.Ordinal);
        await Assert.That(ordersWithCollidingAction).Contains("Refund: public entity");
        Write(dir, "orders.poly", ordersWithCollidingAction);
        await Assert.That(Build(dir, outDir).Exit).IsEqualTo(0);
        var withAction = OperationIds(outDir);
        var withActionMethods = ClientMethods(outDir);
        foreach (var (key, id) in baselineIds)
            await Assert.That(withAction[key]).IsEqualTo(id).Because(key);
        foreach (var method in baselineMethods)
            await Assert.That(withActionMethods.Contains(method)).IsTrue().Because(method);
        await Assert.That(withAction.Values).Contains("OrdersOrderRecordAsync");
        await Assert.That(withAction.Values).Contains("OrdersRefundRecordAsync");
    }

    [Test]
    public async Task DirectoryWorkspace_SymlinkedOutputSubdirectory_IsRefusedWithoutWritingOutside() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", Billing);
        Write(dir, "orders.poly", Orders);
        var outDir = Path.Combine(dir, "out");
        var outside = Path.Combine(dir, "outside");
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(outDir, "Host"), outside);

        var build = Build(dir, outDir);

        await Assert.That(build.Exit).IsEqualTo(1);
        await Assert.That(build.Out + build.Err).Contains("is a link");
        await Assert.That(Directory.EnumerateFileSystemEntries(outside).Any()).IsFalse();
    }

    [Test]
    public async Task DirectoryWorkspace_SymlinkedOutputRoot_IsRefusedWithoutWritingOutside() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", Billing);
        Write(dir, "orders.poly", Orders);
        var outDir = Path.Combine(dir, "out");
        var outside = Path.Combine(dir, "outside");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(outDir, outside);

        var build = Build(dir, outDir);

        await Assert.That(build.Exit).IsEqualTo(1);
        await Assert.That(build.Out + build.Err).Contains("is a link");
        await Assert.That(Directory.EnumerateFileSystemEntries(outside).Any()).IsFalse();
    }

    [Test]
    public async Task DirectoryWorkspace_SymlinkedOutputRootWithTrailingSlash_IsRefusedWithoutWritingOutside() {
        var dir = HostingTestSupport.TempDir();
        Write(dir, "billing.poly", Billing);
        Write(dir, "orders.poly", Orders);
        var outDir = Path.Combine(dir, "out");
        var outside = Path.Combine(dir, "outside");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(outDir, outside);

        var build = Build(dir, outDir + Path.DirectorySeparatorChar);

        await Assert.That(build.Exit).IsEqualTo(1);
        await Assert.That(build.Out + build.Err).Contains("is a link");
        await Assert.That(Directory.EnumerateFileSystemEntries(outside).Any()).IsFalse();
    }
}