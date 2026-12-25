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
    /// <param name="root">The lowered tree to analyze.</param>
    /// <param name="typeSystem">The language's type system, which spells the types and decides their conversions.</param>
    /// <param name="analyzers">The contributed passes, in the order they run, before the shared conversion metadata pass.</param>
    /// <param name="sites">Where each recorded conversion happens, by the node and implicitness the metadata names.</param>
    /// <param name="package">The package that was read.</param>
    /// <param name="producer">The front end and its version.</param>
    /// <param name="ledger">Everything not covered; enumerated after analysis, so a contributed analyzer may add entries.</param>
    /// <param name="members">How many members were searched, from the final ledger, or null when the front end does not count them.</param>
    /// <param name="includeExplicit">True to state the conversions the source writes too.</param>
    /// <param name="includeConversion">The front end's own rule for which recorded conversions become facts, when it has one.</param>
    /// <param name="failureSites">Where each failure path happens, by its node; a failure with no site is a ledger entry.</param>
    /// <param name="extraContractFields">Contract fields that a front end derives outside the tree, such as schema columns.</param>
    /// <param name="contractFieldUnsitedCode">The coverage code for a contract field whose node has no usable source location.</param>
    public static IngestResult Ingest(
        Node root, ITypeSystem typeSystem, IEnumerable<INodeAnalyzer> analyzers,
        IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> sites,
        SourcePackage package, string producer, IEnumerable<CoverageLedgerEntry> ledger,
        Func<CoverageLedger, int?>? members = null, bool includeExplicit = false,
        Func<ConversionMetadata, bool>? includeConversion = null,
        IReadOnlyDictionary<NodeId, ConversionSite>? failureSites = null,
        IEnumerable<ContractFieldFact>? extraContractFields = null,
        string contractFieldUnsitedCode = "tree-unsited") {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(typeSystem);
        ArgumentNullException.ThrowIfNull(analyzers);
        ArgumentNullException.ThrowIfNull(sites);
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(producer);
        ArgumentNullException.ThrowIfNull(ledger);

        var analysis = SharedPackageAnalysis.Analyze(root, typeSystem, [.. analyzers]);

        var conversions = new List<ConversionFact>();
        var findings = new List<AnalysisFinding>();
        var diagnostics = new Dictionary<NodeId, Queue<Diagnostic>>();
        foreach (var diagnostic in analysis.Diagnostics.Where(static item => item.Code == "CNV0001")) {
            if (!diagnostics.TryGetValue(diagnostic.Node.Id, out var queue))
                diagnostics[diagnostic.Node.Id] = queue = new();
            queue.Enqueue(diagnostic);
        }
        Diagnostic? TakeDiagnostic(Node node) {
            var effective = analysis.GetEffectiveNode(node);
            foreach (var candidate in new[] { node.Id, effective.Id }.Distinct()) {
                if (diagnostics.TryGetValue(candidate, out var queue) && queue.Count > 0)
                    return queue.Dequeue();
            }
            return null;
        }
        foreach (var conversion in analysis.GetConversions()) {
            if ((conversion.IsExplicit && !includeExplicit)
                || (includeConversion is not null && !includeConversion(conversion)))
                continue;
            if (!sites.TryGetValue((conversion.Node.Id, conversion.IsImplicit), out var site))
                throw new InvalidOperationException(
                    $"The conversion from {conversion.SourceType.Name} to {conversion.TargetType.Name} has no site.");
            var fact = ConversionFactAdapter.From(conversion, typeSystem, package.Language, site.Span, site.Name, site.Member);
            conversions.Add(fact);
            if (TakeDiagnostic(conversion.Node) is { } diagnostic)
                findings.Add(AnalysisFinding.ForConversion(fact, diagnostic.Code ?? "CNV0001",
                    diagnostic.Severity switch {
                        Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Warning => "warning",
                        Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Information => "information",
                        Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Hint => "hint",
                        _ => throw new InvalidOperationException("A conversion diagnostic has an unsupported severity."),
                    }, diagnostic.Message));
        }

        var entries = new List<CoverageLedgerEntry>(ledger);
        var contractFields = ContractFields(analysis, package.Language, fallbackDocument: null, entries, contractFieldUnsitedCode);
        if (extraContractFields is not null)
            contractFields.AddRange(extraContractFields);
        var failureFacts = new List<FailurePathFact>();
        var catalog = analysis.GetModuleMetadata<FailurePathCatalogMetadata>();
        var resolution = catalog is null ? null : FailurePathSummarizer.Resolve([catalog]);
        foreach (var failure in resolution?.Findings ?? analysis.GetFailurePaths()) {
            if (failureSites is null || !failureSites.TryGetValue(failure.Node.Id, out var site)) {
                entries.Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "failure-path-site", "no-site"));
                continue;
            }
            var fact = FailurePathFactAdapter.From(failure, package.Language, site.Span, site.Member);
            failureFacts.Add(fact);
            findings.Add(AnalysisFinding.ForFailure(fact));
        }
        var callables = resolution?.Callables.Select(CallableFactAdapter.From).ToList() ?? [];

        var coverage = new CoverageLedger(entries);
        return new IngestResult(package, producer, conversions, coverage, members?.Invoke(coverage),
            failureFacts, findings, callables, contractFields: contractFields);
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
