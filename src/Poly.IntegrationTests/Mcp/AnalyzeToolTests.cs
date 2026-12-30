using System.Text.Json.Nodes;

using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Mcp;

/// <summary><c>poly_analyze</c> at the wire: there with a code root, the command's answer paged, and one refusal.</summary>
public class AnalyzeToolTests {
    private static readonly string[] _default = [
        "poly_check", "poly_define", "poly_export", "poly_inspect", "poly_simulate",
    ];

    private static Task<McpClient> StartAsync(params string[] options) => PolyProcess.McpAsync(TimeSpan.FromSeconds(60), options: options);

    private static async Task<string> ToolNamesAsync(McpClient host) =>
        string.Join(' ', (await host.ToolsListAsync()).Select(static tool => tool["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));

    [Test]
    public async Task WithACodeRoot_PagesHoldTheCommandsJson() {
        var directory = DemoPackage.Write();
        var command = await PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll,
            ["analyze", directory, "--schema", Path.Combine(directory, "schema.sql"), "--json"]));
        var expected = JsonNode.Parse(command.Stdout)!.AsObject();

        using var host = await StartAsync("--code-root", Path.GetDirectoryName(directory)!);
        await host.InitializeAsync();
        await Assert.That(await ToolNamesAsync(host)).IsEqualTo(
            string.Join(' ', _default.Concat(["poly_analyze", "poly_impact"]).Order(StringComparer.Ordinal)));

        var listed = new JsonArray();
        var diagnostics = new JsonArray();
        var entries = new JsonArray();
        string? cursor = null;
        do {
            var arguments = new JsonObject { ["path"] = "demo", ["schema"] = new JsonArray("demo/schema.sql"), ["limit"] = 3, ["cursor"] = cursor };
            var response = (await host.CallAsync("tools/call", new JsonObject { ["name"] = "poly_analyze", ["arguments"] = arguments }))["result"]!;
            var page = response["structuredContent"]!.DeepClone().AsObject();
            var text = response["content"]!.AsArray().Single()!["text"]!.GetValue<string>();
            await Assert.That(text).Contains("Coverage: partial");
            await Assert.That(text).DoesNotContain("Entries:");
            foreach (var finding in page["findings"]!.AsArray())
                listed.Add(finding!.DeepClone());
            foreach (var diagnostic in page["diagnostics"]!.AsArray())
                diagnostics.Add(diagnostic!.DeepClone());
            foreach (var entry in page["coverage"]!["entries"]!.AsArray())
                entries.Add(entry!.DeepClone());
            await Assert.That(page["diagnostics"]!.AsArray().Count).IsEqualTo(page["findings"]!.AsArray().Count);
            cursor = (string?)page["page"]!["nextCursor"];
            page.Remove("page");
            page["findings"] = expected["findings"]!.DeepClone();
            page["diagnostics"] = expected["diagnostics"]!.DeepClone();
            var expectedPage = expected.DeepClone().AsObject();
            expectedPage["coverage"]!["entries"] = page["coverage"]!["entries"]!.DeepClone();
            await Assert.That(page.ToJsonString()).IsEqualTo(expectedPage.ToJsonString());
        } while (cursor is not null);
        await Assert.That(listed.ToJsonString()).IsEqualTo(expected["findings"]!.ToJsonString());
        await Assert.That(diagnostics.ToJsonString()).IsEqualTo(expected["diagnostics"]!.ToJsonString());
        await Assert.That(entries.ToJsonString()).IsEqualTo(expected["coverage"]!["entries"]!.ToJsonString());

        (JsonObject Arguments, string Code)[] refusals = [
            (new() { ["path"] = "../" }, "PATH_REFUSED"),
            (new() { ["path"] = "none" }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["limit"] = "3" }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["filter"] = new JsonObject { ["kind"] = new JsonArray("nope") } }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["filter"] = new JsonObject { ["sideways"] = true } }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["filter"] = new JsonArray() }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["filter"] = new JsonObject { ["fact"] = new JsonArray() } }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["contracts"] = new JsonObject { ["table"] = "T" } }, "INVALID_ARGUMENT"),
            (new() { ["path"] = "demo", ["kind"] = new JsonArray("nope") }, "UNKNOWN_ARGUMENT"),
            (new() { ["path"] = "demo", ["root"] = "/" }, "UNKNOWN_ARGUMENT"),
        ];
        foreach (var (arguments, code) in refusals) {
            var row = arguments.ToJsonString();
            var refused = (await host.CallAsync("tools/call", new JsonObject { ["name"] = "poly_analyze", ["arguments"] = arguments }))["result"]!;
            await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo(code).Because(row);
            await Assert.That((bool?)refused["isError"]).IsTrue().Because(row);
            var next = refused["structuredContent"]!["next"]!.AsArray().Select(static call => (string)call!).ToList();
            await Assert.That(next).IsNotEmpty().Because(row);
            if (arguments["path"]?.GetValue<string>() is "../" or "none" or "demo"
                && !arguments.ContainsKey("kind") && arguments["limit"]?.GetValueKind() != System.Text.Json.JsonValueKind.String)
                await Assert.That(next.Any(static call => call.StartsWith("poly_analyze(", StringComparison.Ordinal))).IsTrue().Because(row);
        }
    }

    [Test]
    public async Task Project_IsRefusedByDefault_AndOptInResolvesItsEvaluationInsideTheRoot() {
        var root = await ProjectFixture.RestoredAsync();

        using (var plain = await StartAsync("--code-root", root)) {
            await plain.InitializeAsync();
            var refused = (await plain.CallAsync("tools/call", new JsonObject {
                ["name"] = "poly_analyze",
                ["arguments"] = new JsonObject { ["path"] = "App.csproj" },
            }))["result"]!;
            await Assert.That((bool?)refused["isError"]).IsTrue();
            await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo("PATH_REFUSED");
        }

        using var host = await StartAsync("--code-root", root, "--allow-project-eval");
        await host.InitializeAsync();
        var answer = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_analyze",
            ["arguments"] = new JsonObject { ["path"] = "App.csproj", ["language"] = "csharp" },
        }))["result"]!;
        await Assert.That((bool?)answer["isError"] ?? false).IsFalse().Because(answer.ToJsonString());
        var page = answer["structuredContent"]!;
        var entries = page["coverage"]!["entries"]!.AsArray();
        await Assert.That(entries.Any(static entry =>
            (string)entry!["construct"]! == "source-generator" && (string)entry["code"]! == "outside-root")).IsTrue().Because(page["coverage"]!.ToJsonString());
        await Assert.That(entries.All(static entry =>
            !((string)entry!["code"]!).StartsWith("CS", StringComparison.Ordinal))).IsTrue().Because(page["coverage"]!.ToJsonString());
        var finding = page["findings"]!.AsArray().Single()!;
        await Assert.That(((string)finding["source"]!, (string)finding["target"]!)).IsEqualTo(("long", "float"));
        await Assert.That((int)page["coverage"]!["totals"]!["documents"]!).IsEqualTo(1);
    }

    [Test]
    public async Task WithOptIn_PathTraversalAndCompileItemsOutsideTheRoot_AreRefused() {
        var root = await ProjectFixture.RestoredAsync();
        using var host = await StartAsync("--code-root", root, "--allow-project-eval");
        await host.InitializeAsync();

        foreach (var path in (string[])["../secret.cs", "Escape.csproj"]) {
            var refused = (await host.CallAsync("tools/call", new JsonObject {
                ["name"] = "poly_analyze",
                ["arguments"] = new JsonObject { ["path"] = path, ["language"] = "csharp" },
            }))["result"]!;
            await Assert.That((bool?)refused["isError"]).IsTrue().Because(path);
            await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo("PATH_REFUSED").Because(path);
        }
    }

    [Test]
    public async Task Directory_WithLimitOne_KeepsEveryPageBoundedAndOmitsTheLedgerText() {
        var root = HostingTestSupport.TempDir();
        var sourceDirectory = Path.Combine(root, "src");
        Directory.CreateDirectory(sourceDirectory);
        for (var i = 0; i < 8; i++) {
            await File.WriteAllTextAsync(Path.Combine(sourceDirectory, $"C{i}.cs"), $$"""
                namespace Demo;
                public class C{{i}} {
                    public MissingType M(long x) => null!;
                    public float F(long x) => x;
                }
                """);
        }
        var command = await PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, ["analyze", sourceDirectory, "--json"]));
        var expected = JsonNode.Parse(command.Stdout)!.AsObject();

        using var host = await StartAsync("--code-root", root);
        await host.InitializeAsync();
        var findings = new JsonArray();
        var entries = new JsonArray();
        string? cursor = null;
        var pages = 0;
        do {
            var arguments = new JsonObject { ["path"] = "src", ["limit"] = 1, ["cursor"] = cursor };
            var response = (await host.CallAsync("tools/call", new JsonObject { ["name"] = "poly_analyze", ["arguments"] = arguments }))["result"]!;
            var rawLength = response.ToJsonString().Length;
            await Assert.That(rawLength).IsLessThan(12_000).Because($"page {pages} was {rawLength} characters");
            var page = response["structuredContent"]!.AsObject();
            var text = response["content"]!.AsArray().Single()!["text"]!.GetValue<string>();
            await Assert.That(text).DoesNotContain("Entries:");
            await Assert.That(page["findings"]!.AsArray().Count).IsLessThanOrEqualTo(1);
            await Assert.That(page["coverage"]!["entries"]!.AsArray().Count).IsLessThanOrEqualTo(1);
            foreach (var finding in page["findings"]!.AsArray())
                findings.Add(finding!.DeepClone());
            foreach (var entry in page["coverage"]!["entries"]!.AsArray())
                entries.Add(entry!.DeepClone());
            cursor = (string?)page["page"]!["nextCursor"];
            pages++;
        } while (cursor is not null);
        await Assert.That(pages).IsGreaterThan(1);
        await Assert.That(findings.ToJsonString()).IsEqualTo(expected["findings"]!.ToJsonString());
        await Assert.That(entries.ToJsonString()).IsEqualTo(expected["coverage"]!["entries"]!.ToJsonString());
        await Assert.That(entries.Any(static entry => (string)entry!["kind"]! == "UnresolvedReferences")).IsTrue();
        await Assert.That(entries.Any(static entry => (string)entry!["kind"]! == "ConstructNotWalked")).IsFalse();
    }

    [Test]
    public async Task Directory_WithReferences_ResolvesProjectSymbolsInsideTheRoot() {
        var root = HostingTestSupport.TempDir();
        Directory.CreateDirectory(Path.Combine(root, "lib"));
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.Copy(typeof(Poly.Mcp.AnalyzeRequest).Assembly.Location, Path.Combine(root, "lib", "Poly.Mcp.dll"));
        await File.WriteAllTextAsync(Path.Combine(root, "src", "A.cs"), """
            public class C {
                public Poly.Mcp.AnalyzeRequest Ref = null!;
                public float F(long x) => x;
            }
            """);

        using var host = await StartAsync("--code-root", root);
        await host.InitializeAsync();
        var plain = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_analyze",
            ["arguments"] = new JsonObject { ["path"] = "src" },
        }))["result"]!["structuredContent"]!;
        await Assert.That(plain["coverage"]!["entries"]!.AsArray().Any(static entry =>
            (string)entry!["kind"]! == "UnresolvedReferences")).IsTrue();

        var resolved = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_analyze",
            ["arguments"] = new JsonObject { ["path"] = "src", ["references"] = new JsonArray("lib/Poly.Mcp.dll") },
        }))["result"]!;
        await Assert.That((bool?)resolved["isError"] ?? false).IsFalse().Because(resolved.ToJsonString());
        var page = resolved["structuredContent"]!;
        await Assert.That(page["coverage"]!["entries"]!.AsArray().Any(static entry =>
            (string)entry!["kind"]! == "UnresolvedReferences"
            || (string)entry["code"]! is "CS0234" or "CS0246" or "CS0103")).IsFalse().Because(page["coverage"]!.ToJsonString());
        await Assert.That(page["findings"]!.AsArray().Any(static finding =>
            (string)finding!["source"]! == "long" && (string)finding["target"]! == "float")).IsTrue();

        var refused = (await host.CallAsync("tools/call", new JsonObject {
            ["name"] = "poly_analyze",
            ["arguments"] = new JsonObject { ["path"] = "src", ["references"] = new JsonArray("../secret.dll") },
        }))["result"]!;
        await Assert.That((string?)refused["structuredContent"]!["errorCode"]).IsEqualTo("PATH_REFUSED");
    }

    [Test]
    public async Task Tools_PublishUnifiedCamelCaseArguments_IncludingLanguage() {
        using var host = await StartAsync("--code-root", HostingTestSupport.TempDir());
        await host.InitializeAsync();
        var tools = await host.ToolsListAsync();
        foreach (var tool in tools) {
            var properties = tool["inputSchema"]!["properties"]!.AsObject();
            foreach (var property in properties) {
                await Assert.That(System.Text.RegularExpressions.Regex.IsMatch(property.Key, "^[a-z][a-zA-Z0-9]*$")).IsTrue()
                    .Because($"{tool["name"]}:{property.Key}");
                await Assert.That(property.Key).IsNotEqualTo("lang").Because($"{tool["name"]} must use language");
            }
        }
        var analyzeProperties = tools.Single(tool => (string)tool["name"]! == "poly_analyze")["inputSchema"]!["properties"]!.AsObject();
        await Assert.That(analyzeProperties.ContainsKey("language")).IsTrue().Because("poly_analyze");
        await Assert.That(analyzeProperties.ContainsKey("framework")).IsTrue().Because("poly_analyze");
        await Assert.That(analyzeProperties.ContainsKey("filter")).IsTrue().Because("poly_analyze");
        await Assert.That(analyzeProperties.ContainsKey("contracts")).IsTrue().Because("poly_analyze");
        await Assert.That(analyzeProperties.ContainsKey("kind")).IsFalse();
        await Assert.That(analyzeProperties.ContainsKey("contract")).IsFalse();
        await Assert.That(analyzeProperties["filter"]!["properties"]!["fact"] is not null).IsTrue();
        await Assert.That(analyzeProperties["contracts"]!["properties"]!["contract"] is not null).IsTrue();
    }
}
