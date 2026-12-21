using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Queries;

namespace Poly.Tests.DomainModeling.Queries;

/// <summary>
/// #688: the five document projections are catalog artifacts in the product compile,
/// shared by <c>poly build --artifact</c> and <c>poly_export</c>, and stay out of the
/// default file list.
/// </summary>
public sealed class DocumentExportArtifactTests {
    private const string Dsl = """
        domain Docs
        uses temporal

        Color: enum { Red, Green }

        Line: entity {
          Sku: Text
        }

        Order: entity {
          Total: Number range(0, 100)
          Due: DateTime
          Shade: Color default(Red)
          Note: Text optional
          lines: many Line
          Open: stage {
            Close: action { transition to Closed }
          }
          Closed: stage { }
          InTime: policy { Due > Now }
        }
        """;

    private static CompileResult Compile() =>
        new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(Dsl, "docs.poly");

    [Test]
    public async Task Compile_ContributesAllFiveDocumentArtifacts_MatchingDirectExports() {
        var result = Compile();
        await Assert.That(result.Succeeded).IsTrue()
            .Because(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var domain = result.Domain!;
        var catalog = result.Catalog!;

        await Assert.That(catalog.Artifacts.Count(a =>
                DocumentExportArtifact.Types.Contains(a.Descriptor.Id.Type, StringComparer.Ordinal)))
            .IsEqualTo(DocumentExportArtifact.Types.Count);
        foreach (var type in DocumentExportArtifact.Types) {
            var artifact = DocumentExportArtifact.Find(catalog, domain.Name, type);
            await Assert.That(artifact).IsNotNull().Because(type);
            await Assert.That(artifact!.Descriptor.Producer)
                .IsEqualTo(DocumentExportArtifactContributor.Producer);
            var direct = type switch {
                DocumentExportArtifact.JsonSchemaType => JsonSchemaExporter.Export(domain),
                DocumentExportArtifact.JsonLdType => JsonLdExporter.Export(domain),
                DocumentExportArtifact.ShaclType => ShaclExporter.Export(domain),
                DocumentExportArtifact.HtmlType => DomainHtmlExporter.Export(domain),
                DocumentExportArtifact.MarkdownType => DomainReportExporter.Export(domain),
                _ => throw new InvalidOperationException(type),
            };
            await Assert.That(DocumentExportArtifact.Text(artifact)).IsEqualTo(direct).Because(type);
        }
        await Assert.That(catalog.FindDanglingOrWrongType()).IsEmpty();
    }

    [Test]
    public async Task Compile_DocumentArtifactsStayOutOfTheDefaultFileList() {
        var result = Compile();
        await Assert.That(result.Succeeded).IsTrue();

        var fileNames = result.Files.Select(f => f.FileName).ToList();
        foreach (var type in DocumentExportArtifact.Types)
            await Assert.That(fileNames).DoesNotContain(DocumentExportArtifact.FileName("Docs", type));
        await Assert.That(fileNames).Contains("Order.cs");
    }

    [Test]
    public async Task CatalogArtifact_FileNameAndText_FailClosedForWrongShapes() {
        var result = Compile();
        await Assert.That(result.Succeeded).IsTrue();
        var domain = result.Domain!;
        var type = DocumentExportArtifact.MarkdownType;
        var artifact = DocumentExportArtifact.Find(result.Catalog!, domain.Name, type)!;

        await Assert.That(DocumentExportArtifact.FileName("Docs", type)).IsEqualTo("Docs.md");
        await Assert.That(artifact.Descriptor.Id.Segments[^1]).IsEqualTo("Docs.md");
        await Assert.That(() => DocumentExportArtifact.FileName("Docs", "nope")).Throws<ArgumentException>();
        await Assert.That(() => DocumentExportArtifact.Text(
                new Poly.DomainModeling.Compile.Artifact(
                    new ArtifactDescriptor(ArtifactId.Create(["Docs", "x"], "other"), "Test"),
                    "text")))
            .Throws<InvalidOperationException>();
    }
}
