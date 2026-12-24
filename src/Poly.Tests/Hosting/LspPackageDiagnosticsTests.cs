using System.Text.Json.Nodes;

using Poly.Compilation;
using Poly.Hosting.Lsp;

namespace Poly.Tests.Hosting;

public class LspPackageDiagnosticsTests {
    private static string UriOf(string path) => new Uri(path).AbsoluteUri;

    private static JsonObject Open(string uri, string text, int version = 1) => new() {
        ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = "text", ["version"] = version, ["text"] = text },
    };

    private static JsonObject Change(string uri, string text, int version) => new() {
        ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = version },
        ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = text }),
    };

    private static List<CompileDiagnostic> Published(JsonNode publish, string uri) =>
        [.. publish["diagnostics"]!.AsArray().Select(node => LspDiagnostics.FromLsp(LspServer.FileOf(uri), node!))];

    [Test]
    public async Task CSharp_UnsavedBuffer_ReportsPackageWarnings_AndEditsReplaceThem() {
        var directory = HostingTestSupport.TempDir();
        var path = Path.Combine(directory, "C.cs");
        const string clean = "class C { void M() { } }\n";
        await File.WriteAllTextAsync(path, clean);
        var uri = UriOf(path);
        using var client = new PolyLspTests.Client();
        client.Request("initialize", new JsonObject());
        client.Notify("initialized", new JsonObject());

        client.Notify("textDocument/didOpen", Open(uri, "class C { void M() { try { } catch { } } }", 1));
        var firstPublish = client.NextPublish();
        var first = Published(firstPublish, uri);

        await Assert.That((int)firstPublish["version"]!).IsEqualTo(1);
        var failure = first.Single(static diagnostic => diagnostic.Code == "FLP0001");
        await Assert.That((failure.Severity, failure.Line, failure.Path)).IsEqualTo(("warning", 1, "C.M()"));
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(clean);

        client.Notify("textDocument/didChange", Change(uri, clean, 2));
        var secondPublish = client.NextPublish();
        var second = Published(secondPublish, uri);

        await Assert.That((int)secondPublish["version"]!).IsEqualTo(2);
        await Assert.That(second.Any(static diagnostic => diagnostic.Code == "FLP0001")).IsFalse();
        await Assert.That(client.Stop()).IsEqualTo(0);
    }

    [Test]
    public async Task CSharp_UnresolvedCall_ReportsCoverageDiagnostics() {
        var directory = HostingTestSupport.TempDir();
        var path = Path.Combine(directory, "C.cs");
        const string source = "class C { void M() { try { Work(); } catch (System.Exception) { Missing.Handle(); } } }";
        await File.WriteAllTextAsync(path, source);
        var uri = UriOf(path);
        using var client = new PolyLspTests.Client();
        client.Request("initialize", new JsonObject());
        client.Notify("initialized", new JsonObject());

        client.Notify("textDocument/didOpen", Open(uri, source, 1));
        var publish = client.NextPublish();
        var diagnostics = Published(publish, uri);

        await Assert.That((int)publish["version"]!).IsEqualTo(1);
        await Assert.That(diagnostics.Any(static diagnostic => diagnostic.Code == "PKG0002" && diagnostic.Severity == "warning")).IsTrue();
        await Assert.That(diagnostics.Any(static diagnostic => diagnostic.Code == "FLP0001")).IsFalse();
        await Assert.That(client.Stop()).IsEqualTo(0);
    }

    [Test]
    public async Task PlSql_UnsavedBuffer_ReportsConversionDiagnostic() {
        var directory = HostingTestSupport.TempDir();
        var path = Path.Combine(directory, "a.prc");
        const string disk = "CREATE PROCEDURE p IS BEGIN NULL; END;\n/\n";
        await File.WriteAllTextAsync(path, disk);
        const string unsaved = "CREATE PROCEDURE p IS v_num NUMBER := '42'; BEGIN NULL; END;\n/\n";
        var uri = UriOf(path);
        using var client = new PolyLspTests.Client();
        client.Request("initialize", new JsonObject());
        client.Notify("initialized", new JsonObject());

        client.Notify("textDocument/didOpen", Open(uri, unsaved, 1));
        var publish = client.NextPublish();
        var diagnostics = Published(publish, uri);

        await Assert.That((int)publish["version"]!).IsEqualTo(1);
        var conversion = diagnostics.Single(static diagnostic => diagnostic.Code == "CNV0001");
        await Assert.That((conversion.Severity, conversion.Line, conversion.Placed)).IsEqualTo(("information", 1, true));
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(disk);
        await Assert.That(client.Stop()).IsEqualTo(0);
    }

    [Test]
    public async Task OddFileName_DoesNotCrash_AndPublishesDiagnostics() {
        if (OperatingSystem.IsWindows())
            return; // no name there holds a colon
        var directory = HostingTestSupport.TempDir();
        var path = Path.Combine(directory, "C:a.cs");
        await File.WriteAllTextAsync(path, "");
        var uri = UriOf(path);
        using var client = new PolyLspTests.Client();
        client.Request("initialize", new JsonObject());
        client.Notify("initialized", new JsonObject());

        client.Notify("textDocument/didOpen", Open(uri, "class C { void M() { try { } catch { } } }", 1));
        var publish = client.NextPublish();
        var diagnostics = Published(publish, uri);

        await Assert.That((int)publish["version"]!).IsEqualTo(1);
        await Assert.That(diagnostics.Any(static diagnostic => diagnostic.Code == "FLP0001")).IsTrue();
        await Assert.That(client.Stop()).IsEqualTo(0);
    }

    [Test]
    public async Task DidClose_ClearsDiagnostics() {
        var directory = HostingTestSupport.TempDir();
        var uri = UriOf(Path.Combine(directory, "C.cs"));
        using var client = new PolyLspTests.Client();
        client.Request("initialize", new JsonObject());
        client.Notify("initialized", new JsonObject());
        client.Notify("textDocument/didOpen", Open(uri, "class C { void M() { try { } catch { } } }", 1));
        await Assert.That(Published(client.NextPublish(), uri).Count).IsGreaterThan(0);

        client.Notify("textDocument/didClose", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } });
        var closed = client.NextPublish();

        await Assert.That(closed["diagnostics"]!.AsArray().Count).IsEqualTo(0);
        await Assert.That(client.Stop()).IsEqualTo(0);
    }

    [Test]
    public async Task RapidChanges_PublishOnlyTheLatestVersion() {
        var directory = HostingTestSupport.TempDir();
        var path = Path.Combine(directory, "C.cs");
        var uri = UriOf(path);
        const string broken = "class C { void M() { try { } catch { } } }";
        const string clean = "class C { void M() { } }";
        using var client = new PolyLspTests.Client();
        client.Request("initialize", new JsonObject());
        client.Notify("initialized", new JsonObject());
        client.Notify("textDocument/didOpen", Open(uri, broken, 1));

        client.Notify("textDocument/didChange", Change(uri, broken, 2));
        client.Notify("textDocument/didChange", Change(uri, clean, 3));
        client.Notify("textDocument/didChange", Change(uri, clean, 4));
        JsonNode? last = null;
        while (true) {
            var publish = client.NextPublish();
            var version = (int)publish["version"]!;
            if (last is not null)
                await Assert.That(version).IsGreaterThan((int)last["version"]!);
            last = publish;
            if (version == 4)
                break;
        }
        await Assert.That(Published(last!, uri).Any(static diagnostic => diagnostic.Code == "FLP0001")).IsFalse();
        await Assert.That(client.Stop()).IsEqualTo(0);
    }
}
