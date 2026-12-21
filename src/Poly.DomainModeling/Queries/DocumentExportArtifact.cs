using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Queries;

/// <summary>
/// The five document projections as catalog artifacts. Each is a pure reading view of the
/// analyzed domain, contributed by <see cref="DocumentExportArtifactContributor"/> so
/// <c>poly build</c> (<c>--artifact</c>) and <c>poly_export</c> read the same catalog payload
/// instead of two emitter paths.
/// </summary>
public static class DocumentExportArtifact {
    public const string JsonSchemaType = "json-schema";
    public const string JsonLdType = "json-ld";
    public const string ShaclType = "shacl";
    public const string HtmlType = "html";
    public const string MarkdownType = "markdown";

    /// <summary>The five artifact types, in the one order contributors register them.</summary>
    public static IReadOnlyList<string> Types { get; } = [
        JsonSchemaType, JsonLdType, ShaclType, HtmlType, MarkdownType,
    ];

    /// <summary>
    /// The file name a document export carries inside the domain's output directory.
    /// Throws <see cref="ArgumentException"/> for an unknown export type.
    /// </summary>
    public static string FileName(string domainName, string type) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainName);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        return type switch {
            JsonSchemaType => $"{domainName}.schema.json",
            JsonLdType => $"{domainName}.jsonld",
            ShaclType => $"{domainName}.shacl.jsonld",
            HtmlType => $"{domainName}.html",
            MarkdownType => $"{domainName}.md",
            _ => throw new ArgumentException($"Unknown document export type '{type}'.", nameof(type)),
        };
    }

    /// <summary>The projected text for one export type.</summary>
    public static string Render(Domain domain, AnalysisResult analysis, string type) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        var context = new DomainExportContext(domain, Analysis: analysis);
        return type switch {
            JsonSchemaType => JsonSchemaExporter.Export(domain),
            JsonLdType => JsonLdExporter.Export(domain),
            ShaclType => ShaclExporter.Export(domain),
            HtmlType => DomainHtmlExporter.Export(context),
            MarkdownType => DomainReportExporter.Export(context),
            _ => throw new ArgumentException($"Unknown document export type '{type}'.", nameof(type)),
        };
    }

    /// <summary>Builds the catalog artifact for <paramref name="domain"/> and <paramref name="type"/>.</summary>
    public static Artifact Create(
        Domain domain, AnalysisResult analysis, string type, string producer) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentException.ThrowIfNullOrWhiteSpace(producer);
        var fileName = FileName(domain.Name, type);
        var text = Render(domain, analysis, type);
        return new Artifact(
            new ArtifactDescriptor(ArtifactId.Create([domain.Name, fileName], type), producer),
            text);
    }

    /// <summary>The projected text an artifact carries. Fails closed for any other artifact.</summary>
    public static string Text(Artifact artifact) {
        ArgumentNullException.ThrowIfNull(artifact);
        if (!Types.Contains(artifact.Descriptor.Id.Type, StringComparer.Ordinal)
            || artifact.Payload is not string text)
            throw new InvalidOperationException(
                $"Artifact '{artifact.Descriptor.Id}' is not a document export artifact.");
        return text;
    }

    /// <summary>The document export artifact for <paramref name="domainName"/> and <paramref name="type"/>, or null.</summary>
    public static Artifact? Find(ArtifactCatalog catalog, string domainName, string type) {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(domainName);
        return catalog.Find(ArtifactId.Create([domainName, FileName(domainName, type)], type));
    }
}

/// <summary>
/// Emits the five document projections as catalog-only artifacts (not <c>file</c> artifacts,
/// so a default build's file list is unchanged; <c>--artifact &lt;type&gt;</c> selects them).
/// </summary>
public sealed class DocumentExportArtifactContributor : IArtifactContributor {
    /// <summary>The producer recorded on every contributed document artifact.</summary>
    public const string Producer = nameof(DocumentExportArtifactContributor);

    public ArtifactContribution Contribute(Domain domain, AnalysisResult analysis, ArtifactCatalog catalog) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(catalog);
        foreach (var type in DocumentExportArtifact.Types)
            catalog.DeclareType(type, mayPointAt: []);
        var artifacts = DocumentExportArtifact.Types
            .Select(type => DocumentExportArtifact.Create(domain, analysis, type, Producer))
            .ToList();
        return ArtifactContribution.From(artifacts);
    }
}
