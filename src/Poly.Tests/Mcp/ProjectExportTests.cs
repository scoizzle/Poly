using System.Text.Json.Nodes;

using Poly.Compilation;
using Poly.Hosting;
using Poly.Tests.Hosting;

namespace Poly.Tests.Mcp;

/// <summary>
/// <c>poly_export(format:"project")</c>: the one MCP door that writes host files (AD2). It writes what
/// <c>poly build</c> writes, or refuses with a code and writes nothing; the integration suite builds and runs
/// the project. The other formats stay model-only, and <c>csharp</c> says what that leaves out.
/// </summary>
public class ProjectExportTests {
    private const string Entities = "\nItem: entity {\n  Code: Text length(1, 20) unique\n}\n\nOrder: entity {\n  Number: Text length(1, 20)\n}\n";
    private const string Shop = "domain Shop\nuses sqlite\nuses http\n" + Entities;

    private static (PolySurfaceHarness Harness, string Workspace) Applied(string poly) {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("Shop");
        var defined = harness.Define(workspace, poly);
        if (!defined.Success)
            throw new InvalidOperationException(defined.Summary);
        return (harness, workspace);
    }

    private static List<string> Names(JsonNode? list) => [.. list!.AsArray().Select(name => name!.GetValue<string>())];

    /// <summary>Every file under <paramref name="directory"/> with its bytes.</summary>
    private static string Snapshot(string directory) => string.Join('\n', Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(file => $"{Path.GetRelativePath(directory, file)} {Convert.ToHexString(File.ReadAllBytes(file))}"));

    [Test]
    [Arguments(Shop)]
    [Arguments("domain Shop\n" + Entities)]
    [Arguments("domain Shop\nuses sqlserver\n" + Entities)]
    public async Task Project_WritesTheBytesPolyBuildWrites(string poly) {
        var dir = HostingTestSupport.TempDir();
        var (harness, workspace) = Applied(poly);
        var source = Path.Combine(dir, "model.poly");
        await File.WriteAllTextAsync(source, poly);
        var built = PolyApp.Run(["build", source, "--out", Path.Combine(dir, "cli")], TextReader.Null, false, TextWriter.Null, TextWriter.Null);
        await Assert.That(built).IsEqualTo(0);

        var exported = harness.ExportTo(workspace, Path.Combine(dir, "mcp"));

        await Assert.That(exported.Success).IsTrue().Because(exported.Summary);
        await Assert.That(Snapshot(Path.Combine(dir, "mcp"))).IsEqualTo(Snapshot(Path.Combine(dir, "cli")));
    }

    [Test]
    public async Task Project_ReportsWhatItWrote_AndLeavesTheWorkspaceAlone() {
        var dir = HostingTestSupport.TempDir();
        var (harness, workspace) = Applied(Shop);
        await Assert.That(harness.Create(workspace, "Item", """{"Code":"A"}""").Ok).IsTrue();

        var exported = harness.ExportTo(workspace, dir);

        await Assert.That(exported.Success).IsTrue().Because(exported.Summary);
        await Assert.That(exported.Revision).IsEqualTo(1);
        await Assert.That(exported.Instances).IsEqualTo(1);
        var directory = Path.Combine(dir, "Shop");
        await Assert.That(exported.Data!["directory"]!.GetValue<string>()).IsEqualTo(directory);
        await Assert.That(exported.Data["hasHost"]!.GetValue<bool>()).IsTrue();
        await Assert.That(exported.Data["command"]!.GetValue<string>()).Contains(Path.Combine(directory, "Shop.csproj"));
        await Assert.That(Names(exported.Data["files"]).Order(StringComparer.Ordinal))
            .IsEquivalentTo(Directory.EnumerateFiles(directory).Select(path => Path.GetFileName(path)!));
        await Assert.That(Names(exported.Data["removed"])).IsEmpty();

        // The project is the caller's: closing the workspace leaves it.
        await Assert.That(harness.Workspace("close", workspace: workspace).Success).IsTrue();
        await Assert.That(File.Exists(Path.Combine(directory, "Program.cs"))).IsTrue();
    }

    [Test]
    public async Task Project_AfterARename_RemovesTheStaleFile() {
        var dir = HostingTestSupport.TempDir();
        var (harness, workspace) = Applied(Shop);
        await Assert.That(harness.ExportTo(workspace, dir).Success).IsTrue();
        await Assert.That(harness.Edit(workspace, """[{"op":"replace","path":"Order","dsl":"Ticket: entity { Number: Text }"}]""").Success).IsTrue();

        var again = harness.ExportTo(workspace, dir);

        await Assert.That(Names(again.Data!["removed"])).IsEquivalentTo(["Order.cs"]);
        await Assert.That(File.Exists(Path.Combine(dir, "Shop", "Order.cs"))).IsFalse();
        await Assert.That(File.Exists(Path.Combine(dir, "Shop", "Ticket.cs"))).IsTrue();
    }

    [Test]
    public async Task Project_WithoutUsesHttp_IsALibrary() {
        var dir = HostingTestSupport.TempDir();
        var (harness, workspace) = Applied("domain Shop\n" + Entities);

        var exported = harness.ExportTo(workspace, dir);

        await Assert.That(exported.Success).IsTrue().Because(exported.Summary);
        await Assert.That(exported.Data!["hasHost"]!.GetValue<bool>()).IsFalse();
        await Assert.That(exported.Data["command"]!.GetValue<string>()).StartsWith("dotnet build ");
        await Assert.That(File.Exists(Path.Combine(dir, "Shop", "Program.cs"))).IsFalse();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("poly-out")]
    [Arguments("./poly-out")]
    [Arguments("~/poly-out")]
    public async Task Project_WithoutAnAbsoluteOut_IsRefused(string? directory) {
        var (harness, workspace) = Applied(Shop);
        await Assert.That(harness.ExportTo(workspace, directory).Code).IsEqualTo("INVALID_ARGUMENT");
    }

    [Test]
    public async Task ArgumentsOfTheOtherKindOfExport_AreRefused() {
        var dir = Path.Combine(HostingTestSupport.TempDir(), "out");
        var (harness, workspace) = Applied(Shop);
        await Assert.That(harness.ExportTo(workspace, dir, format: "csharp").Code).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(harness.ExportTo(workspace, dir, inline: true).Code).IsEqualTo("INVALID_ARGUMENT");
        await Assert.That(Directory.Exists(dir)).IsFalse();
    }

    [Test]
    public async Task Project_OfABlankWorkspace_IsRefused() {
        var dir = Path.Combine(HostingTestSupport.TempDir(), "out");
        var harness = PolySurfaceHarness.New();
        await Assert.That(harness.ExportTo(harness.Open("Shop"), dir).Code).IsEqualTo("PROJECT_NO_DOCUMENT");
        await Assert.That(Directory.Exists(dir)).IsFalse();
    }

    /// <summary>
    /// <c>uses http</c> with no storage library: the model-only catalog accepts it and the wired one refuses it.
    /// poly_define's gate would refuse it first, so the document is put in the store directly.
    /// </summary>
    [Test]
    public async Task Project_OfADocumentOnlyTheModelCatalogAccepts_ReturnsFindingsAndWritesNothing() {
        const string poly = "domain Shop\nuses http\n\nItem: entity {\n  Name: Text\n}\n";
        var dir = Path.Combine(HostingTestSupport.TempDir(), "out");
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("Shop");
        var model = HostCompilation.CreateCompiler(ProductCatalog.Model, ProductCatalog.ImplicitIds).Analyze(poly);
        await Assert.That(model.Succeeded).IsTrue();
        await Assert.That(harness.Store.Replace(workspace, model.Domain!, model.Analysis, model.Session!, poly)).IsTrue();

        var refused = harness.ExportTo(workspace, dir);

        await Assert.That(refused.Code).IsEqualTo("PROJECT_DOCUMENT_REFUSED");
        await Assert.That(refused.Findings.Any(finding => finding is { Severity: "Error", Code: not null })).IsTrue();
        await Assert.That(Directory.Exists(dir)).IsFalse();
    }

    [Test]
    public async Task Project_OverAManifestNoBuildWrote_IsRefused() {
        var dir = HostingTestSupport.TempDir();
        var (harness, workspace) = Applied(Shop);
        var directory = Path.Combine(dir, "Shop");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, ProjectOutput.ManifestFileName), "not json");
        var before = Snapshot(dir);

        await Assert.That(harness.ExportTo(workspace, dir).Code).IsEqualTo("PROJECT_OUTPUT_REFUSED");
        await Assert.That(Snapshot(dir)).IsEqualTo(before);
    }

    [Test]
    public async Task Project_UnderAFile_IsATypedWriteFailure() {
        var file = Path.Combine(HostingTestSupport.TempDir(), "taken");
        await File.WriteAllTextAsync(file, "mine");
        var (harness, workspace) = Applied(Shop);

        await Assert.That(harness.ExportTo(workspace, file).Code).IsEqualTo("PROJECT_WRITE_FAILED");
        await Assert.That(await File.ReadAllTextAsync(file)).IsEqualTo("mine");
    }

    [Test]
    [Arguments("uses sqlite\nuses http\n", "httpHost,dbContext", "Program.cs,ShopDbContext.cs")]
    [Arguments("uses sqlite\n", "dbContext", "ShopDbContext.cs")]
    public async Task CSharp_NamesWhatItLeavesOut(string uses, string parts, string files) {
        var (harness, workspace) = Applied("domain Shop\n" + uses + Entities);

        var csharp = harness.Export(workspace, "csharp");

        await Assert.That(string.Join(',', Names(csharp.Data!["omitted"]))).IsEqualTo(parts);
        var omitted = Names(csharp.Data["omittedFiles"]);
        foreach (var file in files.Split(','))
            await Assert.That(omitted).Contains(file);
        await Assert.That(omitted).DoesNotContain("Item.cs");
        await Assert.That(csharp.Summary).Contains("project");
        // Still the model alone.
        await Assert.That(csharp.Content).DoesNotContain("WebApplication");
        await Assert.That(csharp.Content).DoesNotContain("DbSet<");
    }

    [Test]
    public async Task CSharp_OfADocumentWithNoStoreAndNoHost_LeavesNothingOut() {
        var (harness, workspace) = Applied("domain Shop\nuses temporal\n\nItem: entity {\n  Name: Text\n}\n");
        var csharp = harness.Export(workspace, "csharp");
        await Assert.That(csharp.Success).IsTrue().Because(csharp.Summary);
        await Assert.That(csharp.Data!["omitted"]).IsNull();
    }

    [Test]
    public async Task CSharp_AfterRedefine_NamesWhatTheNewDocumentLeavesOut() {
        var (harness, workspace) = Applied(Shop);
        await Assert.That(string.Join(',', Names(harness.Export(workspace, "csharp").Data!["omitted"]))).IsEqualTo("httpHost,dbContext");

        await Assert.That(harness.Define(workspace, "domain Shop\nuses sqlite\n" + Entities).Success).IsTrue();
        var csharp = harness.Export(workspace, "csharp");

        await Assert.That(string.Join(',', Names(csharp.Data!["omitted"]))).IsEqualTo("dbContext");
    }

    [Test]
    public async Task Check_OfAnEmptyModel_IsUnknown() {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("Shop");

        var blank = harness.Check(workspace);
        await Assert.That(blank.Data!["verdict"]!.GetValue<string>()).IsEqualTo("unknown");
        await Assert.That(blank.Data["reason"]!.GetValue<string>()).IsEqualTo("emptyModel");

        await Assert.That(harness.Define(workspace, Shop).Success).IsTrue();
        var checkedModel = harness.Check(workspace);
        await Assert.That(checkedModel.Data!["verdict"]!.GetValue<string>()).IsEqualTo("proven").Because(checkedModel.Summary);
        await Assert.That(checkedModel.Data["reason"]).IsNull();
    }

    [Test]
    public async Task Guide_Http_IsTheHttpContract() {
        var guide = PolySurfaceHarness.New().Guide("http");
        await Assert.That(guide.Success).IsTrue().Because(guide.Summary);
        var headings = guide.Data!["guide"]!.GetValue<string>().Split('\n').Where(line => line.StartsWith('#')).ToList();
        await Assert.That(headings.Count).IsEqualTo(5);
        await Assert.That(headings.All(heading => heading.StartsWith("### HTTP ", StringComparison.Ordinal))).IsTrue();
    }

    /// <summary>The quickstart's own document, with the two lines it says to add, exports a host.</summary>
    [Test]
    public async Task Quickstart_WithTheLinesItNames_ExportsAnApp() {
        var quickstart = PolySurfaceHarness.New().Guide().Data!["guide"]!.GetValue<string>();
        foreach (var named in new[] { "`uses http`", "`uses sqlite`", "format: \"project\"" })
            await Assert.That(quickstart).Contains(named);
        var start = quickstart.IndexOf("domain Shop\n", StringComparison.Ordinal);
        var document = quickstart[start..quickstart.IndexOf("\n\n", start, StringComparison.Ordinal)];
        var (harness, workspace) = Applied(document.Replace("domain Shop\n", "domain Shop\nuses http\nuses sqlite\n", StringComparison.Ordinal));

        var exported = harness.ExportTo(workspace, HostingTestSupport.TempDir());

        await Assert.That(exported.Data?["hasHost"]?.GetValue<bool>()).IsTrue().Because(exported.Summary);
    }
}
