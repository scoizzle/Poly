using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Contracts;
using Poly.Introspection;

namespace Poly.Extensions.Ingestion;

/// <summary>Where a conversion that the shared analysis records happens in the source.</summary>
/// <param name="Name">What the conversion happens at: one of <see cref="ConversionSites"/> or the language's own.</param>
/// <param name="Span">Where the converted expression is.</param>
/// <param name="Member">The enclosing member, qualified, when there is one.</param>
public sealed class ConversionSite {
    /// <summary>A site named <paramref name="Name"/>, at <paramref name="Span"/>, in <paramref name="Member"/>.</summary>
    public ConversionSite(string Name, SourceSpan Span, string? Member = null) {
        this.Name = !string.IsNullOrWhiteSpace(Name)
            ? Name : throw new ArgumentException("A conversion site states a name.", nameof(Name));
        this.Span = Span ?? throw new ArgumentNullException(nameof(Span));
        this.Member = Member;
    }

    public string Name { get; }
    public SourceSpan Span { get; }
    public string? Member { get; }
}

/// <summary>
/// The one path from a lowered Poly tree to an <see cref="IngestResult"/>. A front end that lowers to the Poly AST
/// contributes its node analyzers and conversion sites; this runs them with the shared conversion metadata pass and turns
/// each recorded conversion into a <see cref="ConversionFact"/>.
/// </summary>
public static partial class PostLoweringIngestion {
    /// <summary>The coverage code for a node of the lowered tree with no source site.</summary>
    public const string TreeUnsitedCode = "tree-unsited";

    /// <param name="root">The lowered tree to analyze.</param>
    /// <param name="typeSystem">The language's type system, which spells the types and decides their conversions.</param>
    /// <param name="analyzers">The contributed passes, in the order they run, before the shared conversion metadata pass.</param>
    /// <param name="sites">Where each recorded conversion happens, by the node and implicitness the metadata names.</param>
    /// <param name="package">The package that was read.</param>
    /// <param name="producer">The front end and its version.</param>
    /// <param name="ledger">What the front end read outside analysis; copied before the analyzers run, never mutated.</param>
    /// <param name="members">How many members were searched, from the final ledger, or null when the front end does not count them.</param>
    /// <param name="includeExplicit">True to state the conversions the source writes too.</param>
    /// <param name="includeConversion">The front end's own rule for which recorded conversions become facts, when it has one.</param>
    /// <param name="failureSites">Where each failure path happens, by its node; when null, <paramref name="sites"/> supplies the implicit site.</param>
    /// <param name="extraContractFields">Contract fields that a front end derives outside the tree, such as schema columns.</param>
    /// <param name="contractFieldUnsitedCode">The coverage code for a contract field whose node has no usable source location.</param>
    /// <param name="unsoundMembers">Members that hold a source error, whose facts carry <c>UnsoundRegion</c>.</param>
    /// <param name="cancellationToken">Stops the analysis between documents and nodes.</param>
    public static IngestResult Ingest(
        Node root, ITypeSystem typeSystem, IEnumerable<INodeAnalyzer> analyzers,
        IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> sites,
        SourcePackage package, string producer, IEnumerable<CoverageLedgerEntry> ledger,
        Func<CoverageLedger, int?>? members = null, bool includeExplicit = false,
        Func<ConversionMetadata, bool>? includeConversion = null,
        IReadOnlyDictionary<NodeId, ConversionSite>? failureSites = null,
        IEnumerable<ContractFieldFact>? extraContractFields = null,
        string contractFieldUnsitedCode = TreeUnsitedCode,
        IReadOnlySet<string>? unsoundMembers = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(typeSystem);
        ArgumentNullException.ThrowIfNull(analyzers);
        ArgumentNullException.ThrowIfNull(sites);
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(producer);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentException.ThrowIfNullOrWhiteSpace(contractFieldUnsitedCode, nameof(contractFieldUnsitedCode));
        var documentPath = package.Documents.Count == 1 ? package.Documents[0].Path : null;
        var document = new DocumentInput(
            documentPath, ContractFieldFallback: null, root, [.. analyzers], sites, failureSites, unsoundMembers,
            CatchAnalysisFailure: false, RefuseUnsitedConversion: true);
        return IngestCore(
            [document], typeSystem, package, producer, ledger, members, includeExplicit, includeConversion,
            extraContractFields, contractFieldUnsitedCode, searchedMembers: null, cancellationToken).Result;
    }

    private static List<ContractFieldFact> ContractFields(
        AnalysisResult analysis, string language, string? fallbackDocument, List<CoverageLedgerEntry> unsited,
        string unsitedCode) {
        var facts = new List<ContractFieldFact>();
        foreach (var field in analysis.GetContractFields()) {
            var document = field.Document ?? fallbackDocument;
            var location = field.Node.Location;
            if (document is null
                || location is not { Line: > 0, Column: > 0 } located
                || (located.HasEndPosition
                    && (located.EndLine < located.Line
                        || (located.EndLine == located.Line && located.EndColumn < located.Column)))) {
                unsited.Add(new CoverageLedgerEntry(
                    CoverageEntryKind.ConstructNotWalked, "contract-field", unsitedCode, document, null,
                    field.Field.Origin.Member));
                continue;
            }
            facts.Add(new ContractFieldFact(
                language, SourceSpan.From(document, located), field.Field, field.Supported, field.GapCode));
        }
        return facts;
    }
}
