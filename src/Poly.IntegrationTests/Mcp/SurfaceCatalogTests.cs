using System.Text.Json;
using System.Text.Json.Nodes;

using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Mcp;

/// <summary>
/// Golden catalog: the published tool names, count, parameter names and tools/list token budget.
/// This is the one place an unintended tool-surface growth fails; descriptions and schemas must
/// stay concise enough for the published budget.
/// </summary>
public class SurfaceCatalogTests {
    private static readonly string[] _expectedTools = [
        "poly_analyze", "poly_check", "poly_define", "poly_export", "poly_impact", "poly_inspect", "poly_simulate",
    ];

    private static readonly Dictionary<string, string[]> _expectedParameters = new(StringComparer.Ordinal) {
        ["poly_define"] = ["apply", "edit", "name", "path", "poly", "workspace"],
        ["poly_check"] = ["bindings", "expression", "select", "workspace"],
        ["poly_inspect"] = ["detail", "select", "workspace"],
        ["poly_export"] = ["format", "inline", "out", "workspace"],
        ["poly_simulate"] = ["autoDeliver", "reset", "steps", "stopOnError", "workspace"],
        ["poly_analyze"] = ["contracts", "cursor", "filter", "framework", "language", "lengthSemantics", "limit", "path", "references", "schema", "summary"],
        ["poly_impact"] = ["framework", "includeTests", "path", "references", "sites", "symbol"],
    };

    [Test]
    public async Task ToolsList_MatchesGoldenCatalogAndTokenBudget() {
        var root = HostingTestSupport.TempDir();
        using var host = await PolyProcess.McpAsync(TimeSpan.FromSeconds(60), options: ["--code-root", root]);
        await host.InitializeAsync();
        var tools = await host.ToolsListAsync();

        var names = tools.Select(static tool => tool["name"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToList();
        await Assert.That(names).IsEquivalentTo(_expectedTools);
        await Assert.That(tools.Count).IsEqualTo(7);

        foreach (var tool in tools) {
            var name = tool["name"]!.GetValue<string>();
            var parameters = tool["inputSchema"]!["properties"]!.AsObject().Select(static pair => pair.Key)
                .Order(StringComparer.Ordinal).ToArray();
            await Assert.That(parameters).IsEquivalentTo(_expectedParameters[name]).Because(name);
            await Assert.That(tool["outputSchema"]).IsNotNull().Because(name);
            await Assert.That(tool["annotations"]).IsNotNull().Because(name);
            await Assert.That(tool["description"]!.GetValue<string>()).IsNotEmpty().Because(name);
        }

        var chars = JsonSerializer.Serialize(tools).Length;
        var tokens = (chars + 3) / 4;
        await Assert.That(tokens).IsLessThanOrEqualTo(4200)
            .Because($"tools/list is {chars} chars (~{tokens} tokens); keep descriptions and schemas concise");
    }
}
