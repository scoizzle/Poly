using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// End-to-end tracing checks over real processes: the short-lived CLI flushes the trace file
/// including its summary line, and <c>poly mcp</c> emits an independent root span per tool with
/// compile/simulation children beneath it while the server is still running.
/// </summary>
public class PolyTracingProcessTests {
    private static async Task<(int Exit, string Out, string Err, List<JsonObject> Rows)> RunTraced(
        string trace, string[] args, CancellationToken cancellationToken) {
        var run = await PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, args) {
            Env = PolyProcess.Children.Env(new Dictionary<string, string?> { ["POLY_TRACE_FILE"] = trace }),
        }, cancellationToken);
        var rows = File.Exists(trace)
            ? File.ReadLines(trace).Select(line => JsonNode.Parse(line)!.AsObject()).ToList()
            : [];
        return (run.ExitCode, run.Stdout, run.Stderr, rows);
    }

    [Test]
    [Timeout(120_000)]
    public async Task CliProcess_EnvironmentTraceFile_FlushesSummaryAndNeverWritesStdout(CancellationToken cancellationToken) {
        var dir = HostingTestSupport.TempDir();
        var poly = Path.Combine(dir, "simple.poly");
        await File.WriteAllTextAsync(poly, "domain Simple\nThing: entity {\n  Name: Text\n}\n");
        var trace = Path.Combine(dir, "cli.jsonl");

        var (exit, stdout, stderr, rows) = await RunTraced(trace, ["check", poly], cancellationToken);

        await Assert.That(exit).IsEqualTo(0).Because(stderr);
        await Assert.That(stderr).IsEmpty();
        await Assert.That(stdout).DoesNotContain("traceId");
        await Assert.That(stdout).DoesNotContain("compile.document");
        await Assert.That(rows.Last()["type"]?.GetValue<string>()).IsEqualTo("summary");
        var spans = rows.Where(row => row["type"]?.GetValue<string>() != "summary").ToList();
        var root = spans.FirstOrDefault(span => span["name"]?.GetValue<string>() == "cli.check");
        await Assert.That(root).IsNotNull();
        await Assert.That(root!["parent"]).IsNull();
        await Assert.That(rows.Last()["spanCount"]?.GetValue<long>()).IsEqualTo(spans.Count);
    }

    [Test]
    [Timeout(180_000)]
    public async Task Mcp_TraceFile_EmitsIndependentRootToolSpansWithStageChildren(CancellationToken cancellationToken) {
        var dir = HostingTestSupport.TempDir();
        var trace = Path.Combine(dir, "mcp.jsonl");
        using var host = await PolyProcess.McpAsync(TimeSpan.FromSeconds(30), cancellationToken, options: ["--trace", "--trace-file", trace]);
        await host.InitializeAsync();

        var workspaceAnswer = await host.ToolAsync("poly_workspace", new JsonObject { ["name"] = "Traced" });
        var workspace = workspaceAnswer["state"]!["workspace"]!.GetValue<string>();
        var define = await host.ToolAsync("poly_define", new JsonObject {
            ["workspace"] = workspace,
            ["poly"] = "domain Traced\nThing: entity {\n  Name: Text\n}\n",
        });
        await Assert.That(define["ok"]?.GetValue<bool>()).IsTrue().Because(define.ToJsonString());
        var simulate = await host.ToolAsync("poly_simulate", new JsonObject {
            ["workspace"] = workspace,
            ["steps"] = new JsonArray(JsonNode.Parse("""{"op":"create","entity":"Thing","properties":{"Name":"a"}}""")!),
        });
        await Assert.That(simulate["ok"]?.GetValue<bool>()).IsTrue().Because(simulate.ToJsonString());
        var guide = await host.ToolAsync("poly_guide", new JsonObject { ["bogus"] = 1 });
        await Assert.That(guide["errorCode"]?.GetValue<string>()).IsEqualTo("UNKNOWN_ARGUMENT");

        List<JsonObject> rows = [];
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline) {
            if (File.Exists(trace)) {
                try {
                    rows = File.ReadLines(trace).Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
                }
                catch (IOException) {
                    rows = [];
                }
            }
            if (rows.Any(row => row["name"]?.GetValue<string>() == "mcp.poly_guide")
                && rows.Any(row => row["type"]?.GetValue<string>() == "summary"
                    && row["rootName"]?.GetValue<string>() == "mcp.poly_guide"))
                break;
            await Task.Delay(50, cancellationToken);
        }

        static JsonObject? Named(IReadOnlyList<JsonObject> rows, string name) =>
            rows.FirstOrDefault(row => row["name"]?.GetValue<string>() == name);
        static string? Tag(JsonObject span, string key) => span["tags"]?[key]?.GetValue<string>();

        var workspaceSpan = Named(rows, "mcp.poly_workspace");
        var defineSpan = Named(rows, "mcp.poly_define");
        var simulateSpan = Named(rows, "mcp.poly_simulate");
        var guideSpan = Named(rows, "mcp.poly_guide");
        await Assert.That(workspaceSpan).IsNotNull();
        await Assert.That(defineSpan).IsNotNull();
        await Assert.That(simulateSpan).IsNotNull();
        await Assert.That(guideSpan).IsNotNull();

        foreach (var span in new[] { workspaceSpan!, defineSpan!, simulateSpan!, guideSpan! })
            await Assert.That(span["parent"]).IsNull();
        await Assert.That(Tag(workspaceSpan!, "tool.name")).IsEqualTo("poly_workspace");
        await Assert.That(workspaceSpan!["tags"]?["ok"]?.GetValue<bool>()).IsTrue();
        await Assert.That(Tag(defineSpan!, "workspace")).IsEqualTo(workspace);
        await Assert.That(guideSpan!["status"]?.GetValue<string>()).IsEqualTo("error");
        await Assert.That(Tag(guideSpan!, "error_code")).IsEqualTo("UNKNOWN_ARGUMENT");

        var defineId = defineSpan!["spanId"]!.GetValue<string>();
        var documentSpans = rows.Where(row => row["name"]?.GetValue<string>() == "compile.document").ToList();
        await Assert.That(documentSpans.Count).IsGreaterThan(0);
        await Assert.That(documentSpans.All(span => span["parent"]?.GetValue<string>() == defineId)).IsTrue();
        var analysisSpan = rows.FirstOrDefault(row => row["name"]?.GetValue<string>() == "compile.analysis"
            && row["parent"]?.GetValue<string>() == documentSpans[0]["spanId"]?.GetValue<string>());
        if (analysisSpan is not null) {
            var pass = rows.FirstOrDefault(row => row["name"]?.GetValue<string>() == "compile.analysis.pass"
                && row["parent"]?.GetValue<string>() == analysisSpan["spanId"]?.GetValue<string>());
            await Assert.That(pass).IsNotNull();
        }

        var simulateId = simulateSpan!["spanId"]!.GetValue<string>();
        var scenario = rows.FirstOrDefault(row => row["name"]?.GetValue<string>() == "simulate"
            && row["parent"]?.GetValue<string>() == simulateId);
        await Assert.That(scenario).IsNotNull();
        await Assert.That(scenario!["tags"]?["steps"]?.GetValue<int>()).IsEqualTo(1);

        // The tool root's summary is already in the file while the MCP process is still running.
        var guideSummary = rows.FirstOrDefault(row => row["type"]?.GetValue<string>() == "summary"
            && row["rootName"]?.GetValue<string>() == "mcp.poly_guide");
        await Assert.That(guideSummary).IsNotNull();
        await Assert.That(guideSummary!["traceId"]?.GetValue<string>()).IsEqualTo(guideSpan!["traceId"]?.GetValue<string>());
        await Assert.That(guideSummary["slowest"]!.AsArray().All(item => item!["tags"] is JsonObject)).IsTrue();
        await Assert.That(guideSummary["byName"]!.AsArray().Any(item =>
            item!["name"]?.GetValue<string>() == "mcp.poly_guide"
            && item["count"]?.GetValue<long>() == 1)).IsTrue();
    }

    [Test]
    [Timeout(180_000)]
    public async Task Mcp_WorkspaceCompileAndSimulate_WriteWorkspaceAndSimulateSpansAndPerRootSummaries(CancellationToken cancellationToken) {
        var dir = HostingTestSupport.TempDir();
        var workspaceDir = Path.Combine(dir, "ws");
        Directory.CreateDirectory(workspaceDir);
        await File.WriteAllTextAsync(
            Path.Combine(workspaceDir, "thing.poly"),
            "domain TracedWs\nThing: entity {\n  Name: Text\n}\n",
            cancellationToken);
        var trace = Path.Combine(dir, "mcp-workspace.jsonl");
        using var host = await PolyProcess.McpAsync(TimeSpan.FromSeconds(30), cancellationToken, options: ["--trace", "--trace-file", trace]);
        await host.InitializeAsync();

        var workspaceAnswer = await host.ToolAsync("poly_workspace", new JsonObject { ["path"] = workspaceDir });
        var workspace = workspaceAnswer["state"]!["workspace"]!.GetValue<string>();
        await Assert.That(workspaceAnswer["ok"]?.GetValue<bool>()).IsTrue().Because(workspaceAnswer.ToJsonString());
        var simulate = await host.ToolAsync("poly_simulate", new JsonObject {
            ["workspace"] = workspace,
            ["steps"] = new JsonArray(JsonNode.Parse("""{"op":"create","entity":"Thing","properties":{"Name":"a"}}""")!),
        });
        await Assert.That(simulate["ok"]?.GetValue<bool>()).IsTrue().Because(simulate.ToJsonString());

        List<JsonObject> rows = [];
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline) {
            try {
                rows = File.ReadLines(trace).Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
            }
            catch (IOException) {
                rows = [];
            }
            if (rows.Any(row => row["type"]?.GetValue<string>() == "summary"
                    && row["rootName"]?.GetValue<string>() == "mcp.poly_simulate"))
                break;
            await Task.Delay(50, cancellationToken);
        }

        var workspaceRoot = rows.FirstOrDefault(row => row["name"]?.GetValue<string>() == "mcp.poly_workspace"
            && row["parent"] is null);
        var simulateRoot = rows.FirstOrDefault(row => row["name"]?.GetValue<string>() == "mcp.poly_simulate"
            && row["parent"] is null);
        await Assert.That(workspaceRoot).IsNotNull();
        await Assert.That(simulateRoot).IsNotNull();

        var workspaceSpan = rows.FirstOrDefault(row => row["name"]?.GetValue<string>() == "compile.workspace"
            && row["parent"]?.GetValue<string>() == workspaceRoot!["spanId"]!.GetValue<string>());
        await Assert.That(workspaceSpan).IsNotNull();
        await Assert.That(workspaceSpan!["tags"]?["documents"]?.GetValue<int>()).IsEqualTo(1);
        await Assert.That(workspaceSpan["tags"]?["domains"]?.GetValue<int>()).IsEqualTo(1);
        await Assert.That(workspaceSpan["tags"]?["failed"]?.GetValue<bool>()).IsFalse();

        var simulateId = simulateRoot!["spanId"]!.GetValue<string>();
        var simulateSpan = rows.FirstOrDefault(row => row["name"]?.GetValue<string>() == "simulate"
            && row["parent"]?.GetValue<string>() == simulateId);
        await Assert.That(simulateSpan).IsNotNull();
        await Assert.That(simulateSpan!["tags"]?["steps"]?.GetValue<int>()).IsEqualTo(1);
        await Assert.That(simulateSpan["tags"]?["domains"]?.GetValue<int>()).IsEqualTo(1);
        await Assert.That(simulateSpan["tags"]?["step.results"]?.GetValue<int>() ?? -1).IsGreaterThanOrEqualTo(1);

        var summaries = rows.Where(row => row["type"]?.GetValue<string>() == "summary").ToList();
        var workspaceSummary = summaries.FirstOrDefault(row => row["rootName"]?.GetValue<string>() == "mcp.poly_workspace");
        var simulateSummary = summaries.FirstOrDefault(row => row["rootName"]?.GetValue<string>() == "mcp.poly_simulate");
        await Assert.That(workspaceSummary).IsNotNull();
        await Assert.That(simulateSummary).IsNotNull();
        await Assert.That(workspaceSummary!["traceId"]?.GetValue<string>()).IsEqualTo(workspaceRoot["traceId"]?.GetValue<string>());
        await Assert.That(simulateSummary!["traceId"]?.GetValue<string>()).IsEqualTo(simulateRoot["traceId"]?.GetValue<string>());
        await Assert.That(workspaceSummary["byName"]!.AsArray().Any(item =>
            item!["name"]?.GetValue<string>() == "compile.workspace"
            && item["count"]?.GetValue<long>() == 1)).IsTrue();
        await Assert.That(simulateSummary["byName"]!.AsArray().Any(item =>
            item!["name"]?.GetValue<string>() == "simulate"
            && item["count"]?.GetValue<long>() == 1)).IsTrue();
    }


    [Test]
    [Timeout(120_000)]
    public async Task TwoProcesses_SameTraceFile_SecondRefusesWithoutCorrupting(CancellationToken cancellationToken) {
        var dir = HostingTestSupport.TempDir();
        var poly = Path.Combine(dir, "simple.poly");
        await File.WriteAllTextAsync(poly, "domain Simple\nThing: entity {\n  Name: Text\n}\n", cancellationToken);
        var trace = Path.Combine(dir, "shared.jsonl");
        using var host = await PolyProcess.McpAsync(TimeSpan.FromSeconds(30), cancellationToken, options: ["--trace-file", trace]);
        await host.InitializeAsync();
        await host.ToolAsync("poly_guide", new JsonObject());

        var run = await PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, ["check", poly]) {
            Env = PolyProcess.Children.Env(new Dictionary<string, string?> { ["POLY_TRACE_FILE"] = trace }),
        }, cancellationToken);
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stderr);
        await Assert.That(run.Stderr).Contains("tracing could not open trace file");

        var lines = await File.ReadAllLinesAsync(trace, cancellationToken);
        await Assert.That(lines.Length).IsGreaterThan(0);
        foreach (var line in lines)
            await Assert.That(JsonNode.Parse(line)).IsNotNull();
    }

    [Test]
    [Timeout(120_000)]
    public async Task CliProcess_OtlpEnvironmentVariables_ExportSpansOverHttpProtobuf(CancellationToken cancellationToken) {
        var dir = HostingTestSupport.TempDir();
        var poly = Path.Combine(dir, "simple.poly");
        await File.WriteAllTextAsync(poly, "domain Simple\nThing: entity {\n  Name: Text\n}\n", cancellationToken);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var capture = Task.Run(async () => {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            var stream = client.GetStream();
            var buffer = new byte[8192];
            using var collected = new MemoryStream();
            while (true) {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                    break;
                collected.Write(buffer, 0, read);
                var text = Encoding.ASCII.GetString(collected.ToArray());
                if (text.Contains("\r\n\r\n", StringComparison.Ordinal)) {
                    var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
                    var headers = text[..headerEnd];
                    var length = headers.Split("\r\n")
                        .Where(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        .Select(line => int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture))
                        .FirstOrDefault();
                    if (collected.Length - headerEnd >= length)
                        break;
                }
            }
            var request = Encoding.ASCII.GetString(collected.ToArray());
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: application/x-protobuf\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), cancellationToken);
            await stream.FlushAsync(cancellationToken);
            return request;
        }, cancellationToken);

        var run = await PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, ["check", poly]) {
            Env = PolyProcess.Children.Env(new Dictionary<string, string?> {
                ["POLY_TRACE"] = "1",
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = $"http://127.0.0.1:{port}",
                ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
                ["OTEL_SERVICE_NAME"] = "poly-trace-test",
            }),
        }, cancellationToken);

        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stderr);
        await Assert.That(run.Stderr).IsEmpty();
        var request = await capture;
        await Assert.That(request).Contains("POST /v1/traces");
        await Assert.That(request).Contains("application/x-protobuf");
        await Assert.That(request).Contains("poly-trace-test");
    }
}
