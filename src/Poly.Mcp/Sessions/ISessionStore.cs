using Poly.AbstractSyntax.Analysis;
using Poly.Compilation;
using Poly.DomainModeling.Evolution;

namespace Poly.Mcp.Sessions;

/// <summary>
/// Session state store for the MCP harness. Sessions are keyed by the
/// <c>sessionId</c> the tools pass around; identity is the id, never a
/// transport header (this process is stdio).
/// </summary>
internal interface ISessionStore {
    /// <summary>The model catalog the composition root supplied for this host.</summary>
    Poly.DomainModeling.Compile.LibraryCatalog ModelCatalog { get; }

    /// <summary>The implicit library ids the composition root supplied for this host.</summary>
    IReadOnlyList<string> ImplicitIds { get; }

    /// <summary>The optional library the composition root supplies for executable workspaces.</summary>
    string? ExecutionOverlayId { get; }

    /// <summary>The optional host-wired catalog whose produce gate validates documents and which a project export compiles with.</summary>
    Poly.DomainModeling.Compile.LibraryCatalog? GateCatalog { get; }

    /// <summary>Creates a session with a bootstrapped domain. Overwrites an existing id.</summary>
    (string SessionId, McpSessionState State) Create(string domainName, string? preferredSessionId = null);

    /// <summary>Creates a workspace session over a directory of <c>*.poly</c> documents (#1518 v1.3).</summary>
    (string SessionId, McpSessionState? State, IReadOnlyList<CompileDiagnostic> Diagnostics) CreateWorkspace(string path);

    /// <summary>Reads a session and marks it used. False when the id is unknown or blank.</summary>
    bool TryGet(string sessionId, out McpSessionState session);

    /// <summary>
    /// Atomically reads, mutates, and writes a session under that session's lock.
    /// A rejected outcome leaves the session as it was. Null when the id is unknown.
    /// <para>
    /// The delegate receives the analysis of the domain it is handed, so the evolution gate can
    /// reuse it instead of re-analyzing the live domain — a re-analysis binds the authored session
    /// and evicts the module the executor is running (#387).
    /// </para>
    /// </summary>
    EvolutionResult? Evolve(
        string sessionId,
        Func<Domain, DomainSession, AnalysisResult?, EvolutionResult> mutate);

    /// <summary>The implicit default workspace id, when one has been created and still exists.</summary>
    string? DefaultSessionId { get; }

    /// <summary>Makes an existing session the implicit default workspace.</summary>
    void SetDefaultSession(string sessionId);

    /// <summary>Returns the implicit default workspace, creating it with <paramref name="domainName"/> when absent.</summary>
    string GetOrCreateDefault(string domainName);

    /// <summary>
    /// Atomically installs <paramref name="candidateId"/> as the implicit default workspace. An existing
    /// live default is kept unless it is a lazily-created read-only placeholder that
    /// <paramref name="replaceExisting"/> accepts; otherwise the candidate is removed. Returns the winning
    /// default id, its state and whether the candidate was installed.
    /// </summary>
    (string SessionId, McpSessionState State, bool Installed) TryInstallDefault(
        string candidateId, Func<McpSessionState, bool> replaceExisting);

    /// <summary>All active session ids.</summary>
    IReadOnlyList<string> ListSessions();

    /// <summary>Removes a session and deletes the artifact files it exported. True when it existed.</summary>
    bool Remove(string sessionId);

    /// <summary>
    /// Records an artifact file the session wrote so removing or evicting the session deletes it.
    /// When the session is already gone the file is deleted immediately.
    /// </summary>
    void RecordExportedFile(string sessionId, string path);

    /// <summary>
    /// Atomically replaces a session's domain and analysis (revision + 1) and clears
    /// runtime instances. <paramref name="modeling"/> is the ForSource session, so a
    /// <c>uses</c> change does not re-open against Core.
    /// <paramref name="sourceText"/> is the authored document; <paramref name="expectedRevision"/>, when set
    /// and no longer current, writes nothing and returns false. <paramref name="diagnostics"/> are the compile's
    /// placed findings for that document. <paramref name="gateBuild"/> is the host wired gate compile
    /// that accepted <paramref name="sourceText"/>, so project exports reuse it instead of compiling again.
    /// </summary>
    bool Replace(
        string sessionId, Domain domain, AnalysisResult? analysis, DomainSession modeling,
        string? sourceText = null, long? expectedRevision = null,
        IReadOnlyList<CompileDiagnostic>? diagnostics = null, CompileResult? gateBuild = null);

    /// <summary>Locked access to a session's state for runtime instance operations.</summary>
    bool TryModifyInstances(string sessionId, Action<McpSessionState> action);

    /// <summary>Removes sessions idle longer than the configured timeout. Returns how many were removed.</summary>
    int EvictIdle();
}