using Poly.DomainModeling.Compile;

namespace Poly.Mcp.Sessions;

/// <summary>
/// The catalog and implicit library ids the composition root supplies to the MCP host. The host
/// library composes no fixed catalog of its own.
/// </summary>
internal sealed record McpSessionCatalog(LibraryCatalog Catalog, IReadOnlyList<string> ImplicitIds) {
    public LibraryCatalog Catalog { get; } = Catalog ?? throw new ArgumentNullException(nameof(Catalog));
    public IReadOnlyList<string> ImplicitIds { get; } = Validate(ImplicitIds);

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
}
