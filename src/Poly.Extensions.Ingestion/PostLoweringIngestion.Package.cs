using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.Ingestion;

/// <summary>One lowered document in a package whose front end lowers each document to its own tree.</summary>
/// <param name="Document">The package-relative document path.</param>
/// <param name="Root">The lowered tree of the document.</param>
/// <param name="Analyzers">The contributed passes for this document, in the order they run.</param>
/// <param name="Sites">Where each recorded conversion happens, by the node and implicitness the metadata names.</param>
/// <param name="FailureSites">Where each failure path happens, when the front end keeps them apart from <paramref name="Sites"/>.</param>
/// <param name="UnsoundMembers">Members that hold a source error, whose facts carry <c>UnsoundRegion</c>.</param>
public sealed record PostLoweringDocument(
    string Document,
    Node Root,
    IReadOnlyList<INodeAnalyzer> Analyzers,
    IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> Sites,
    IReadOnlyDictionary<NodeId, ConversionSite>? FailureSites = null,
    IReadOnlySet<string>? UnsoundMembers = null);

/// <summary>What the shared post-lowering seam found in one document of a package.</summary>
/// <param name="Analysis">The shared analysis result, or null when the document could not be analyzed within the stack.</param>
/// <param name="Conversions">The conversion facts of the document.</param>
/// <param name="Failures">The failure-path facts of the document, after package resolution.</param>
/// <param name="Findings">The findings of the document.</param>
/// <param name="BoundaryCandidates">The boundary candidates of the document.</param>
/// <param name="Unsited">The <c>tree-unsited</c> entries the seam added for this document.</param>
public sealed record PostLoweringDocumentResult(
    AnalysisResult? Analysis,
    IReadOnlyList<ConversionFact> Conversions,
    IReadOnlyList<FailurePathFact> Failures,
    IReadOnlyList<AnalysisFinding> Findings,
    IReadOnlyList<BoundaryCandidateFact> BoundaryCandidates,
    IReadOnlyList<CoverageLedgerEntry> Unsited);

/// <summary>The package result of <see cref="PostLoweringIngestion.IngestPackage"/> and its per-document breakdown.</summary>
public sealed record PostLoweringPackageResult(IngestResult Result, IReadOnlyList<PostLoweringDocumentResult> Documents);

public static partial class PostLoweringIngestion {
    /// <summary>
    /// The shared post-lowering path for a front end that lowers each document to its own tree. It runs every
    /// document's contributed analyzers with the shared conversion and failure-path passes, resolves failure-path
    /// summaries across all documents of the package, and maps every recorded conversion, failure path, finding,
    /// callable and boundary candidate through its document's site map. A node with no site is an explicit
    /// <c>tree-unsited</c> coverage entry and publishes no fact; a document whose analysis runs out of stack or fails
    /// is a <c>too-complex</c> or <c>lowering-failed</c> ledger entry and is left out, while the rest of the package
    /// still reports.
    /// </summary>
    /// <param name="extraContractFields">Contract fields that a front end derives outside the trees, such as schema columns.</param>
    /// <param name="contractFieldUnsitedCode">The coverage code for a contract field whose node has no usable source location.</param>
    public static PostLoweringPackageResult IngestPackage(
        IReadOnlyList<PostLoweringDocument> documents, ITypeSystem typeSystem, SourcePackage package,
        string producer, IEnumerable<CoverageLedgerEntry> ledger, Func<CoverageLedger, int?>? members = null,
        bool includeExplicit = false, Func<ConversionMetadata, bool>? includeConversion = null,
        IEnumerable<ContractFieldFact>? extraContractFields = null,
        string contractFieldUnsitedCode = "tree-unsited",
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(typeSystem);
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(producer);
        ArgumentNullException.ThrowIfNull(ledger);
        var entries = new List<CoverageLedgerEntry>(ledger);
        var analyses = new AnalysisResult?[documents.Count];
        var conversions = new List<ConversionFact>[documents.Count];
        var failures = new List<FailurePathFact>[documents.Count];
        var findings = new List<AnalysisFinding>[documents.Count];
        var boundaries = new List<BoundaryCandidateFact>[documents.Count];
        var unsited = new List<CoverageLedgerEntry>[documents.Count];
        var contractFields = new List<ContractFieldFact>[documents.Count];
        for (var i = 0; i < documents.Count; i++) {
            cancellationToken.ThrowIfCancellationRequested();
            conversions[i] = [];
            failures[i] = [];
            findings[i] = [];
            boundaries[i] = [];
            unsited[i] = [];
            contractFields[i] = [];
            var document = documents[i] ?? throw new ArgumentException("A package document is missing.", nameof(documents));
            ArgumentException.ThrowIfNullOrWhiteSpace(document.Document, nameof(document));
            ArgumentNullException.ThrowIfNull(document.Root, nameof(document));
            ArgumentNullException.ThrowIfNull(document.Analyzers, nameof(document));
            ArgumentNullException.ThrowIfNull(document.Sites, nameof(document));
            foreach (var analyzer in document.Analyzers)
                ArgumentNullException.ThrowIfNull(analyzer, nameof(document));
            try {
                analyses[i] = SharedPackageAnalysis.Analyze(document.Root, typeSystem, [.. document.Analyzers]);
            }
            catch (Exception exception) when (exception is not OperationCanceledException) {
                var code = exception is InsufficientExecutionStackException
                    ? "too-complex" : "lowering-failed:" + exception.GetType().Name;
                unsited[i].Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "document", code, document.Document));
                continue;
            }
            var analysis = analyses[i]!;
            contractFields[i] = ContractFields(
                analysis, package.Language, document.Document, unsited[i], contractFieldUnsitedCode);
            var diagnostics = new Dictionary<NodeId, Queue<Poly.AbstractSyntax.Analysis.Diagnostic>>();
            foreach (var diagnostic in analysis.Diagnostics.Where(static item => item.Code == "CNV0001")) {
                if (!diagnostics.TryGetValue(diagnostic.Node.Id, out var queue))
                    diagnostics[diagnostic.Node.Id] = queue = new();
                queue.Enqueue(diagnostic);
            }
            Poly.AbstractSyntax.Analysis.Diagnostic? TakeDiagnostic(Node node) {
                var effective = analysis.GetEffectiveNode(node);
                foreach (var candidate in new[] { node.Id, effective.Id }.Distinct()) {
                    if (diagnostics.TryGetValue(candidate, out var queue) && queue.Count > 0)
                        return queue.Dequeue();
                }
                return null;
            }
            foreach (var conversion in analysis.GetConversions()) {
                cancellationToken.ThrowIfCancellationRequested();
                if ((conversion.IsExplicit && !includeExplicit)
                    || (includeConversion is not null && !includeConversion(conversion)))
                    continue;
                if (!document.Sites.TryGetValue((conversion.Node.Id, conversion.IsImplicit), out var site)) {
                    var location = conversion.Span ?? conversion.Node.Location;
                    unsited[i].Add(new CoverageLedgerEntry(
                        CoverageEntryKind.ConstructNotWalked, $"conversion-node:{conversion.Node.GetType().Name}", "tree-unsited",
                        document.Document, location is { } located ? SourceSpan.From(document.Document, located) : null, null));
                    continue;
                }
                var fact = ConversionFactAdapter.From(conversion, typeSystem, package.Language, site.Span, site.Name, site.Member);
                if (site.Member is not null && document.UnsoundMembers?.Contains(site.Member) == true)
                    fact = new ConversionFact(fact.Language, fact.Span, fact.SourceType, fact.TargetType, fact.Kind,
                        fact.IsImplicit, fact.Site, fact.InnerKind, fact.Category,
                        fact.Traits | ConversionTraits.UnsoundRegion, fact.Method, fact.Member, fact.Constant, fact.Occurrence);
                conversions[i].Add(fact);
                if (TakeDiagnostic(conversion.Node) is { } diagnostic)
                    findings[i].Add(AnalysisFinding.ForConversion(fact, diagnostic.Code ?? "CNV0001",
                        diagnostic.Severity switch {
                            Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Warning => "warning",
                            Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Information => "information",
                            Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Hint => "hint",
                            _ => throw new InvalidOperationException("A conversion diagnostic has an unsupported severity."),
                        }, diagnostic.Message));
            }
            foreach (var candidate in analysis.GetBoundaryCandidates()) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!document.Sites.TryGetValue((candidate.Node.Id, true), out var site)) {
                    var location = candidate.Node.Location;
                    unsited[i].Add(new CoverageLedgerEntry(
                        CoverageEntryKind.ConstructNotWalked, $"boundary-node:{candidate.Node.GetType().Name}", "tree-unsited",
                        document.Document, location is { } located ? SourceSpan.From(document.Document, located) : null,
                        candidate.Member));
                    continue;
                }
                var callableId = candidate.Caller?.Id
                    ?? new FailureCallable(package.Language, candidate.Member, []).Id;
                boundaries[i].Add(new BoundaryCandidateFact(
                    package.Language, site.Span, candidate.Site, site.Member ?? candidate.Member,
                    callableId, candidate.SinkKind, candidate.CommandKind, candidate.CommandText,
                    candidate.SinkArgumentCount, candidate.Awaited, candidate.Returned, candidate.DiscardedTask,
                    candidate.AsyncVoidEnclosing, candidate.CatchContext, candidate.Handler));
            }
        }

        var catalogs = analyses
            .Select(static analysis => analysis?.GetModuleMetadata<FailurePathCatalogMetadata>())
            .OfType<FailurePathCatalogMetadata>()
            .ToList();
        var resolution = catalogs.Count > 0 ? FailurePathSummarizer.Resolve(catalogs) : null;
        if (resolution is not null) {
            var nodeDocuments = new Dictionary<NodeId, int>();
            for (var i = 0; i < documents.Count; i++) {
                foreach (var key in documents[i].Sites.Keys)
                    nodeDocuments[key.Node] = i;
                var stack = new Stack<Node>();
                stack.Push(documents[i].Root);
                while (stack.Count > 0) {
                    var node = stack.Pop();
                    nodeDocuments[node.Id] = i;
                    foreach (var child in node.Children)
                        stack.Push(child);
                }
            }
            foreach (var failure in resolution.Findings) {
                cancellationToken.ThrowIfCancellationRequested();
                if (nodeDocuments.TryGetValue(failure.Node.Id, out var index)) {
                    AddFailure(index, failure);
                }
                else {
                    entries.Add(new CoverageLedgerEntry(
                        CoverageEntryKind.ConstructNotWalked, $"failure-node:{failure.Node.GetType().Name}", "tree-unsited"));
                }
            }
        }
        else {
            for (var i = 0; i < documents.Count; i++) {
                if (analyses[i] is not { } analysis)
                    continue;
                foreach (var failure in analysis.GetFailurePaths()) {
                    cancellationToken.ThrowIfCancellationRequested();
                    AddFailure(i, failure);
                }
            }
        }
        var callables = resolution?.Callables.Select(CallableFactAdapter.From).ToList() ?? [];

        var documentResults = new PostLoweringDocumentResult[documents.Count];
        var allConversions = new List<ConversionFact>();
        var allFailures = new List<FailurePathFact>();
        var allFindings = new List<AnalysisFinding>();
        var allBoundaries = new List<BoundaryCandidateFact>();
        var allContractFields = new List<ContractFieldFact>();
        if (extraContractFields is not null)
            allContractFields.AddRange(extraContractFields);
        for (var i = 0; i < documents.Count; i++) {
            cancellationToken.ThrowIfCancellationRequested();
            entries.AddRange(unsited[i]);
            documentResults[i] = new PostLoweringDocumentResult(
                analyses[i], conversions[i], failures[i], findings[i], boundaries[i], unsited[i]);
            allConversions.AddRange(conversions[i]);
            allFailures.AddRange(failures[i]);
            allFindings.AddRange(findings[i]);
            allBoundaries.AddRange(boundaries[i]);
            allContractFields.AddRange(contractFields[i]);
        }
        var coverage = new CoverageLedger(entries);
        var result = new IngestResult(package, producer, allConversions, coverage, members?.Invoke(coverage),
            allFailures, allFindings, callables, allBoundaries, contractFields: allContractFields);
        return new PostLoweringPackageResult(result, documentResults);

        void AddFailure(int index, FailurePathMetadata failure) {
            var document = documents[index];
            if (!TryFailureSite(document, failure.Node.Id, out var site)) {
                var location = failure.Node.Location;
                unsited[index].Add(new CoverageLedgerEntry(
                    CoverageEntryKind.ConstructNotWalked, $"failure-node:{failure.Node.GetType().Name}", "tree-unsited",
                    document.Document, location is { } located ? SourceSpan.From(document.Document, located) : null, null));
                return;
            }
            var fact = FailurePathFactAdapter.From(failure, package.Language, site.Span, site.Member);
            if (site.Member is not null && document.UnsoundMembers?.Contains(site.Member) == true)
                fact = new FailurePathFact(fact.Language, fact.Span, fact.Member, fact.Kind, fact.Site, fact.Category,
                    fact.Handler, fact.Propagation, fact.Crossing, fact.Traits | FailurePathTraits.UnsoundRegion,
                    fact.Code, fact.Severity, fact.Message, fact.Transaction, fact.Occurrence);
            failures[index].Add(fact);
            findings[index].Add(AnalysisFinding.ForFailure(fact));
        }
    }

    private static bool TryFailureSite(PostLoweringDocument document, NodeId node, out ConversionSite site) {
        if (document.FailureSites is not null)
            return document.FailureSites.TryGetValue(node, out site!);
        return document.Sites.TryGetValue((node, true), out site!);
    }
}
