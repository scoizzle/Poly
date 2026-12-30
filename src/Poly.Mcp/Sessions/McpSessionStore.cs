using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Poly.AbstractSyntax.Analysis;
using Poly.Compilation;
using Poly.Diagnostics;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Dsl;
using Poly.Extensions.Storage;

namespace Poly.Mcp.Sessions;

/// <summary>One compiled document of a directory workspace: its source, placed diagnostics, domain, analysis and session.</summary>
internal sealed record McpWorkspaceDomain(
    string File,
    string SourceText,
    Domain Domain,
    AnalysisResult? Analysis,
    DomainSession Session,
    IReadOnlyList<CompileDiagnostic> Diagnostics);

/// <summary>
/// MCP session state: holds the current <see cref="Domain"/> root,
/// the analysis of that root, a monotonically increasing revision number,
/// the loaded <see cref="DomainSession"/>, and a runtime instance store.
/// Workspace/session management lives here in MCP — not in DomainModeling.
/// <para>
/// Do not copy this record with <c>with</c>: a copy would carry the lock, the cached
/// <c>_execution</c> pair and any live executor from the original, which belong to the domain
/// they were built for. Every state change constructs a new instance.
/// </para>
/// </summary>
internal sealed record McpSessionState(
    Domain Domain,
    AnalysisResult? LatestAnalysis,
    long Revision,
    DomainSession Modeling,
    McpSessionCatalog Catalog,
    string? SourceText = null,
    IReadOnlyList<CompileDiagnostic>? SourceDiagnostics = null
) {
    private readonly Lock _executorGate = new();
    private ModuleInstanceExecutor? _executor;
    private (DomainSession Session, AnalysisResult Analysis)? _execution;

    /// <summary>
    /// The one compilation this state runs: the session that lowers the module and the analysis
    /// that produced its constraint anchors. Both are created together, lazily, and never
    /// replaced.
    /// <para>
    /// <see cref="RuntimeAnalysisCache"/> keeps one session, analysis and module per
    /// <see cref="Domain"/> reference. A second session over one domain used to evict the module a
    /// live executor was running and re-lower it without the persistence overlay's
    /// <c>UniqueConstraintCompiler</c>; <c>Bind</c> now refuses that. One pair per state means the
    /// refusal is never reached, so
    /// binding it again is a no-op.
    /// </para>
    /// </summary>
    public (DomainSession Session, AnalysisResult Analysis) Execution {
        get {
            lock (_executorGate)
                return EnsureExecution();
        }
    }

    /// <summary>
    /// The session that lowers and runs this domain: the authored session, or the authored one
    /// plus the persistence library so a <c>unique</c> property is the storage-port check in the
    /// module's own bodies whether or not the source says <c>uses persistence</c>.
    /// </summary>
    public DomainSession ExecutionSession => Execution.Session;

    /// <summary>The analysis of <see cref="ExecutionSession"/>; carries the constraint anchors.</summary>
    public AnalysisResult ExecutionAnalysis => Execution.Analysis;

    /// <summary>
    /// The execution analysis when one has been built, without building it. Used by a caller that
    /// wants to report why <see cref="Execution"/> threw: lowering refuses a domain whose execution
    /// analysis has errors, and that analysis is the only place the reasons are recorded.
    /// </summary>
    public AnalysisResult? ExecutionAnalysisIfCreated {
        get { lock (_executorGate) return _execution?.Analysis; }
    }

    /// <summary>
    /// The session's module executor: runs the lowered operation module on dictionary
    /// instances. Created on first use, so a session that never creates an instance never
    /// lowers. A state replaced by <c>apply_dsl</c> or evolve starts with a fresh one.
    /// </summary>
    public ModuleInstanceExecutor Executor {
        get {
            lock (_executorGate) {
                if (_executor is not null)
                    return _executor;
                _ = EnsureExecution();
                return _executor = new ModuleInstanceExecutor(Domain);
            }
        }
    }

    /// <summary>Caller holds <see cref="_executorGate"/>; <see cref="System.Threading.Lock"/> is not reentrant.</summary>
    private (DomainSession Session, AnalysisResult Analysis) EnsureExecution() {
        if (_execution.HasValue)
            return _execution.Value;
        // poly_define analyzes on the 16 MB parse stack (PolyCompiler.Analyze), so a document it
        // accepts — a nested invoke chain, say — is deeper than a request thread's remaining stack.
        // Analyze and lower on the same parse stack here, or the first simulate step re-analyzes the
        // same document on the request thread and refuses what define accepted (#1115).
        return DslLimits.RunOnParseStack(() => {
            var ids = Domain.Extensions.ToList();
            var withOverlay = Catalog.NeedsOverlay(ids)
                ? [.. ids, Catalog.ExecutionOverlayId!]
                : ids;
            var session = withOverlay.Count == ids.Count
                ? Modeling
                : DomainSession.ForExtensions(withOverlay, Catalog.Catalog);
            var analysis = session.Analyze(Domain);
            // Publish the pair before lowering: lowering refuses a domain whose execution analysis has
            // errors, and a caller that catches the throw still needs this analysis to report why.
            _execution = (session, analysis);
            RuntimeAnalysisCache.GetOrLower(Domain, session, analysis.RequireClean());
            return _execution.Value;
        });
    }

    /// <summary>
    /// The fail-closed produce run (<see cref="PolyCompiler.Produce"/>) over <see cref="Execution"/>:
    /// the files and the catalog every document export of this state reads. The state is immutable and the
    /// run depends only on its domain, session and analysis, so it runs once per state; a
    /// define or evolve builds a new state and so a new run. Throws what <see cref="Execution"/> throws.
    /// </summary>
    public CompileResult Produced {
        get {
            var execution = Execution;
            lock (_produceGate)
                return _produced ??= PolyCompiler.Produce(execution.Session, Domain, execution.Analysis, "<workspace>", purpose: "document-export");
        }
    }

    /// <summary>
    /// The gate compile that accepted <see cref="SourceText"/>, when <c>poly_define</c> already ran it
    /// with the host's wired catalog. A state built by another path (or a test) has none, so
    /// <see cref="SourceBuild"/> runs the gate once on first use as before. Only the file list,
    /// diagnostics and session are retained: <see cref="Domain"/>, <see cref="AnalysisResult"/> and
    /// its lowered module are dropped so an open workspace that never exports a project does not hold
    /// a second model in memory.
    /// </summary>
    public CompileResult? GateBuild { get; init; }

    /// <summary>Whether the gate compile's domain carried a persistence surface (DbContext omission).</summary>
    public bool GateBuildHasPersistence { get; init; }

    /// <summary>
    /// <see cref="SourceText"/> compiled as <c>poly build</c> compiles it, with the host's wired
    /// catalog: the files a project export writes and a C# export reports as left out. Null when the
    /// host supplies no wired catalog or no document was applied. Runs once per state, like
    /// <see cref="Produced"/>; the workspace's own model, revision and instances are not involved.
    /// The gate compile <c>poly_define</c> already ran is reused instead of compiling the same text twice.
    /// </summary>
    public CompileResult? SourceBuild {
        get {
            if (Catalog.GateCatalog is not { } catalog || SourceText is not { } text)
                return null;
            lock (_produceGate) {
                if (_sourceBuild is null) {
                    if (GateBuild is not null)
                        _sourceBuild = GateBuild;
                    else {
                        var compiler = HostCompilation.CreateCompiler(
                            catalog, Catalog.ImplicitIds, defaultDomainName: "Imported", purpose: "source-build");
                        _sourceBuild = compiler.Compile(text, "<workspace>");
                    }
                }
                return _sourceBuild;
            }
        }
    }

    private readonly Lock _produceGate = new();
    private CompileResult? _produced;
    private CompileResult? _sourceBuild;

    /// <summary>The executor if one exists; read-only paths use it so they never lower.</summary>
    public ModuleInstanceExecutor? ExecutorIfCreated {
        get { lock (_executorGate) return _executor; }
    }

    /// <summary>
    /// Drops every runtime instance while keeping the lowered module and the session that
    /// lowered it. Replacing the state instead would bind the same domain to a second
    /// session and evict the module (see <see cref="RuntimeAnalysisCache"/>), which broke
    /// the next create after a simulation reset.
    /// </summary>
    public void ResetInstances() {
        WorkspaceSimulator?.Reset();
        lock (_executorGate) {
            _executor?.Reset();
        }
    }

    /// <summary>
    /// Instance ids (GUID strings) to the dictionary that is each instance, in creation
    /// order. A view over the executor, not a second store.
    /// </summary>
    /// <summary>
    /// #1518 v1.3: deterministic multi-domain workspace simulation when this session was opened
    /// from a directory workspace (<c>poly_define(path: ...)</c>). A single-document define
    /// replaces the state without this, clearing the workspace simulation.
    /// </summary>
    public WorkspaceSimulator? WorkspaceSimulator { get; init; }

    /// <summary>
    /// Every compiled document of a directory workspace opened by <c>poly_define(path: ...)</c>;
    /// empty for a single-document workspace. The primary document also backs the single-model fields above.
    /// </summary>
    public IReadOnlyList<McpWorkspaceDomain> WorkspaceDomains { get; init; } = [];

    /// <summary>
    /// The workspace's domains, or the single primary model when this is not a directory workspace.
    /// </summary>
    public IReadOnlyList<McpWorkspaceDomain> DomainStates =>
        WorkspaceDomains.Count > 0
            ? WorkspaceDomains
            : [new McpWorkspaceDomain("", SourceText ?? "", Domain, LatestAnalysis, Modeling, SourceDiagnostics ?? [])];

    public IReadOnlyDictionary<string, IDictionary<string, object?>> InstanceMap =>
        ExecutorIfCreated is { } executor
            ? executor.Instances.ToDictionary(i => i.Id, i => i.Bag, StringComparer.Ordinal)
            : new Dictionary<string, IDictionary<string, object?>>(StringComparer.Ordinal);
}

/// <summary>
/// Thread-safe in-memory store for domain sessions, registered as a singleton.
/// One lock per session: a slow mutation in one session never blocks another.
/// Sessions are identified by a string sessionId (typically a GUID); identity is
/// that id, never a transport header.
/// </summary>
internal sealed class McpSessionStore(
    TimeProvider time,
    IOptions<McpSessionOptions> options,
    McpSessionCatalog catalog,
    ILogger<McpSessionStore> logger) : ISessionStore {

    /// <summary>The composition root's model catalog.</summary>
    public LibraryCatalog ModelCatalog => catalog.Catalog;

    /// <summary>The composition root's implicit library ids.</summary>
    public IReadOnlyList<string> ImplicitIds => catalog.ImplicitIds;

    /// <summary>The composition root's optional execution overlay library.</summary>
    public string? ExecutionOverlayId => catalog.ExecutionOverlayId;

    /// <summary>The composition root's optional host-wired validation catalog.</summary>
    public LibraryCatalog? GateCatalog => catalog.GateCatalog;

    private sealed class Entry(McpSessionState state, long now) {
        /// <summary>Per-session lock; never replaced, so concurrent mutators serialize.</summary>
        public readonly Lock Sync = new();
        public McpSessionState State = state;
        public long LastUsedTicks = now;
        /// <summary>Artifact files this session exported; deleted when the session is removed or evicted.</summary>
        public readonly ConcurrentDictionary<string, byte> ExportedFiles = new(StringComparer.Ordinal);
    }

    private readonly ConcurrentDictionary<string, Entry> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _defaultGate = new();
    private string? _defaultSessionId;
    private bool _defaultIsPlaceholder;
    private readonly TimeSpan _idleTimeout = options.Value.IdleTimeout;
    private readonly int _maxSessions = options.Value.MaxSessions;

    private long NowTicks => time.GetUtcNow().UtcTicks;

    /// <summary>The implicit default workspace id, when one exists.</summary>
    public string? DefaultSessionId {
        get {
            lock (_defaultGate) {
                if (_defaultSessionId is { } id && _sessions.ContainsKey(id))
                    return id;
                _defaultSessionId = null;
                _defaultIsPlaceholder = false;
                return null;
            }
        }
    }

    /// <summary>Makes an existing session the implicit default workspace.</summary>
    public void SetDefaultSession(string sessionId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_defaultGate) {
            if (!_sessions.ContainsKey(sessionId))
                throw new InvalidOperationException($"Session '{sessionId}' does not exist.");
            _defaultSessionId = sessionId;
            _defaultIsPlaceholder = false;
        }
    }

    /// <summary>Returns the implicit default workspace, creating it lazily with the given domain name.</summary>
    public string GetOrCreateDefault(string domainName) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainName);
        lock (_defaultGate) {
            if (_defaultSessionId is { } existing && _sessions.ContainsKey(existing))
                return existing;
            var (sessionId, _) = Create(domainName);
            _defaultSessionId = sessionId;
            _defaultIsPlaceholder = true;
            return sessionId;
        }
    }

    /// <summary>
    /// Atomically installs an existing candidate session as the implicit default workspace. When a live
    /// default exists, it is kept unless it is a lazily-created read-only placeholder that
    /// <paramref name="replaceExisting"/> accepts; otherwise the candidate is removed so no orphan session
    /// is left behind.
    /// </summary>
    public (string SessionId, McpSessionState State, bool Installed) TryInstallDefault(
        string candidateId, Func<McpSessionState, bool> replaceExisting) {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateId);
        ArgumentNullException.ThrowIfNull(replaceExisting);
        if (!_sessions.TryGetValue(candidateId, out var candidateEntry))
            throw new InvalidOperationException($"Session '{candidateId}' does not exist.");
        lock (_defaultGate) {
            if (!_sessions.TryGetValue(candidateId, out candidateEntry))
                throw new InvalidOperationException($"Session '{candidateId}' does not exist.");
            var candidateState = Volatile.Read(ref candidateEntry.State);
            if (_defaultSessionId is { } existingId && existingId != candidateId
                && _sessions.TryGetValue(existingId, out var existingEntry)) {
                var existingState = Volatile.Read(ref existingEntry.State);
                if (!_defaultIsPlaceholder || !replaceExisting(existingState)) {
                    _sessions.TryRemove(new KeyValuePair<string, Entry>(candidateId, candidateEntry));
                    DeleteExportedFiles([.. candidateEntry.ExportedFiles.Keys]);
                    logger.LogInformation("MCP candidate session {Candidate} discarded; default {Default} kept", candidateId, existingId);
                    return (existingId, existingState, false);
                }
                _sessions.TryRemove(new KeyValuePair<string, Entry>(existingId, existingEntry));
                DeleteExportedFiles([.. existingEntry.ExportedFiles.Keys]);
                logger.LogInformation("MCP placeholder default session {SessionId} replaced", existingId);
            }
            _defaultSessionId = candidateId;
            _defaultIsPlaceholder = false;
            return (candidateId, candidateState, true);
        }
    }

    private void ClearDefaultIf(string sessionId) {
        lock (_defaultGate) {
            if (string.Equals(_defaultSessionId, sessionId, StringComparison.Ordinal)) {
                _defaultSessionId = null;
                _defaultIsPlaceholder = false;
            }
        }
    }

    /// <summary>
    /// Creates a new session with a bootstrapped domain and the product implicit set
    /// (<c>storage</c> annotations plus <c>persistence</c>). Overwrites an existing id.
    /// </summary>
    public (string SessionId, McpSessionState State) Create(string domainName, string? preferredSessionId = null) {
        var sessionId = string.IsNullOrWhiteSpace(preferredSessionId)
            ? Guid.NewGuid().ToString("N")
            : preferredSessionId;

        var domain = DomainFactory.Create(domainName) with {
            Extensions = [.. catalog.ImplicitIds]
        };
        var modeling = DomainSession.Open(domain, catalog.Catalog);
        var analysis = modeling.Analyze(domain);
        var state = new McpSessionState(domain, analysis, Revision: 0, modeling, Catalog: catalog);
        var previous = _sessions.TryRemove(sessionId, out var old) ? old : null;
        if (previous is null)
            MakeRoomForNewSession();
        _sessions[sessionId] = new Entry(state, NowTicks);
        if (previous is not null)
            DeleteExportedFiles(previous.ExportedFiles.Keys);
        logger.LogInformation("MCP session {SessionId} created ({Domain})", sessionId, domainName);
        return (sessionId, state);
    }

    /// <summary>
    /// Creates a session over a directory workspace (#1518 v1.3): every <c>*.poly</c> document is
    /// compiled through the workspace compiler and the session carries a deterministic
    /// <see cref="WorkspaceSimulator"/>. The primary domain (first document) backs the ordinary
    /// single-domain state fields; poly_simulate uses the multi-domain simulator when present.
    /// </summary>
    public (string SessionId, McpSessionState? State, IReadOnlyList<CompileDiagnostic> Diagnostics) CreateWorkspace(string path) {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Directory.Exists(path))
            return ("", null, [new CompileDiagnostic(path, 1, 1, 1, 2, Severities.Error, DiagnosticCodes.Refused, $"Workspace directory '{path}' was not found.", "", Placed: false)]);
        var documents = Directory.EnumerateFiles(path, "*.poly", SearchOption.TopDirectoryOnly)
            .OrderBy(file => file, StringComparer.Ordinal)
            .Select(file => new WorkspaceDocument(file, File.ReadAllText(file)))
            .ToList();
        if (documents.Count == 0)
            return ("", null, [new CompileDiagnostic(path, 1, 1, 1, 2, Severities.Error, DiagnosticCodes.Refused, $"Workspace directory '{path}' contains no .poly files.", "", Placed: false)]);
        var workspaceCatalog = catalog.GateCatalog ?? catalog.Catalog;
        WorkspaceCompileResult compiled;
        using (var workspaceSpan = PolyTracing.Start("compile.workspace")) {
            workspaceSpan?.SetTag("documents", documents.Count);
            workspaceSpan?.SetTag("path", path);
            try {
                var compiler = HostCompilation.CreateWorkspaceCompiler(workspaceCatalog, catalog.ImplicitIds);
                compiled = compiler.Compile(documents);
                workspaceSpan?.SetTag("domains", compiled.Documents.Count);
                workspaceSpan?.SetTag("failed", !compiled.Succeeded);
            }
            catch (Exception ex) {
                PolyTracing.RecordException(workspaceSpan, ex);
                return ("", null, [new CompileDiagnostic(path, 1, 1, 1, 2, Severities.Error, DiagnosticCodes.Refused, ex.Message, "", Placed: false)]);
            }
        }
        if (!compiled.Succeeded)
            return ("", null, compiled.Diagnostics);
        WorkspaceSimulator simulator;
        try {
            simulator = new WorkspaceSimulator(compiled);
        }
        catch (Exception ex) {
            return ("", null, [new CompileDiagnostic(path, 1, 1, 1, 2, Severities.Error, DiagnosticCodes.Refused, ex.Message, "", Placed: false)]);
        }
        var primaryId = simulator.DomainIds[0];
        var primary = compiled.Documents.First(document =>
            string.Equals(document.Domain?.Name.ToLowerInvariant(), primaryId, StringComparison.Ordinal));
        var sessionId = Guid.NewGuid().ToString("N");
        var domain = primary.Domain!;
        var analysis = primary.Analysis;
        var modeling = primary.Session!;
        var sourceByFile = documents.ToDictionary(document => document.File, document => document.Text, StringComparer.Ordinal);
        var workspaceDomains = compiled.Documents.Select(document => new McpWorkspaceDomain(
            document.File,
            sourceByFile.GetValueOrDefault(document.File, ""),
            document.Domain!,
            document.Analysis,
            document.Session!,
            [.. document.Diagnostics])).ToList();
        var state = new McpSessionState(domain, analysis, Revision: 0, modeling, Catalog: catalog) {
            WorkspaceSimulator = simulator,
            WorkspaceDomains = workspaceDomains,
        };
        var previous = _sessions.TryRemove(sessionId, out var old) ? old : null;
        if (previous is null)
            MakeRoomForNewSession();
        _sessions[sessionId] = new Entry(state, NowTicks);
        if (previous is not null)
            DeleteExportedFiles(previous.ExportedFiles.Keys);
        logger.LogInformation("MCP workspace session {SessionId} created ({Path}, {Count} domains)", sessionId, path, simulator.DomainIds.Count);
        return (sessionId, state, []);
    }

    /// <summary>
    /// Gets an existing session by ID and marks it used. Returns false if not found.
    /// </summary>
    public bool TryGet(string sessionId, out McpSessionState session) {
        session = null!;
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;
        if (!_sessions.TryGetValue(sessionId, out var entry))
            return false;
        Interlocked.Exchange(ref entry.LastUsedTicks, NowTicks);
        // State is an immutable snapshot replaced only under entry.Sync. A volatile reference read
        // returns either the whole old state or the whole new one, never a torn one; a caller that
        // gets the old state still runs against a complete domain/executor pair.
        session = Volatile.Read(ref entry.State);
        return true;
    }

    /// <summary>
    /// Atomically reads, mutates, and writes a session under that session's lock,
    /// preventing the lost-update race that occurs when callers do an unprotected
    /// <see cref="TryGet"/> → evolve → write.
    /// </summary>
    public EvolutionResult? Evolve(
        string sessionId,
        Func<Domain, DomainSession, AnalysisResult?, EvolutionResult> mutate) {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Session ID is required.", nameof(sessionId));

        if (!_sessions.TryGetValue(sessionId, out var entry))
            return null;

        lock (entry.Sync) {
            Interlocked.Exchange(ref entry.LastUsedTicks, NowTicks);
            var current = entry.State;
            // A rejected outcome leaves the session as it was: its analysis is of the
            // proposal, not of the domain the session keeps.
            var outcome = mutate(current.Domain, current.Modeling, current.LatestAnalysis);
            if (!outcome.Succeeded)
                return outcome;

            var modeling = current.Modeling.WithDomain(outcome.Root);
            entry.State = new McpSessionState(
                outcome.Root,
                outcome.Analysis,
                current.Revision + 1,
                modeling,
                current.Catalog);
            return outcome;
        }
    }

    /// <summary>
    /// Returns a list of all active session IDs.
    /// </summary>
    public IReadOnlyList<string> ListSessions() {
        return _sessions.Keys.ToList();
    }

    /// <summary>
    /// Removes a session by ID and deletes the artifact files it exported. Returns true if it existed.
    /// </summary>
    public bool Remove(string sessionId) {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;
        if (!_sessions.TryGetValue(sessionId, out var entry))
            return false;
        IReadOnlyCollection<string> files;
        lock (entry.Sync) {
            if (!_sessions.TryRemove(new KeyValuePair<string, Entry>(sessionId, entry)))
                return false;
            files = [.. entry.ExportedFiles.Keys];
        }
        ClearDefaultIf(sessionId);
        logger.LogInformation("MCP session {SessionId} removed", sessionId);
        DeleteExportedFiles(files);
        return true;
    }

    /// <summary>
    /// Records an artifact file the session wrote so removing or evicting the session deletes it.
    /// When the session is already gone the file is deleted immediately.
    /// </summary>
    public void RecordExportedFile(string sessionId, string path) {
        if (!string.IsNullOrWhiteSpace(sessionId)
            && _sessions.TryGetValue(sessionId, out var entry)) {
            lock (entry.Sync) {
                if (_sessions.TryGetValue(sessionId, out var current) && ReferenceEquals(current, entry)) {
                    entry.ExportedFiles.TryAdd(path, 0);
                    return;
                }
            }
        }
        DeleteExportedFile(path);
    }

    /// <summary>
    /// Atomically replaces a session's domain and analysis. The revision counter
    /// is set to the current revision + 1. Runtime instances are cleared.
    /// <paramref name="sourceText"/> is the authored document the domain came from (null when it
    /// did not come from one). A non-null <paramref name="expectedRevision"/> that no longer matches
    /// writes nothing and returns false.
    /// Used by <c>apply_dsl</c> to replace the session with a freshly-parsed domain.
    /// <paramref name="modeling"/> is the ForSource session; required so a <c>uses</c>
    /// change does not re-open against Core.
    /// <paramref name="diagnostics"/> are the compile's findings placed in <paramref name="sourceText"/>.
    /// </summary>
    public bool Replace(
        string sessionId, Domain domain, AnalysisResult? analysis, DomainSession modeling,
        string? sourceText = null, long? expectedRevision = null,
        IReadOnlyList<CompileDiagnostic>? diagnostics = null, CompileResult? gateBuild = null) {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Session ID is required.", nameof(sessionId));
        ArgumentNullException.ThrowIfNull(modeling);

        if (!_sessions.TryGetValue(sessionId, out var entry))
            return false;

        lock (entry.Sync) {
            Interlocked.Exchange(ref entry.LastUsedTicks, NowTicks);
            var current = entry.State;
            if (expectedRevision is { } expected && current.Revision != expected)
                return false;
            // A session from the compile that analyzed this domain is already bound to it; cloning it
            // would bind a second session over a module the gate compile may have lowered (#387).
            var modelingForDomain = modeling.Extensions.SequenceEqual(domain.Extensions, StringComparer.Ordinal)
                ? modeling
                : modeling.WithDomain(domain);
            entry.State = new McpSessionState(
                domain,
                analysis,
                current.Revision + 1,
                modelingForDomain,
                current.Catalog,
                sourceText,
                diagnostics) {
                GateBuild = gateBuild is null ? null : gateBuild with {
                    Domain = null,
                    Analysis = null,
                    Catalog = null,
                },
                GateBuildHasPersistence = gateBuild?.Domain is { } gateDomain
                    && gateBuild.Analysis?.GetMetadata<PersistenceSurfaceMetadata>(gateDomain) is not null,
            };
            return true;
        }
    }

    /// <summary>
    /// Provides locked access to a session's state for runtime instance operations.
    /// </summary>
    public bool TryModifyInstances(string sessionId, Action<McpSessionState> action) {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Session ID is required.", nameof(sessionId));

        if (!_sessions.TryGetValue(sessionId, out var entry))
            return false;

        lock (entry.Sync) {
            Interlocked.Exchange(ref entry.LastUsedTicks, NowTicks);
            action(entry.State);
            return true;
        }
    }

    /// <summary>
    /// Evicts least-recently-used unlocked sessions until a new one fits under
    /// <see cref="McpSessionOptions.MaxSessions"/>. A session in use is skipped; if every session is in
    /// use the new one is still stored so a request never fails for capacity.
    /// </summary>
    private void MakeRoomForNewSession() {
        if (_maxSessions <= 0)
            return;
        while (_sessions.Count >= _maxSessions) {
            var candidates = _sessions.ToArray()
                .OrderBy(static pair => Interlocked.Read(ref pair.Value.LastUsedTicks))
                .ToList();
            var evicted = false;
            foreach (var (sessionId, entry) in candidates) {
                if (!entry.Sync.TryEnter())
                    continue;
                IReadOnlyCollection<string>? files = null;
                try {
                    if (_sessions.TryRemove(new KeyValuePair<string, Entry>(sessionId, entry))) {
                        ClearDefaultIf(sessionId);
                        files = [.. entry.ExportedFiles.Keys];
                        evicted = true;
                    }
                }
                finally {
                    entry.Sync.Exit();
                }
                if (files is not null)
                    DeleteExportedFiles(files);
                if (evicted) {
                    logger.LogInformation(
                        "MCP session {SessionId} evicted over capacity {MaxSessions}", sessionId, _maxSessions);
                    break;
                }
            }
            if (!evicted)
                return;
        }
    }

    /// <summary>
    /// Removes sessions idle longer than the configured timeout. A session in use
    /// is skipped and picked up by the next sweep.
    /// </summary>
    public int EvictIdle() {
        if (_idleTimeout <= TimeSpan.Zero)
            return 0;
        var cutoff = NowTicks - _idleTimeout.Ticks;
        var evicted = 0;
        foreach (var (sessionId, entry) in _sessions) {
            if (Interlocked.Read(ref entry.LastUsedTicks) > cutoff)
                continue;
            if (!entry.Sync.TryEnter())
                continue;
            IReadOnlyCollection<string>? files = null;
            try {
                if (Interlocked.Read(ref entry.LastUsedTicks) > cutoff)
                    continue;
                if (_sessions.TryRemove(new KeyValuePair<string, Entry>(sessionId, entry))) {
                    ClearDefaultIf(sessionId);
                    logger.LogInformation(
                        "MCP session {SessionId} evicted after {IdleTimeout} idle", sessionId, _idleTimeout);
                    files = [.. entry.ExportedFiles.Keys];
                    evicted++;
                }
            }
            finally {
                entry.Sync.Exit();
            }
            if (files is not null)
                DeleteExportedFiles(files);
        }
        return evicted;
    }

    /// <summary>Deletes the artifact files a removed session exported; a failed delete never fails the caller.</summary>
    private void DeleteExportedFiles(IEnumerable<string> files) {
        foreach (var path in files)
            DeleteExportedFile(path);
    }

    private void DeleteExportedFile(string path) {
        try {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // File I/O at the workspace-close boundary: a failed delete never fails the close,
            // so name the file the server could not remove instead of swallowing it.
            logger.LogDebug(ex, "Could not delete exported artifact {Path}", path);
        }
    }
}