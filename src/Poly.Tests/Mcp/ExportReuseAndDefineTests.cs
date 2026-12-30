using System.Text.Json;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Poly.Compilation;
using Poly.Diagnostics;
using Poly.Mcp.Sessions;
using Poly.Mcp.Surface;
using Poly.Tests.Hosting;

namespace Poly.Tests.Mcp;

/// <summary>
/// Slice 2: MCP duplicate work. A document accepted by poly_define already ran the host wired
/// gate compile; project export and csharp omission reuse it instead of compiling the text a
/// second time. When the gate and model catalogs are the same catalog, poly_define also reuses
/// the gate analysis instead of analyzing the document twice. Exports stay byte-for-byte equal
/// whichever format or path ran first.
/// </summary>
public sealed class ExportReuseAndDefineTests {
    private const string Shop = """
        domain Shop
        uses sqlite
        uses http

        Item: entity {
          Code: Text length(1, 20) unique
          Name: Text
          Total: Number default(0)
          Bump: action { assign Total to Total + 1 }
        }
        """;

    private const string NoGate = """
        domain GateAgree
        uses sqlite

        Agent: entity {
          Handle: Text unique
          Memo: Text optional
        }
        """;

    private static McpSessionStore Store(string? overlay = null, LibraryCatalog? gate = null) =>
        new(TimeProvider.System,
            Options.Create(new McpSessionOptions()),
            new McpSessionCatalog(ProductCatalog.Model, ProductCatalog.ImplicitIds, overlay, gate),
            NullLogger<McpSessionStore>.Instance);

    private static PolySurfaceHarness Surface(McpSessionStore store) => PolySurfaceHarness.Over(store);

    private static string Snapshot(string directory) => string.Join('\n', Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(file => $"{Path.GetRelativePath(directory, file)} {Convert.ToHexString(File.ReadAllBytes(file))}"));

    [Test]
    [NotInParallel]
    public async Task ProjectExport_ReusesTheGateCompileThatDefineRan() {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("Shop");
        await Assert.That(harness.Define(workspace, Shop).Success).IsTrue();
        await Assert.That(harness.Store.TryGet(workspace, out var state)).IsTrue();
        await Assert.That(state.GateBuild).IsNotNull()
            .Because("poly_define ran the wired gate compile for the applied document");
        await Assert.That(ReferenceEquals(state.SourceBuild, state.GateBuild)).IsTrue()
            .Because("project export and csharp omission must read the gate compile, not compile the text again");
        await Assert.That(state.GateBuild!.Domain).IsNull()
            .Because("the retained gate handle keeps files and diagnostics, not a second model and lowered module");
        await Assert.That(state.GateBuild.Analysis).IsNull();
        await Assert.That(state.GateBuild.Catalog).IsNull();

        var spans = VmTraceCapture.Start(PolyTracing.Source);
        using (spans) {
            var exported = harness.ExportTo(workspace, HostingTestSupport.TempDir());
            await Assert.That(exported.Success).IsTrue().Because(exported.Summary);
            await Assert.That(spans.All.Count(span => span.Name == "compile.document")).IsEqualTo(0)
                .Because("project export must not compile the document again");
        }
    }

    [Test]
    public async Task Export_FormatsStayIdentical_InEveryOrder() {
        var h1 = PolySurfaceHarness.New();
        var ws1 = h1.Open("Shop");
        await Assert.That(h1.Define(ws1, Shop).Success).IsTrue();
        var csharp1 = h1.Export(ws1, "csharp");
        var markdown1 = h1.Export(ws1, "markdown");
        var schema1 = h1.Export(ws1, "json-schema");
        var dir1 = HostingTestSupport.TempDir();
        var project1 = h1.ExportTo(ws1, dir1);
        var csharpAgain1 = h1.Export(ws1, "csharp");

        var h2 = PolySurfaceHarness.New();
        var ws2 = h2.Open("Shop");
        await Assert.That(h2.Define(ws2, Shop).Success).IsTrue();
        var markdown2 = h2.Export(ws2, "markdown");
        var schema2 = h2.Export(ws2, "json-schema");
        var csharp2 = h2.Export(ws2, "csharp");
        var dir2 = HostingTestSupport.TempDir();
        var project2 = h2.ExportTo(ws2, dir2);

        await Assert.That(csharp1.Success && csharp2.Success).IsTrue();
        await Assert.That(markdown1.Success && markdown2.Success).IsTrue();
        await Assert.That(schema1.Success && schema2.Success).IsTrue();
        await Assert.That(project1.Success && project2.Success).IsTrue();
        await Assert.That(csharp1.Content).IsEqualTo(csharp2.Content);
        await Assert.That(csharpAgain1.Content).IsEqualTo(csharp2.Content);
        await Assert.That(markdown1.Content).IsEqualTo(markdown2.Content);
        await Assert.That(schema1.Content).IsEqualTo(schema2.Content);
        await Assert.That(JsonSerializer.Serialize(csharp1.Data!["omitted"]))
            .IsEqualTo(JsonSerializer.Serialize(csharp2.Data!["omitted"]));
        await Assert.That(Snapshot(dir1)).IsEqualTo(Snapshot(dir2));
    }

    [Test]
    [NotInParallel]
    public async Task Define_WhenGateAndModelCatalogsAgree_SkipsTheDuplicateModelAnalyze() {
        var harness = Surface(Store());
        var workspace = harness.Open("GateAgree");
        var spans = VmTraceCapture.Start(PolyTracing.Source);
        using (spans) {
            var defined = harness.Define(workspace, NoGate);
            await Assert.That(defined.Success).IsTrue().Because(defined.Summary);
            await Assert.That(spans.All.Count(span => span.Name == "compile.document")).IsEqualTo(1)
                .Because("the gate compile already analyzed the same catalog, so no second model analysis runs");
        }
        await Assert.That(harness.Store.TryGet(workspace, out var state)).IsTrue();
        var agent = harness.Create(workspace, "Agent", """{"Handle":"a"}""");
        await Assert.That(agent.Ok).IsTrue().Because(agent.Summary);
        var duplicate = harness.Create(workspace, "Agent", """{"Handle":"a"}""");
        await Assert.That(duplicate.Ok).IsFalse()
            .Because("execution still runs the domain's unique constraint after the reused analysis");
        await Assert.That(harness.Export(workspace, "csharp").Success).IsTrue();
    }

    [Test]
    [NotInParallel]
    public async Task Define_WithDifferentGateCatalog_StillAnalyzesWithTheModelCatalog() {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("Shop");
        var spans = VmTraceCapture.Start(PolyTracing.Source);
        using (spans) {
            var defined = harness.Define(workspace, Shop);
            await Assert.That(defined.Success).IsTrue().Because(defined.Summary);
            await Assert.That(spans.All.Count(span => span.Name == "compile.document")).IsEqualTo(2)
                .Because("the wired gate catalog and the model catalog are different compilations");
        }
    }

    [Test]
    [NotInParallel]
    public async Task Define_WhenExecutionAddsAnOverlay_FallsBackToAFreshModelAnalysis() {
        var harness = Surface(Store(overlay: ProductCatalog.GenericStorageId));
        var workspace = harness.Open("OverlayFallback");
        var doc = """
            domain OverlayFallback
            uses temporal
            Item: entity { Name: Text }
            """;
        var spans = VmTraceCapture.Start(PolyTracing.Source);
        using (spans) {
            var defined = harness.Define(workspace, doc);
            await Assert.That(defined.Success).IsTrue().Because(defined.Summary);
            await Assert.That(spans.All.Count(span => span.Name == "compile.document")).IsEqualTo(2)
                .Because("the overlay binds a different execution session, so the gate domain must not be reused");
        }
        var created = harness.Create(workspace, "Item", """{"Name":"x"}""");
        await Assert.That(created.Ok).IsTrue().Because(created.Summary);
    }
}
