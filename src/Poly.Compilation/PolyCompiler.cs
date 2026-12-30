
using System.Diagnostics;
using Poly.Diagnostics;

using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Extensions.Dsl;
using Poly.Grammar;

namespace Poly.Compilation;

/// <summary>The outcome of one compile: every diagnostic, and the emitted files on success.</summary>
public sealed record CompileResult(
    string File,
    string? DomainName,
    IReadOnlyList<CompileDiagnostic> Diagnostics,
    IReadOnlyList<(string FileName, string Source)> Files,
    Domain? Domain,
    AnalysisResult? Analysis,
    DomainSession? Session,
    ArtifactCatalog? Catalog) {
    public bool Succeeded => !Diagnostics.Any(d => d.IsError);

    /// <summary>
    /// The analysis reports from this compile's own produced catalog: the VM analysis report and
    /// the catalog-reference report when one was emitted. Never read from shared session state.
    /// </summary>
    public IReadOnlyList<AnalysisReport> Reports { get; init; } = [];

    /// <summary>
    /// Contract-event handler interfaces whose producer dispatch was printed async because a bound
    /// subscriber action needs an async host. Empty for ordinary synchronous events.
    /// </summary>
    public IReadOnlySet<string> AsyncSubscriptionHookInterfaces { get; init; } =
        new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Subscriber-only subscription hooks composed across the workspace, in deterministic order.
    /// Producer domains lower their hook interfaces from these; hosts generate one adapter per hook.
    /// </summary>
    public IReadOnlyList<Poly.DomainModeling.Analysis.SubscriptionHook> SubscriptionHooks { get; init; } = [];
}

/// <summary>
/// Drives <see cref="DomainSession"/> for one document: Header → Load → Parse → Evolve →
/// Analyze → Lower → Produce. It calls the session; it holds no analyzer or lowering of its
/// own. The libraries a document loads are the ones <see cref="LibrarySelection.Resolve"/> picks
/// from the caller's <see cref="SessionOptions"/>; the compiler never switches on an id.
/// </summary>
public sealed class PolyCompiler {
    private const string VmReportType = "vm-analysis-report";
    private const string CatalogReportType = "catalog-reference-report";

    private readonly SessionOptions _options;
    private readonly IFrontEnd _frontEnd;
    private readonly object _gate = new();
    private string? _sessionKey;
    private DomainSession? _session;

    /// <summary>
    /// A compiler over <paramref name="catalog"/>, selecting libraries as
    /// <paramref name="options"/> say. The catalog is the options' catalog; naming two is a
    /// caller error.
    /// </summary>
    public PolyCompiler(LibraryCatalog catalog, SessionOptions options, IFrontEnd? frontEnd = null) {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(options);
        if (!ReferenceEquals(catalog, options.Catalog))
            throw new ArgumentException(
                "The catalog must be the one the session options resolve against.", nameof(catalog));
        _frontEnd = frontEnd ?? DslFrontEnd.Instance;
        _options = options with {
            Authoring = true,
            TargetTypeSystem = options.TargetTypeSystem ?? Poly.Extensions.CSharp.CSharpTypeSystem.Shared,
        };
    }

    /// <summary>The domain name when the document sets none. Defaults to <c>PolyDomain</c>.</summary>
    public string? DefaultDomainName { get; init; }

    /// <summary>Optional trace label for why the host runs this compile (gate, model, source-build...).</summary>
    public string? Purpose { get; init; }

    /// <summary>
    /// Compiles <paramref name="text"/>. Writes nothing; <see cref="CompileResult.Files"/> is in memory.
    /// </summary>
    /// <param name="target">
    /// The host target, or null when the host names none. A target the catalog does not declare is
    /// <c>DSL0005</c>. It is a host fact: never read from the document's <c>uses</c> line.
    /// </param>
    public CompileResult Compile(
        string text, string file = "<input>", CancellationToken cancel = default, string? target = null) {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
            return ExecutionStack.RunOnParseStack(() => CompileCore(text, file, target, cancel, produce: true));
    }

    /// <summary>Compiles text whose header the caller already parsed, so the header is not read twice.</summary>
    internal CompileResult CompileParsed(
        FrontEndDocumentResult header, string text, string file, CancellationToken cancel, string? target) {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
            return ExecutionStack.RunOnParseStack(() =>
                CompileCore(text, file, target, cancel, produce: true, parsedHeader: header));
    }

    /// <summary>
    /// Header → Load → Parse → Evolve → Analyze, without Lower or Produce. For a host that keeps
    /// the analyzed domain (a workspace) and produces later through <see cref="Produce"/>.
    /// </summary>
    public CompileResult Analyze(
        string text, string file = "<input>", CancellationToken cancel = default, string? target = null) {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
            return ExecutionStack.RunOnParseStack(() => CompileCore(text, file, target, cancel, produce: false));
    }

    /// <summary>Analyzes text whose header the caller already parsed, so the header is not read twice.</summary>
    internal CompileResult AnalyzeParsed(
        FrontEndDocumentResult header, string text, string file, CancellationToken cancel, string? target) {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
            return ExecutionStack.RunOnParseStack(() =>
                CompileCore(text, file, target, cancel, produce: false, parsedHeader: header));
    }

    /// <summary>
    /// Lower and Produce for a domain a host already analyzed on <paramref name="session"/>. The
    /// fail-closed gate <see cref="Compile"/> runs: a refusal is a diagnostic, never an exception.
    /// </summary>
    public static CompileResult Produce(
        DomainSession session, Domain domain, AnalysisResult analysis, string file = "<domain>", string? purpose = null) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        return ProduceCore(session, domain, analysis, file, FindingPlacement.NoSource, "", purpose, includeRuntimeSource: true);
    }

    /// <summary>
    /// Produce for a workspace domain whose header and source text are already in hand, so a
    /// produce finding can be placed in the authored document.
    /// </summary>
    internal static CompileResult ProduceParsed(
        DomainSession session,
        Domain domain,
        AnalysisResult analysis,
        string file,
        IFrontEnd frontEnd,
        FrontEndDocument document,
        string text,
        bool includeRuntimeSource = true) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(frontEnd);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(text);
        return ProduceCore(session, domain, analysis, file,
            new FindingPlacement(frontEnd, document, text, domain), text, purpose: null, includeRuntimeSource: includeRuntimeSource);
    }

    private static CompileResult ProduceCore(
        DomainSession session,
        Domain domain,
        AnalysisResult analysis,
        string file,
        FindingPlacement placement,
        string text,
        string? purpose = null,
        bool includeRuntimeSource = true) {
        using var span = PolyTracing.Start("compile.produce");
        span?.SetTag("domain", domain.Name);
        span?.SetTag("file", file);
        if (!string.IsNullOrEmpty(purpose))
            span?.SetTag("purpose", purpose);
        try {
            var build = new DiagnosticBuilder(file, text);
            var diags = new List<CompileDiagnostic>();
            // Lower, the lowered module's VM analysis and the C# print all recurse over the tree, so this door runs on the
            // same parse stack Compile and Analyze use: the caller's stack must not decide whether a legal document emits
            // (#882, where a 256-level policy aborted a 512 KB caller in ConstantFoldingPass).
            var outcome = ExecutionStack.RunOnParseStack(() => ProduceFiles(build, diags, session, domain, analysis, placement, includeRuntimeSource));
            var result = new CompileResult(file, domain.Name, diags, outcome.Files, domain, analysis, session, outcome.Catalog) {
                Reports = outcome.Reports,
                AsyncSubscriptionHookInterfaces = session.Options.AsyncSubscriptionHookInterfaces,
            };
            span?.SetTag("diagnostics", result.Diagnostics.Count);
            if (span is not null && !result.Succeeded) {
                var errors = result.Diagnostics.Count(d => d.IsError);
                PolyTracing.RecordError(span, errors == 1 ? "1 error diagnostic" : $"{errors} error diagnostics");
            }
            return result;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private CompileResult CompileCore(
        string text,
        string file,
        string? target,
        CancellationToken cancel,
        bool produce,
        FrontEndDocumentResult? parsedHeader = null) {
        using var span = PolyTracing.Start("compile.document");
        span?.SetTag("file", file);
        span?.SetTag("produce", produce);
        if (!string.IsNullOrEmpty(Purpose))
            span?.SetTag("purpose", Purpose);
        try {
            var result = CompileCoreBody(text, file, target, cancel, produce, parsedHeader);
            span?.SetTag("domain", result.DomainName);
            span?.SetTag("diagnostics", result.Diagnostics.Count);
            if (span is not null && !result.Succeeded) {
                var errors = result.Diagnostics.Count(d => d.IsError);
                PolyTracing.RecordError(span, errors == 1 ? "1 error diagnostic" : $"{errors} error diagnostics");
            }
            return result;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private CompileResult CompileCoreBody(
        string text,
        string file,
        string? target,
        CancellationToken cancel,
        bool produce,
        FrontEndDocumentResult? parsedHeader = null) {
        var build = new DiagnosticBuilder(file, text);
        var diags = new List<CompileDiagnostic>();
        string? domainName = null;
        CompileResult Fail() => new(file, domainName, diags, [], null, null, null, null);

        // A host misconfiguration is independent of the document: report it first and alone.
        if (_options.Catalog.TargetError(target) is { } targetError) {
            diags.Add(build.Unplaced(Severities.Error, DiagnosticCodes.UnknownTarget, targetError));
            return Fail();
        }

        // A leading UTF-8 BOM is an encoding artifact the scanner skips; strip it here too, so a
        // BOM-only document reports the same empty-document error as an empty one rather than a
        // parse attempt on an invisible character.
        var body = text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        if (string.IsNullOrWhiteSpace(body)) {
            diags.Add(build.Unplaced(Severities.Error, DiagnosticCodes.Parse, "DSL text is empty."));
            return Fail();
        }

        // The header reader positions a duplicate id; CheckExtensions keeps the DSL0003 code for it,
        // and HeaderFailure hands any other refusal (a positioned tokenizer error included) to FromGrammar.
        FrontEndDocumentResult parseOutcome;
        using (var parseSpan = PolyTracing.Start("compile.parse")) {
            parseSpan?.SetTag("file", file);
            parseSpan?.SetTag("reused", parsedHeader is not null);
            parseOutcome = parsedHeader ?? _frontEnd.ParseHeader(text);
            if (parseOutcome is FrontEndDocument headerDocument)
                parseSpan?.SetTag("uses", headerDocument.Uses.Count);
            else if (parseOutcome is FrontEndFailure tracedHeaderFailure)
                PolyTracing.RecordException(parseSpan, tracedHeaderFailure.Error);
        }
        if (parseOutcome is FrontEndFailure headerFailure) {
            diags.Add(HeaderFailure(build, headerFailure.Error));
            return Fail();
        }
        var document = parseOutcome is FrontEndDocument parsed ? parsed : throw new UnreachableException("Unreachable parse outcome.");
        cancel.ThrowIfCancellationRequested();
        if (document.Name.Length > 0)
            domainName = document.Name;

        var listed = document.Uses.Count > 0 ? document.Uses : _options.ImplicitIds;
        // A duplicate authored uses line is refused before any id is resolved, as the header parse gate always did.
        if (document.Uses.Count > 0 && document.Uses.Distinct(StringComparer.Ordinal).Count() != document.Uses.Count) {
            var duplicates = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in document.Uses) {
                if (duplicates.Add(id))
                    continue;
                diags.Add(ExtensionDiagnostic(build, document, id, occurrence: 2, Severities.Error,
                    DiagnosticCodes.DuplicateExtension, $"Domain lists extension '{id}' more than once."));
            }
            return Fail();
        }
        if (!CheckExtensions(build, document, listed, diags))
            return Fail();

        DomainSession session;
        List<DomainChange> resolved;
        var notUnderstood = NotUnderstoodLedger.Empty;
        try {
            IReadOnlyList<string> requested;
            List<string?> pins;
            using (var loadSpan = PolyTracing.Start("compile.load")) {
                loadSpan?.SetTag("uses", document.Uses.Count);
                var selectionOutcome = LibrarySelection.TryResolve(document.Uses, _options);
                if (selectionOutcome is SelectionFailure selectionFailure) {
                    diags.Add(build.Unplaced(Severities.Error, DiagnosticCodes.Refused, selectionFailure.Error.Message));
                    PolyTracing.RecordException(loadSpan, selectionFailure.Error);
                    return Fail();
                }
                requested = selectionOutcome is SelectedIds selectedIds
                    ? selectedIds.Ids
                    : throw new UnreachableException("Unreachable selection outcome.");
                if (DroppedPinError(document, requested) is { } pinError) {
                    diags.Add(build.Unplaced(Severities.Error, DiagnosticCodes.Parse, pinError));
                    PolyTracing.RecordError(loadSpan, pinError);
                    return Fail();
                }
                // The resolver sees the ids the session loads, so the domain's extension facts, the
                // primitives they seed and their contract surfaces agree with the session whether
                // the document or the host named them.
                pins = PinsFor(document, requested);
                var cachedSession = _session;
                var sessionOutcome = TrySessionFor(requested, target);
                if (sessionOutcome is SessionLoadFailure sessionFailure) {
                    diags.Add(build.Unplaced(Severities.Error, DiagnosticCodes.Refused, sessionFailure.Error.Message));
                    PolyTracing.RecordException(loadSpan, sessionFailure.Error);
                    return Fail();
                }
                session = sessionOutcome is DomainSession loaded
                    ? loaded
                    : throw new UnreachableException("Unreachable session outcome.");
                loadSpan?.SetTag("library.count", requested.Count);
                loadSpan?.SetTag("cached", ReferenceEquals(cachedSession, session));
            }
            cancel.ThrowIfCancellationRequested();
            FrontEndResolveResult resolveOutcome;
            using (var resolveSpan = PolyTracing.Start("compile.resolve")) {
                resolveSpan?.SetTag("uses", requested.Count);
                resolveOutcome = _frontEnd.Resolve(document, requested, pins, session);
                if (resolveOutcome is FrontEndChanges resolvedChanges)
                    resolveSpan?.SetTag("changes", resolvedChanges.Items.Count);
                else if (resolveOutcome is FrontEndFailure tracedResolveFailure)
                    PolyTracing.RecordException(resolveSpan, tracedResolveFailure.Error);
            }
            if (resolveOutcome is FrontEndFailure resolveFailure) {
                diags.Add(resolveFailure.Error is GrammarException grammar
                    ? FromGrammar(build, grammar)
                    : build.Unplaced(Severities.Error, DiagnosticCodes.Parse, resolveFailure.Error.Message));
                return Fail();
            }
            if (resolveOutcome is not FrontEndChanges domainChanges)
                throw new UnreachableException("Unreachable resolve outcome.");
            resolved = [.. domainChanges.Items];
            notUnderstood = domainChanges.NotUnderstood;
        }
        catch (OperationCanceledException) {
            throw;
        }
        // BOUNDARY: the expected library-selection and session failures are returned above; this reports
        // only a genuinely unexpected failure (a throwing library registration, a bug) as a diagnostic.
        catch (Exception ex) {
            diags.Add(build.Unplaced(Severities.Error, DiagnosticCodes.Refused, ex.Message));
            return Fail();
        }
        var changes = resolved;

        if (changes.Count == 0) {
            diags.Add(build.Unplaced(Severities.Error, DiagnosticCodes.Parse, "No domain changes parsed from the DSL text."));
            return Fail();
        }

        domainName = changes.OfType<SetDomainNameChange>().FirstOrDefault()?.Name ?? DefaultDomainName ?? "PolyDomain";
        var seedDomain = new Domain(domainName, []) { NotUnderstood = notUnderstood };
        EvolutionResult outcome;
        try {
            using var evolveSpan = PolyTracing.Start("compile.evolve");
            evolveSpan?.SetTag("domain", domainName);
            evolveSpan?.SetTag("changes", changes.Count);
            try {
                outcome = new DomainEvolution(seedDomain).ApplyAndAnalyze(changes, session: session);
                evolveSpan?.SetTag("succeeded", outcome.Succeeded);
                evolveSpan?.SetTag("diagnostics", outcome.Analysis.Diagnostics.Count);
                if (!outcome.Succeeded)
                    PolyTracing.RecordError(evolveSpan, "evolution or domain analysis failed");
            }
            catch (Exception ex) {
                PolyTracing.RecordException(evolveSpan, ex);
                throw;
            }
        }
        catch (Exception ex) {
            diags.Add(build.Unplaced(Severities.Error, DiagnosticCodes.Refused, $"Evolution failed: {ex.Message}"));
            return Fail();
        }
        cancel.ThrowIfCancellationRequested();

        var analysisDiagnostics = outcome.Analysis.Diagnostics;
        var root = outcome.Root;
        Domain? placing = root;
        if (!outcome.Succeeded) {
            // A rejected proposal returns the seed root, so the nodes analysis reported are not
            // under it. Re-run mutation and analysis on the proposal to get a root they are under.
            placing = null;
            var applied = new DomainEvolution(seedDomain).Apply(changes, session: session);
            if (applied.Succeeded) {
                var again = session.Analyze(applied.Root);
                if (again.Diagnostics.Count == analysisDiagnostics.Count) {
                    analysisDiagnostics = again.Diagnostics;
                    placing = applied.Root;
                }
            }
        }

        var analysisPlacement = placing is null ? null : new AnalysisPlacement(placing);
        foreach (var diagnostic in analysisDiagnostics)
            diags.Add(PlaceAnalysis(build, document, text, analysisPlacement, domainName, diagnostic));
        foreach (var mutation in outcome.MutationErrors)
            diags.Add(build.Unplaced(Severities.Error, DiagnosticCodes.Refused, mutation, domainName));

        if (!outcome.Succeeded) {
            if (!diags.Any(d => d.IsError))
                diags.Add(build.Unplaced(Severities.Error, DiagnosticCodes.Refused, "Analysis rejected the domain.", domainName));
            return new CompileResult(file, domainName, diags, [], null, outcome.Analysis, session, null);
        }

        if (!produce)
            return new CompileResult(file, domainName, diags, [], outcome.Root, outcome.Analysis, session, null) {
                AsyncSubscriptionHookInterfaces = session.Options.AsyncSubscriptionHookInterfaces,
            };

        // A contributor never runs over an analysis that already has errors (returned above).
        var placement = new FindingPlacement(_frontEnd, document, text, outcome.Root);
        var produced = ProduceFiles(build, diags, session, outcome.Root, outcome.Analysis, placement, includeRuntimeSource: true);
        return new CompileResult(file, domainName, diags, produced.Files, outcome.Root, outcome.Analysis, session, produced.Catalog) {
            Reports = produced.Reports,
            AsyncSubscriptionHookInterfaces = session.Options.AsyncSubscriptionHookInterfaces,
        };
    }

    /// <summary>The source document a produce-stage finding can be located in; null members when no text exists.</summary>
    private sealed record FindingPlacement(IFrontEnd? FrontEnd, FrontEndDocument? Document, string Text, Domain? Root) {
        public static FindingPlacement NoSource { get; } = new(null, null, "", null);
    }

    /// <summary>The immutable output of one produce run: its files, its own catalog, and its reports.</summary>
    private sealed record ProduceOutcome(
        IReadOnlyList<(string FileName, string Source)> Files,
        ArtifactCatalog Catalog,
        IReadOnlyList<AnalysisReport> Reports);

    /// <summary>
    /// The fail-closed Lower/VM gate: Emit lowers, analyzes the module, and produces. Findings from
    /// the VM and catalog-reference reports join <paramref name="diags"/>; files come back only
    /// when nothing in <paramref name="diags"/> is an error. Every report is read from the catalog
    /// this run emitted, never from the session's shared last-catalog view.
    /// </summary>
    private static ProduceOutcome ProduceFiles(
        DiagnosticBuilder build,
        List<CompileDiagnostic> diags,
        DomainSession session,
        Domain domain,
        AnalysisResult analysis,
        FindingPlacement placement,
        bool includeRuntimeSource) {
        IReadOnlyList<(string FileName, string Source)> files = [];
        EmitResult? emitted = null;
        Exception? refusal = null;
        try {
            emitted = session.EmitToCatalog(
                domain, analysis.RequireClean(), session.Options.AsyncSubscriptionHookInterfaces,
                includeRuntimeSource: includeRuntimeSource);
            files = emitted.Files;
        }
        catch (OperationCanceledException) {
            throw;
        }
        catch (Exception ex) {
            refusal = ex;
        }

        var catalog = emitted?.Catalog ?? new ArtifactCatalog();
        var vmErrors = false;
        foreach (var finding in ReportOf(catalog, domain.Name, VmReportType)) {
            diags.Add(FromFinding(build, finding, placement));
            vmErrors |= finding.Severity == DiagnosticSeverity.Error;
        }
        foreach (var finding in ReportOf(catalog, domain.Name, CatalogReportType))
            diags.Add(FromFinding(build, finding, placement));
        foreach (var artifact in catalog.Artifacts) {
            if (artifact.Descriptor.Id.Type != ArtifactRefusal.ArtifactType)
                continue;
            if (artifact.Payload is ArtifactRefusal artifactRefusal)
                diags.Add(FromRefusal(build, artifactRefusal, placement));
        }
        if (emitted?.Refusal is { Count: > 0 } emitRefusal && !vmErrors)
            diags.Add(build.Unplaced(Severities.Error, DiagnosticCodes.Refused, emitRefusal[0], domain.Name));
        if (refusal is not null && !vmErrors)
            diags.Add(build.Unplaced(Severities.Error, DiagnosticCodes.Refused, refusal.Message, domain.Name));

        var reports = ReportsOf(catalog, domain.Name);
        var cleanFiles = refusal is null
            && (emitted?.Refusal is null || emitted.Refusal.Count == 0)
            && !diags.Any(d => d.IsError)
            ? files
            : [];
        return new ProduceOutcome(cleanFiles, catalog, reports);
    }

    private static IReadOnlyList<AnalysisReport> ReportsOf(ArtifactCatalog catalog, string domain)
    {
        var reports = new List<AnalysisReport>();
        foreach (var type in new[] { VmReportType, CatalogReportType })
            if (catalog.Find(ArtifactId.Create([domain], type))?.Payload is AnalysisReport report)
                reports.Add(report);
        return reports;
    }

    private SessionLoadResult TrySessionFor(IReadOnlyList<string> ids, string? target) {
        var key = string.Join('\n', ids) + "\ntarget:" + (target ?? "");
        if (_session is not null && _sessionKey == key)
            return _session;
        switch (LibrarySelection.TryLoad(ids, _options)) {
            case SessionLoadFailure failure:
                return failure;
            case DomainSession loaded:
                var session = loaded.WithTarget(target);
                _session = session;
                _sessionKey = key;
                return session;
        }
        throw new UnreachableException("Unreachable session load outcome.");
    }

    /// <summary>
    /// Authored pins follow their id, not their position: selection may drop, replace or add ids,
    /// which shifts the ones after. A selected id the document did not write has no pin.
    /// </summary>
    private static List<string?> PinsFor(FrontEndDocument document, IReadOnlyList<string> ids) =>
        ids.Select(id => {
            var authored = document.Uses.ToList().IndexOf(id);
            return authored >= 0 && authored < document.Versions.Count ? document.Versions[authored] : null;
        }).ToList();

    /// <summary>
    /// A pin on an authored id that selection dropped or replaced (generic <c>persistence</c>
    /// under a vendor) has no surface to pin: the resolver's own refusal, kept for the id it
    /// never sees.
    /// </summary>
    private static string? DroppedPinError(FrontEndDocument document, IReadOnlyList<string> selected) {
        for (var i = 0; i < document.Uses.Count && i < document.Versions.Count; i++) {
            if (document.Versions[i] is { } pin && !selected.Contains(document.Uses[i], StringComparer.Ordinal))
                return $"Extension '{document.Uses[i]}' pins surface version '{pin}' but contributed no contract.";
        }
        return null;
    }

    private bool CheckExtensions(
        DiagnosticBuilder build, FrontEndDocument document, IReadOnlyList<string> ids, List<CompileDiagnostic> diags) {
        var ok = true;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids) {
            if (!seen.Add(id)) {
                diags.Add(ExtensionDiagnostic(build, document, id, occurrence: 2, Severities.Error,
                    DiagnosticCodes.DuplicateExtension, $"Domain lists extension '{id}' more than once."));
                ok = false;
                continue;
            }
            if (_options.Catalog.ExtensionError(id) is { } refusal) {
                diags.Add(ExtensionDiagnostic(build, document, id, occurrence: 1, Severities.Error,
                    DiagnosticCodes.UnknownExtension,
                    // A recorded-unavailable id (`mysql`) says why; an unknown one names the ids that resolve (C-06).
                    _options.Catalog.IsUnavailable(id)
                        ? refusal
                        : $"Unknown domain extension '{id}'. Known ids: {string.Join(", ", _options.Catalog.KnownIds)}."));
                ok = false;
            }
        }
        return ok;
    }

    private static CompileDiagnostic ExtensionDiagnostic(
        DiagnosticBuilder build, FrontEndDocument document, string id, int occurrence, string severity, string code, string message) {
        var count = 0;
        foreach (var use in document.UsesTokens) {
            if (!string.Equals(use.Id, id, StringComparison.Ordinal))
                continue;
            if (++count == occurrence)
                return build.Span(use.Start, use.Length, severity, code, message, "");
        }
        return build.Unplaced(severity, code, message, "");
    }

    private static CompileDiagnostic FromGrammar(DiagnosticBuilder build, GrammarException ex) {
        if (ex.Line < 1)
            return build.Unplaced(Severities.Error, DiagnosticCodes.Parse, ex.Detail);
        var offset = ex.Offset >= 0 ? ex.Offset : build.Lines.OffsetOf(ex.Line, ex.Column);
        var length = ex.Length > 0 ? ex.Length : build.WordLength(offset);
        // A detail that carries its own position (the parse layer writes one for consumers that read only the
        // message) repeats the placement; the reader gets the position once.
        return build.Span(offset, length, Severities.Error, DiagnosticCodes.Parse,
            WithoutRepeatedPosition(ex.Detail, ex.Line, ex.Column), "");
    }

    /// <summary>
    /// A <see cref="FormatException"/> came out of header parsing. Re-read the header tokens to tell a
    /// duplicate <c>uses</c> id (DSL0003, at the second id) from any other header problem; a
    /// positioned refusal that is not the duplicate keeps its position through <see cref="FromGrammar"/>.
    /// </summary>
    private static CompileDiagnostic HeaderFailure(DiagnosticBuilder build, Exception ex) {
        var detail = ex is GrammarException grammar ? grammar.Detail : ex.Message;
        return ex is GrammarException positioned
            ? FromGrammar(build, positioned)
            : build.Unplaced(Severities.Error, DiagnosticCodes.Parse, detail);
    }

    private CompileDiagnostic PlaceAnalysis(
        DiagnosticBuilder build, FrontEndDocument document, string text, AnalysisPlacement? placement, string domainName,
        Diagnostic diagnostic) {
        var severity = SeverityOf(diagnostic.Severity);
        var code = diagnostic.Code ?? DiagnosticCodes.AnalysisUncoded;
        if (placement is null)
            return build.Unplaced(severity, code, diagnostic.Message, "");
        var path = placement.PathOf(diagnostic.Node);
        if (placement.PositionOf(diagnostic.Node) is { Line: > 0 } position) {
            // The node knows where its own keyword sits (a `match`, a call, a literal), so the diagnostic is placed
            // there rather than at the nearest named element that holds it.
            var at = build.Lines.OffsetOf(position.Line, position.Column);
            return build.Span(at, build.WordLength(at), severity, code,
                WithoutRepeatedPosition(diagnostic.Message, position.Line, position.Column), path);
        }
        var node = _frontEnd.Locate(document, text, path);
        if (node is null)
            return build.Unplaced(severity, code, diagnostic.Message, path);
        var length = string.Equals(build.TextAt(node.Offset, node.Name.Length), node.Name, StringComparison.Ordinal)
            ? node.Name.Length
            : 1;
        var placed = build.Lines.At(node.Offset);
        return build.Span(node.Offset, length, severity, code,
            WithoutRepeatedPosition(diagnostic.Message, placed.Line, placed.Column), path);
    }

    /// <summary>The neutral source position a node records for itself, or null when it records none.</summary>
    private static SourceLocation? NodePosition(Node node) =>
        node.Location is { Line: > 0 } location ? location : null;

    /// <summary>
    /// The domain one batch of analysis diagnostics is placed in, walked at most once per question for the whole batch
    /// rather than once per diagnostic: each node's element path, and its own source position or else the nearest
    /// located ancestor's in the domain tree (for example the effect statement that holds a literal without its own
    /// location). A node reached by more than one path answers from its first visit, depth first.
    /// </summary>
    private sealed class AnalysisPlacement(Domain root) {
        private DomainElementPath.Paths? _paths;
        private Dictionary<Node, SourceLocation?>? _positions;

        public string PathOf(Node node) => (_paths ??= DomainElementPath.Index(root)).Resolve(node);

        public SourceLocation? PositionOf(Node node) {
            if (NodePosition(node) is { } own)
                return own;
            if (_positions is null) {
                _positions = new Dictionary<Node, SourceLocation?>(ReferenceEqualityComparer.Instance);
                RecordPositions(root, inherited: null, _positions);
            }
            return _positions.TryGetValue(node, out var position) ? position : null;
        }

        private static void RecordPositions(Node current, SourceLocation? inherited, Dictionary<Node, SourceLocation?> positions) {
            if (NodePosition(current) is { } own)
                inherited = own;
            if (!positions.TryAdd(current, inherited))
                return;
            foreach (var child in current.Children)
                RecordPositions(child, inherited, positions);
        }
    }

    /// <summary>
    /// Analysis writes a position into a message for consumers that carry none. A placed diagnostic carries the
    /// position, so a trailing copy of that same position is dropped: one position, once.
    /// </summary>
    private static string WithoutRepeatedPosition(string message, int line, int column) {
        var suffix = $" (line {line}, col {column})";
        var at = message.EndsWith(suffix + ".", StringComparison.Ordinal)
            ? message.Length - suffix.Length - 1
            : message.EndsWith(suffix, StringComparison.Ordinal) ? message.Length - suffix.Length : -1;
        return at < 0 ? message : string.Concat(message[..at], message[(at + suffix.Length)..]);
    }

    private static CompileDiagnostic FromFinding(
        DiagnosticBuilder build, AnalysisFinding finding, FindingPlacement placement) =>
        PlaceFinding(
            build, SeverityOf(finding.Severity), finding.Code ?? DiagnosticCodes.AnalysisUncoded,
            finding.Message, finding.ElementPath, finding.Location, placement);

    private static CompileDiagnostic FromRefusal(
        DiagnosticBuilder build, ArtifactRefusal refusal, FindingPlacement placement) =>
        PlaceFinding(
            build, Severities.Error, DiagnosticCodes.Refused,
            refusal.Message, refusal.ElementPath, refusal.Location, placement);

    private static CompileDiagnostic PlaceFinding(
        DiagnosticBuilder build,
        string severity,
        string code,
        string message,
        string elementPath,
        SourceLocation? location,
        FindingPlacement placement) {
        if (placement.FrontEnd is not null
            && location is { Line: > 0, Column: > 0 } source
            && TryLocationOffset(build, source, out var offset)) {
            return build.Span(offset, build.WordLength(offset), severity, code,
                WithoutRepeatedPosition(message, source.Line, source.Column), elementPath);
        }
        if (placement.FrontEnd is { } frontEnd
            && placement.Document is { } document
            && placement.Root is not null
            && !string.IsNullOrWhiteSpace(elementPath)
            && frontEnd.Locate(document, placement.Text, elementPath) is { } placedNode) {
            var length = string.Equals(build.TextAt(placedNode.Offset, placedNode.Name.Length), placedNode.Name, StringComparison.Ordinal)
                ? placedNode.Name.Length
                : 1;
            var placed = build.Lines.At(placedNode.Offset);
            return build.Span(placedNode.Offset, length, severity, code,
                WithoutRepeatedPosition(message, placed.Line, placed.Column), elementPath);
        }
        return build.Unplaced(severity, code, message, elementPath);
    }

    private static bool TryLocationOffset(DiagnosticBuilder build, SourceLocation location, out int offset) {
        offset = 0;
        if (location.Line <= 0 || location.Column <= 0)
            return false;
        var candidate = build.Lines.OffsetOf(location.Line, location.Column);
        var (line, column) = build.Lines.At(candidate);
        if (line != location.Line || column != location.Column)
            return false;
        var at = build.TextAt(candidate, 1);
        if (at.Length == 0 || at is "\n" or "\r")
            return false;
        offset = candidate;
        return true;
    }

    private static IEnumerable<AnalysisFinding> ReportOf(ArtifactCatalog catalog, string domain, string type) =>
        catalog.Find(ArtifactId.Create([domain], type))?.Payload is AnalysisReport report ? report.Findings : [];

    private static string SeverityOf(DiagnosticSeverity severity) => severity switch {
        DiagnosticSeverity.Error => Severities.Error,
        DiagnosticSeverity.Warning => Severities.Warning,
        DiagnosticSeverity.Information => Severities.Information,
        _ => Severities.Hint,
    };
}