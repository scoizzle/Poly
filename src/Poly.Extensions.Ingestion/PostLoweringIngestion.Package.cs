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
    private sealed record DocumentInput(
        string? Document,
        string? ContractFieldFallback,
        Node Root,
        IReadOnlyList<INodeAnalyzer> Analyzers,
        IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> Sites,
        IReadOnlyDictionary<NodeId, ConversionSite>? FailureSites,
        IReadOnlySet<string>? UnsoundMembers,
        bool CatchAnalysisFailure,
        bool RefuseUnsitedConversion);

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
        string contractFieldUnsitedCode = TreeUnsitedCode,
        IEnumerable<SourceMember>? searchedMembers = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(typeSystem);
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(producer);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentException.ThrowIfNullOrWhiteSpace(contractFieldUnsitedCode, nameof(contractFieldUnsitedCode));
        var inputs = new DocumentInput[documents.Count];
        for (var i = 0; i < documents.Count; i++) {
            var document = documents[i] ?? throw new ArgumentException("A package document is missing.", nameof(documents));
            ArgumentException.ThrowIfNullOrWhiteSpace(document.Document, nameof(document));
            ArgumentNullException.ThrowIfNull(document.Root, nameof(document));
            ArgumentNullException.ThrowIfNull(document.Analyzers, nameof(document));
            ArgumentNullException.ThrowIfNull(document.Sites, nameof(document));
            foreach (var analyzer in document.Analyzers)
                ArgumentNullException.ThrowIfNull(analyzer, nameof(document));
            inputs[i] = new DocumentInput(
                document.Document, document.Document, document.Root, [.. document.Analyzers], document.Sites,
                document.FailureSites, document.UnsoundMembers, CatchAnalysisFailure: true, RefuseUnsitedConversion: false);
        }
        return IngestCore(
            inputs, typeSystem, package, producer, ledger, members, includeExplicit, includeConversion,
            extraContractFields, contractFieldUnsitedCode, searchedMembers, cancellationToken);
    }

    private static PostLoweringPackageResult IngestCore(
        IReadOnlyList<DocumentInput> inputs, ITypeSystem typeSystem, SourcePackage package,
        string producer, IEnumerable<CoverageLedgerEntry> ledger, Func<CoverageLedger, int?>? members,
        bool includeExplicit, Func<ConversionMetadata, bool>? includeConversion,
        IEnumerable<ContractFieldFact>? extraContractFields, string contractFieldUnsitedCode,
        IEnumerable<SourceMember>? searchedMembers,
        CancellationToken cancellationToken) {
        var entries = ledger.ToList();
        var analyses = new AnalysisResult?[inputs.Count];
        var conversions = new List<ConversionFact>[inputs.Count];
        var failures = new List<FailurePathFact>[inputs.Count];
        var findings = new List<AnalysisFinding>[inputs.Count];
        var boundaries = new List<BoundaryCandidateFact>[inputs.Count];
        var unsited = new List<CoverageLedgerEntry>[inputs.Count];
        var contractFields = new List<ContractFieldFact>[inputs.Count];
        for (var i = 0; i < inputs.Count; i++) {
            cancellationToken.ThrowIfCancellationRequested();
            conversions[i] = [];
            failures[i] = [];
            findings[i] = [];
            boundaries[i] = [];
            unsited[i] = [];
            contractFields[i] = [];
            var input = inputs[i];
            try {
                analyses[i] = SharedPackageAnalysis.Analyze(input.Root, typeSystem, [.. input.Analyzers]);
            }
            catch (Exception exception) when (input.CatchAnalysisFailure && exception is not OperationCanceledException) {
                var code = exception is InsufficientExecutionStackException
                    ? "too-complex" : "lowering-failed:" + exception.GetType().Name;
                unsited[i].Add(new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "document", code, input.Document));
                continue;
            }
            var analysis = analyses[i]!;
            if (analysis.GetModuleMetadata<CoverageLedgerMetadata>() is { } ledgerMetadata) {
                foreach (var entry in ledgerMetadata.Entries) {
                    cancellationToken.ThrowIfCancellationRequested();
                    entries.Add(entry);
                }
            }
            contractFields[i] = ContractFields(
                analysis, package.Language, input.ContractFieldFallback, unsited[i], contractFieldUnsitedCode);
            if (analysis.GetModuleMetadata<NullabilityCoverageMetadata>() is { } nullabilityCoverage) {
                foreach (var site in nullabilityCoverage.Sites) {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (TryFailureSite(input, site.Node.Id, out var siteLocation)) {
                        entries.Add(new CoverageLedgerEntry(
                            CoverageEntryKind.ConstructNotWalked, site.Construct, site.Code,
                            siteLocation.Span.Document, siteLocation.Span, siteLocation.Member));
                    }
                    else {
                        entries.Add(new CoverageLedgerEntry(
                            CoverageEntryKind.ConstructNotWalked, site.Construct, site.Code,
                            input.Document, SpanOf(input.Document, site.Node.Location), null));
                    }
                }
            }
            var diagnostics = new Dictionary<NodeId, List<Poly.AbstractSyntax.Analysis.Diagnostic>>();
            foreach (var diagnostic in analysis.Diagnostics.Where(static item => item.Code is "CNV0001" or "CNV0002")) {
                if (!diagnostics.TryGetValue(diagnostic.Node.Id, out var list))
                    diagnostics[diagnostic.Node.Id] = list = [];
                list.Add(diagnostic);
            }
            var overflowDiagnostics = analysis.Diagnostics
                .Where(static item => item.Code == "CNV0003")
                .ToList();
            static bool MatchesDiagnostic(
                Poly.Interpretation.Analysis.Semantics.ConversionMetadata conversion,
                Poly.AbstractSyntax.Analysis.Diagnostic diagnostic) {
                var prefix = conversion.IsImplicit
                    ? $"implicit conversion from '{conversion.SourceType.FullName}' to '{conversion.TargetType.FullName}'"
                    : $"explicit cast from '{conversion.SourceType.FullName}' to '{conversion.TargetType.FullName}'";
                return diagnostic.Message.StartsWith(prefix, StringComparison.Ordinal);
            }
            Poly.AbstractSyntax.Analysis.Diagnostic? TakeDiagnostic(
                Poly.Interpretation.Analysis.Semantics.ConversionMetadata conversion) {
                var node = conversion.Node;
                var effective = analysis.GetEffectiveNode(node);
                foreach (var candidate in new[] { node.Id, effective.Id }.Distinct()) {
                    if (!diagnostics.TryGetValue(candidate, out var list))
                        continue;
                    var index = list.FindIndex(item => MatchesDiagnostic(conversion, item));
                    if (index < 0)
                        continue;
                    var match = list[index];
                    list.RemoveAt(index);
                    return match;
                }
                return null;
            }
            foreach (var conversion in analysis.GetConversions()) {
                cancellationToken.ThrowIfCancellationRequested();
                if ((conversion.IsExplicit && !includeExplicit)
                    || (includeConversion is not null && !includeConversion(conversion)))
                    continue;
                if (!input.Sites.TryGetValue((conversion.Node.Id, conversion.IsImplicit), out var site)) {
                    if (input.RefuseUnsitedConversion)
                        throw new InvalidOperationException(
                            $"The conversion from {conversion.SourceType.Name} to {conversion.TargetType.Name} has no site.");
                    var location = conversion.Span ?? conversion.Node.Location;
                    unsited[i].Add(new CoverageLedgerEntry(
                        CoverageEntryKind.ConstructNotWalked, $"conversion-node:{conversion.Node.GetType().Name}",
                        TreeUnsitedCode, input.Document, SpanOf(input.Document, location), null));
                    continue;
                }
                var fact = ConversionFactAdapter.From(conversion, typeSystem, package.Language, site.Span, site.Name, site.Member);
                if (conversion.ExplicitCastSuppressed)
                    fact = fact with { LossSuppressed = true };
                if (site.Member is not null && input.UnsoundMembers?.Contains(site.Member) == true)
                    fact = new ConversionFact(fact.Language, fact.Span, fact.SourceType, fact.TargetType, fact.Kind,
                        fact.IsImplicit, fact.Site, fact.InnerKind, fact.Category,
                        fact.Traits | ConversionTraits.UnsoundRegion, fact.Method, fact.Member, fact.Constant, fact.Occurrence) {
                        LossSuppressed = fact.LossSuppressed,
                    };
                conversions[i].Add(fact);
                if (TakeDiagnostic(conversion) is { } diagnostic)
                    findings[i].Add(AnalysisFinding.ForConversion(fact, diagnostic.Code ?? "CNV0001",
                        diagnostic.Severity switch {
                            Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Warning => "warning",
                            Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Information => "information",
                            Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Hint => "hint",
                            _ => throw new InvalidOperationException("A conversion diagnostic has an unsupported severity."),
                        }, diagnostic.Message));
            }
            var overflowSites = new HashSet<string>(StringComparer.Ordinal);
            foreach (var diagnostic in overflowDiagnostics.Where(_ => includeExplicit)) {
                cancellationToken.ThrowIfCancellationRequested();
                var node = diagnostic.Node;
                ConversionSite? site = input.Sites.TryGetValue((node.Id, true), out var foundSite)
                    ? foundSite
                    : input.Sites.TryGetValue((node.Id, false), out var explicitSite) ? explicitSite : null;
                var span = site?.Span ?? SpanOf(input.Document, node.Location);
                if (span is null) {
                    unsited[i].Add(new CoverageLedgerEntry(
                        CoverageEntryKind.ConstructNotWalked, $"overflow-node:{node.GetType().Name}",
                        TreeUnsitedCode, input.Document));
                    continue;
                }
                var resolved = analysis.GetResolvedType(node);
                var spelled = resolved is null ? "arithmetic" : typeSystem.Spell(resolved) ?? resolved.FullName;
                var fact = new ConversionFact(package.Language, span, spelled, spelled, ConversionKind.Numeric,
                    false, ConversionSites.Operand, Category: "csharp.numeric.overflow",
                    Traits: ConversionTraits.Lossy, Member: site?.Member);
                if (!overflowSites.Add(fact.Id))
                    continue;
                conversions[i].Add(fact);
                findings[i].Add(AnalysisFinding.ForConversion(fact, diagnostic.Code ?? "CNV0003", "hint", diagnostic.Message));
            }
            foreach (var candidate in analysis.GetBoundaryCandidates()) {
                cancellationToken.ThrowIfCancellationRequested();
                if (!input.Sites.TryGetValue((candidate.Node.Id, true), out var site)) {
                    var location = candidate.Node.Location;
                    unsited[i].Add(new CoverageLedgerEntry(
                        CoverageEntryKind.ConstructNotWalked, $"boundary-node:{candidate.Node.GetType().Name}",
                        TreeUnsitedCode, input.Document, SpanOf(input.Document, location), candidate.Member));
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
            for (var i = 0; i < inputs.Count; i++) {
                foreach (var key in inputs[i].Sites.Keys)
                    nodeDocuments[key.Node] = i;
                var stack = new Stack<Node>();
                stack.Push(inputs[i].Root);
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
                        CoverageEntryKind.ConstructNotWalked, $"failure-node:{failure.Node.GetType().Name}", TreeUnsitedCode));
                }
            }
        }
        else {
            for (var i = 0; i < inputs.Count; i++) {
                if (analyses[i] is not { } analysis)
                    continue;
                foreach (var failure in analysis.GetFailurePaths()) {
                    cancellationToken.ThrowIfCancellationRequested();
                    AddFailure(i, failure);
                }
            }
        }
        var callables = resolution?.Callables.Select(CallableFactAdapter.From).ToList() ?? [];

        var documentResults = new PostLoweringDocumentResult[inputs.Count];
        var allConversions = new List<ConversionFact>();
        var allFailures = new List<FailurePathFact>();
        var allFindings = new List<AnalysisFinding>();
        var allBoundaries = new List<BoundaryCandidateFact>();
        var allContractFields = new List<ContractFieldFact>();
        for (var i = 0; i < inputs.Count; i++) {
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
        if (extraContractFields is not null)
            allContractFields.AddRange(extraContractFields);
        var coverage = new CoverageLedger(entries);
        var result = new IngestResult(package, producer, allConversions, coverage, members?.Invoke(coverage),
            allFailures, allFindings, callables, allBoundaries, contractFields: allContractFields,
            searchedMembers: searchedMembers);
        return new PostLoweringPackageResult(result, documentResults);

        void AddFailure(int index, FailurePathMetadata failure) {
            var input = inputs[index];
            if (!TryFailureSite(input, failure.Node.Id, out var site)) {
                var location = failure.Node.Location;
                unsited[index].Add(new CoverageLedgerEntry(
                    CoverageEntryKind.ConstructNotWalked, $"failure-node:{failure.Node.GetType().Name}",
                    TreeUnsitedCode, input.Document, SpanOf(input.Document, location), null));
                return;
            }
            var fact = FailurePathFactAdapter.From(failure, package.Language, site.Span, site.Member);
            if (site.Member is not null && input.UnsoundMembers?.Contains(site.Member) == true)
                fact = new FailurePathFact(fact.Language, fact.Span, fact.Member, fact.Kind, fact.Site, fact.Category,
                    fact.Handler, fact.Propagation, fact.Crossing, fact.Traits | FailurePathTraits.UnsoundRegion,
                    fact.Code, fact.Severity, fact.Message, fact.Transaction, fact.Occurrence);
            failures[index].Add(fact);
            findings[index].Add(AnalysisFinding.ForFailure(fact));
        }
    }

    private static bool TryFailureSite(DocumentInput input, NodeId node, out ConversionSite site) {
        if (input.FailureSites is not null)
            return input.FailureSites.TryGetValue(node, out site!);
        return input.Sites.TryGetValue((node, true), out site!);
    }

    private static SourceSpan? SpanOf(string? document, SourceLocation? location) =>
        document is not null && location is { } located ? SourceSpan.From(document, located) : null;
}