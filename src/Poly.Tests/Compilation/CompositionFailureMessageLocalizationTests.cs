using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1982: a workspace host whose domains declare message catalogs picks the failure-message culture from the
/// request, as the single-domain host does: it installs request localization over the catalogs' cultures
/// (the first catalog's locale is the default) and dispatches each failure to its own domain's catalog.
/// </summary>
public sealed class CompositionFailureMessageLocalizationTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite

        Document: internal entity key(Id) {
          Id: Text
          Title: Text length(1, 80)
          Rename: internal action (title: Text)
            require Named: title != "" or Messages.document.unnamed
          {
            assign Title to title
          }
        }

        Messages: messages {
          locale "en"
          document.unnamed: "A document needs a title"
          culture "fr-CA" {
            document.unnamed: "Un document doit avoir un titre"
          }
        }
        """;

    private const string Bff = """
        domain Bff
        uses authoring
        uses http

        RenameRequest: public value {
          text: Document.Title
        }

        Ops: public entity {
          doc: Document
          Rename: public action (request: RenameRequest) {
            route PUT "/api/documents/{docId}/rename"
            invoke doc.Rename(title: request.text)
          }
        }
        """;

    [Test]
    public async Task WorkspaceHost_WithCatalogs_UsesRequestLocalizationOverTheCatalogCultures() {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("authoring.poly", Authoring),
                new WorkspaceDocument("bff.poly", Bff),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue()
            .Because(string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));

        var host = WorkspaceCSharpGenerator.Plan(compiled.Documents).Files
            .Single(file => file.RelativePath == "Host/CompositionHost.cs").Text;

        await Assert.That(host).Contains(".UseRequestLocalization(new global::Microsoft.AspNetCore.Builder.RequestLocalizationOptions().SetDefaultCulture(\"en\").AddSupportedCultures(\"en\", \"fr-CA\").AddSupportedUICultures(\"en\", \"fr-CA\"));");
        await Assert.That(host).Contains("ProblemDetailsTransport.Localize");
    }
}
