using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Poly.Compilation;
using Poly.Mcp;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>Scripted stdio client against the one host, <c>poly mcp</c>. Started through
/// <see cref="PolyProcess.McpAsync"/>, so each host holds a gate slot and is killed as a tree on dispose.</summary>
public class PolyMcpTests {
    private static readonly string[] SevenTools = [
        "poly_check", "poly_define", "poly_export", "poly_guide", "poly_inspect", "poly_simulate", "poly_workspace",
    ];

    private static async Task<string[]> ToolNamesAsync(McpClient host) =>
        [.. (await host.ToolsListAsync()).Select(t => t["name"]!.GetValue<string>()).Order(StringComparer.Ordinal)];

    /// <summary>#758: <c>poly mcp</c> is the only host, so <c>Poly.Mcp</c> is a class library — no entry point,
    /// no forwarder program, no <c>OutputType</c>. The assembly itself stays (the tests and the tools need it).</summary>
    [Test]
    public async Task PolyMcp_HasNoEntryPoint_AndNoProgramFile() {
        var root = HostingTestSupport.RepoRoot();
        await Assert.That(typeof(PolyMcpHost).Assembly.EntryPoint).IsNull();
        await Assert.That(File.Exists(Path.Combine(root, "src", "Poly.Mcp", "Program.cs"))).IsFalse();
        await Assert.That(File.ReadAllText(Path.Combine(root, "src", "Poly.Mcp", "Poly.Mcp.csproj"))).DoesNotContain("<OutputType>");
    }

    /// <summary>#758: the one MCP client config in the repo launches the host directly. The <c>--</c> is what
    /// forwards <c>mcp</c> to poly instead of to <c>dotnet run</c>.</summary>
    [Test]
    public async Task OpencodeConfig_LaunchesPolyMcp() {
        var text = File.ReadAllText(Path.Combine(HostingTestSupport.RepoRoot(), "opencode.jsonc"));
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        var command = document.RootElement.GetProperty("mcp").GetProperty("poly-local").GetProperty("command")
            .EnumerateArray().Select(e => e.GetString()).ToArray();
        string[] expected = ["dotnet", "run", "--project", "./src/Poly/Poly.csproj", "--", "mcp"];
        await Assert.That(command.SequenceEqual(expected)).IsTrue();
    }

    /// <summary>#758: the restart script rebuilds and kills the poly host only. <c>poly</c> is a general CLI, so
    /// the host pattern keeps the <c>Poly/bin</c> anchor plus <c>$</c> and never matches a bare <c>poly mcp</c>.</summary>
    [Test]
    public async Task RestartScript_TargetsOnlyThePolyHost() {
        var script = File.ReadAllText(Path.Combine(HostingTestSupport.RepoRoot(), "scripts/restart-poly-mcp.sh"));
        await Assert.That(script).Contains("src/Poly/Poly.csproj");
        await Assert.That(script).Contains("Building poly (the only MCP host: poly mcp)");
        await Assert.That(script).DoesNotContain("Poly.Mcp");
        await Assert.That(script).DoesNotContain("polyc");
        await Assert.That(script).Contains("Poly/bin.* mcp$");

        var patterns = Regex.Matches(script, @"pkill -9 -f '([^']+)'")
            .Select(match => match.Groups[1].Value)
            .ToList();
        await Assert.That(patterns.Count).IsEqualTo(2);
        await Assert.That(patterns.Any(p => Regex.IsMatch("dotnet run --project ./src/Poly/Poly.csproj -- mcp", p))).IsTrue();
        await Assert.That(patterns.Any(p => Regex.IsMatch("/repo/src/Poly/bin/Debug/net11.0/Poly mcp", p))).IsTrue();
        await Assert.That(patterns.Any(p => Regex.IsMatch("dotnet run --project ./src/Poly/Poly.csproj -- check", p))).IsFalse();
        await Assert.That(patterns.Any(p => Regex.IsMatch("/repo/src/Poly/bin/Debug/net11.0/Poly check", p))).IsFalse();
        await Assert.That(patterns.Any(p => Regex.IsMatch("/Users/x/.dotnet/tools/poly mcp", p))).IsFalse();
    }

    /// <summary>The launch path opencode uses, <c>dotnet run --project … -- mcp</c>, serves the initialize result
    /// as the first stdout line: no MSBuild or host chatter on the stdio stream. A launch-path pin, green on master.</summary>
    [Test]
    public async Task PolyMcp_DotnetRunNoBuild_ServesInitializeCleanly() {
        var root = HostingTestSupport.RepoRoot();
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var spec = new ChildSpec("run", [
            "--no-build",
            "--project", Path.Combine(root, "src/Poly/Poly.csproj"),
            "-c", configuration,
            "--", "mcp",
        ]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var child = await PolyProcess.ManagedChild.StartAsync(spec, deadline.Token);
        using var rpc = new McpClient(child, TimeSpan.FromSeconds(120));

        await child.Process.StandardInput.WriteLineAsync("""
            {"jsonrpc":"2.0","id":99,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"poly-test","version":"1"}}}
            """.AsMemory(), deadline.Token);
        await child.Process.StandardInput.FlushAsync(deadline.Token);
        var first = await child.Process.StandardOutput.ReadLineAsync(deadline.Token);

        using var message = JsonDocument.Parse(first!);
        await Assert.That(message.RootElement.GetProperty("id").GetInt32()).IsEqualTo(99);
        await Assert.That(message.RootElement.GetProperty("result").GetProperty("instructions").GetString())
            .IsEqualTo(PolyMcpInstructions.Text);

        await child.Process.StandardInput.WriteLineAsync(
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""".AsMemory(), deadline.Token);
        await child.Process.StandardInput.FlushAsync(deadline.Token);
        await Assert.That((await ToolNamesAsync(rpc)).SequenceEqual(SevenTools)).IsTrue();
    }

    [Test]
    public async Task PolyDefine_FindingsUseTheCodesPolyCheckReports() {
        var text = HostingTestSupport.ManyErrors(3);
        var check = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)).Compile(text, "<input>");
        var expected = check.Diagnostics.Where(d => d.IsError).Select(d => d.Code).Distinct().Order(StringComparer.Ordinal).ToArray();
        await Assert.That(expected.Length).IsGreaterThan(0);

        using var host = await PolyProcess.McpAsync();
        await host.InitializeAsync();
        var workspace = (await host.ToolAsync("poly_workspace", new JsonObject { ["name"] = "Broken" }))["state"]!["workspace"]!.GetValue<string>();
        var define = await host.ToolAsync("poly_define", new JsonObject { ["workspace"] = workspace, ["poly"] = text, ["apply"] = false });
        var findings = define["findings"]!.AsArray();
        var codes = findings.Where(f => f!["severity"]!.GetValue<string>().Equals("Error", StringComparison.OrdinalIgnoreCase))
            .Select(f => f!["code"]!.GetValue<string>()).Distinct().Order(StringComparer.Ordinal).ToArray();
        await Assert.That(codes.SequenceEqual(expected)).IsTrue();

        var placed = check.Diagnostics.First(d => d.IsError && d.Placed);
        var withLine = findings.First(f => f!["line"] is not null)!;
        await Assert.That(withLine["line"]!.GetValue<int>()).IsEqualTo(placed.Line);
        await Assert.That(withLine["column"]!.GetValue<int>()).IsEqualTo(placed.Column);
    }

    [Test]
    public async Task PolyDefine_PreAnalysisFailuresKeepCheckCodes() {
        using var host = await PolyProcess.McpAsync();
        await host.InitializeAsync();
        var workspace = (await host.ToolAsync("poly_workspace", new JsonObject { ["name"] = "Broken" }))["state"]!["workspace"]!.GetValue<string>();

        await AssertMatchesCheck(host, workspace, "domain X\nA: entity { X: Text @\n");
        await AssertMatchesCheck(host, workspace, "domain X\nuses nope\n");
    }

    private static async Task AssertMatchesCheck(McpClient host, string workspace, string text) {
        var check = new PolyCompiler(ProductCatalog.Model, new SessionOptions(ProductCatalog.Model, ProductCatalog.ImplicitIds)).Compile(text, "<workspace>");
        var expected = check.Diagnostics.Single(d => d.IsError);
        var define = await host.ToolAsync("poly_define", new JsonObject { ["workspace"] = workspace, ["poly"] = text, ["apply"] = false });
        var finding = define["findings"]!.AsArray().Single(f =>
            string.Equals(f!["severity"]!.GetValue<string>(), "Error", StringComparison.OrdinalIgnoreCase))!;
        await Assert.That(finding["code"]?.GetValue<string>()).IsEqualTo(expected.Code);
        await Assert.That(finding["line"]!.GetValue<int>()).IsEqualTo(expected.Line);
        await Assert.That(finding["column"]!.GetValue<int>()).IsEqualTo(expected.Column);
        await Assert.That(finding["path"]!.GetValue<string>()).IsEqualTo(expected.Path);
    }

    /// <summary>
    /// The default no-<c>uses</c> domain records <c>[storage, persistence]</c>; markdown and HTML
    /// policy exports must print its condition through the bound product session, not Core.
    /// </summary>
    [Test]
    public async Task PolyExport_DefaultNoUsesDomainWithPolicy_MarkdownAndHtmlSucceed() {
        const string poly = """
            domain Clinic
            Patient: entity {
              Age: Number range(0, 150)
              Email: Text unique
              Adult: policy { Age >= 18 }
            }
            """;
        using var host = await PolyProcess.McpAsync();
        await host.InitializeAsync();
        var workspace = (await host.ToolAsync("poly_workspace", new JsonObject { ["name"] = "Clinic" }))
            ["state"]!["workspace"]!.GetValue<string>();
        var define = await host.ToolAsync("poly_define", new JsonObject {
            ["workspace"] = workspace,
            ["poly"] = poly,
        });
        await Assert.That(define["ok"]!.GetValue<bool>()).IsTrue().Because(define.ToJsonString());

        foreach (var format in new[] { "markdown", "html" }) {
            var export = await host.ToolAsync("poly_export", new JsonObject {
                ["workspace"] = workspace,
                ["format"] = format,
                ["inline"] = true,
            });
            await Assert.That(export["ok"]!.GetValue<bool>()).IsTrue().Because(export.ToJsonString());
            var content = export["data"]!["content"]?.GetValue<string>();
            await Assert.That(content).IsNotNull();
            var text = format == "html" ? System.Net.WebUtility.HtmlDecode(content!) : content!;
            await Assert.That(text).Contains("Age >= 18");
        }
    }

    [Test]
    public async Task PolyCheck_NumberComparison_ReturnsProven() {
        using var host = await PolyProcess.McpAsync();
        await host.InitializeAsync();
        var workspace = (await host.ToolAsync("poly_workspace", new JsonObject { ["name"] = "People" }))
            ["state"]!["workspace"]!.GetValue<string>();

        var check = await host.ToolAsync("poly_check", new JsonObject {
            ["workspace"] = workspace,
            ["expression"] = "Age >= 18",
            ["bindings"] = """{"Age":25}""",
        });

        await Assert.That(check["data"]!["verdict"]!.GetValue<string>()).IsEqualTo("proven");
    }

    /// <summary>
    /// G-10 (#527): 500 nested parentheses are the positioned parse error DSL0001 through the one MCP host, and the
    /// host keeps serving afterwards. New in G-10: G-09 pinned the same document through <c>poly check</c> only.
    /// </summary>
    [Test]
    public async Task PolyDefine_500NestedParentheses_IsDsl0001_AndTheHostStaysAlive() {
        var text = "domain Deep\n\nA: entity {\n  Flag: Boolean\n  Ok: policy { "
            + new string('(', 500) + "Flag" + new string(')', 500) + " }\n}\n";

        using var host = await PolyProcess.McpAsync();
        await host.InitializeAsync();
        var workspace = (await host.ToolAsync("poly_workspace", new JsonObject { ["name"] = "Deep" }))["state"]!["workspace"]!.GetValue<string>();
        var define = await host.ToolAsync("poly_define", new JsonObject { ["workspace"] = workspace, ["poly"] = text, ["apply"] = false });

        var finding = define["findings"]!.AsArray().Single(f =>
            string.Equals(f!["severity"]!.GetValue<string>(), "Error", StringComparison.OrdinalIgnoreCase))!;
        await Assert.That(finding["code"]!.GetValue<string>()).IsEqualTo("DSL0001");
        await Assert.That(finding["line"]!.GetValue<int>()).IsEqualTo(5);

        var alive = await host.ToolAsync("poly_workspace", new JsonObject { ["op"] = "list" });
        await Assert.That(alive["ok"]!.GetValue<bool>()).IsTrue();
    }

    /// <summary>
    /// G-25 (#835): one document nested one statement past the limit is refused the same way by every door: the
    /// compiler, <c>poly check</c> and the MCP define path each report one DSL0001 with the statement limit's
    /// message, on the 65th <c>if</c>.
    /// </summary>
    [Test]
    public async Task StatementNestingPastTheLimit_IsTheSameDsl0001AtEveryDoor() {
        var text = StatementShapes.Document("nestif", Poly.Extensions.Dsl.DslLimits.MaxStatementDepth + 1);
        var offset = StatementShapes.HeadOffset(text, Poly.Extensions.Dsl.DslLimits.MaxStatementDepth + 1);
        var (line, column) = StatementShapes.Position(text, offset);

        var compiled = new PolyCompiler(ProductCatalog.Model, new SessionOptions(ProductCatalog.Model, ProductCatalog.ImplicitIds)).Compile(text, "<workspace>");
        var expected = compiled.Diagnostics.Single(d => d.IsError);
        await Assert.That(expected.Code).IsEqualTo("DSL0001");
        await Assert.That(expected.Message).IsEqualTo(Poly.Extensions.Dsl.DslLimits.StatementDepthDetail);
        await Assert.That(expected.Line).IsEqualTo(line);
        await Assert.That(expected.Column).IsEqualTo(column);

        var check = await PolyProcess.CheckTextAsync(text);
        await Assert.That(check.IsAborted).IsFalse();
        await Assert.That(check.ExitCode).IsEqualTo(1);
        await Assert.That(check.Stdout).Contains($":{line}:{column}: error DSL0001: {Poly.Extensions.Dsl.DslLimits.StatementDepthDetail}");

        using var host = await PolyProcess.McpAsync();
        await host.InitializeAsync();
        var workspace = (await host.ToolAsync("poly_workspace", new JsonObject { ["name"] = "Deep" }))["state"]!["workspace"]!.GetValue<string>();
        await AssertMatchesCheck(host, workspace, text);
    }
}