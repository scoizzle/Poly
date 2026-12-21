using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Queries;
using Poly.Extensions.Product;

namespace Poly.Tests.Mcp;

/// <summary>
/// #688: <c>poly_export</c> reads the document artifacts from the same catalog contributor
/// <c>poly build --artifact</c> writes, so both doors return identical text.
/// </summary>
public sealed class DocumentExportCatalogParityTests {
    private const string Dsl = """
        domain Parity
        uses temporal

        Color: enum { Red, Green }

        Order: entity {
          Total: Number range(0, 100)
          Due: DateTime
          Shade: Color default(Red)
          Note: Text optional
          Open: stage {
            Close: action { transition to Closed }
          }
          Closed: stage { }
          InTime: policy { Due > Now }
        }
        """;

    private static readonly (string Format, string Type)[] Formats = [
        ("json-schema", DocumentExportArtifact.JsonSchemaType),
        ("json-ld", DocumentExportArtifact.JsonLdType),
        ("shacl", DocumentExportArtifact.ShaclType),
        ("html", DocumentExportArtifact.HtmlType),
        ("markdown", DocumentExportArtifact.MarkdownType),
    ];

    [Test]
    public async Task PolyExport_EveryDocumentFormat_MatchesTheCatalogArtifactText() {
        var surface = McpTestTools.Surface;
        var workspace = surface.Open("Parity");
        var defined = surface.Define(workspace, Dsl);
        await Assert.That(defined.Success).IsTrue().Because(defined.Summary);

        var compiled = new PolyCompiler(
                ProductCatalog.Model,
                new SessionOptions(ProductCatalog.Model, ProductCatalog.ImplicitIds))
            .Compile(Dsl, "parity.poly");
        await Assert.That(compiled.Succeeded).IsTrue()
            .Because(string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
        var catalog = compiled.Catalog!;
        var buildCatalog = new PolyCompiler(
                ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(Dsl, "parity.poly").Catalog!;

        foreach (var (format, type) in Formats) {
            var response = surface.Export(workspace, format, inline: true);
            await Assert.That(response.Success).IsTrue()
                .Because(format + ": " + response.Summary);
            var artifact = DocumentExportArtifact.Find(catalog, "Parity", type);
            await Assert.That(artifact).IsNotNull().Because(type);
            await Assert.That(response.Content).IsEqualTo(DocumentExportArtifact.Text(artifact!))
                .Because(format);
            var buildArtifact = DocumentExportArtifact.Find(buildCatalog, "Parity", type);
            await Assert.That(buildArtifact).IsNotNull().Because(type);
            await Assert.That(DocumentExportArtifact.Text(buildArtifact!)).IsEqualTo(response.Content)
                .Because("poly build --artifact and poly_export share " + format);
        }
    }
}
