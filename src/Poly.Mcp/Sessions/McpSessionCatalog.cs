using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology.Constraints;

namespace Poly.Mcp.Sessions;

/// <summary>
/// The catalog and implicit library ids the composition root supplies to the MCP host. The host
/// library composes no fixed catalog of its own. <see cref="ExecutionOverlayId"/> is the optional
/// library the composition root wants every executable workspace to load when the document lists
/// no storage compiler; null keeps the catalog exactly as supplied. <see cref="GateCatalog"/> is
/// the optional host-wired catalog whose produce gate validates documents before this workspace
/// accepts them (null validates with <see cref="Catalog"/> itself), and the only one a project export
/// compiles with (null refuses that export).
/// </summary>
internal sealed record McpSessionCatalog(
    LibraryCatalog Catalog,
    IReadOnlyList<string> ImplicitIds,
    string? ExecutionOverlayId = null,
    LibraryCatalog? GateCatalog = null) {
    public LibraryCatalog Catalog { get; } = Catalog ?? throw new ArgumentNullException(nameof(Catalog));
    public IReadOnlyList<string> ImplicitIds { get; } = Validate(ImplicitIds);

    public string? ExecutionOverlayId { get; } = ValidateOverlay(ExecutionOverlayId, Catalog);
    public LibraryCatalog? GateCatalog { get; } = ValidateGate(GateCatalog, Catalog);

    /// <summary>
    /// True when execution must add <see cref="ExecutionOverlayId"/> to these extensions: an overlay
    /// is configured, the document does not already load it, and it loads no library that provides the
    /// unique storage constraint. The one rule shared by <see cref="McpSessionState.Execution"/> and
    /// <c>poly_define</c>'s reuse guard.
    /// </summary>
    public bool NeedsOverlay(IReadOnlyList<string> ids) {
        ArgumentNullException.ThrowIfNull(ids);
        var overlay = ExecutionOverlayId;
        if (overlay is null || ids.Contains(overlay, StringComparer.Ordinal))
            return false;
        var providers = Catalog.ProvidersOf(new UniqueConstraint());
        return !ids.Any(id => providers.Contains(id, StringComparer.Ordinal));
    }

    private static IReadOnlyList<string> Validate(IReadOnlyList<string> ids) {
        ArgumentNullException.ThrowIfNull(ids);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var copy = new string[ids.Count];
        for (var i = 0; i < ids.Count; i++) {
            var id = ids[i];
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Implicit library id must be non-empty.", nameof(ids));
            if (!seen.Add(id))
                throw new InvalidOperationException($"Implicit library id '{id}' is listed more than once.");
            copy[i] = id;
        }
        return copy;
    }

    private static string? ValidateOverlay(string? id, LibraryCatalog catalog) {
        if (id is null)
            return null;
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!catalog.Contains(id))
            throw new ArgumentException(
                $"Execution overlay library '{id}' is not in the supplied catalog.", nameof(id));
        return id;
    }

    private static LibraryCatalog? ValidateGate(LibraryCatalog? gate, LibraryCatalog catalog) {
        if (gate is null || ReferenceEquals(gate, catalog))
            return null;
        return gate;
    }
}
