using Poly.DomainModeling.Analysis;

namespace Poly.DomainModeling.Compile;

/// <summary>
/// The inputs a session's library selection came from: the catalog the ids
/// resolve against, the implicit id set a document without <c>uses</c> falls
/// back to, the host target, and the host-loaded libraries. A reload reuses
/// them, so it never falls back to
/// <see cref="LibraryCatalog.Core"/>.
/// </summary>
public sealed record SessionOptions(
    LibraryCatalog Catalog,
    IReadOnlyList<string> ImplicitIds,
    string? Target = null) {
    /// <summary>
    /// The catalog the ids resolve against. A null parameter fails closed here;
    /// a value set through <c>with</c> is re-checked by
    /// <see cref="LibrarySelection.Resolve"/>.
    /// </summary>
    public LibraryCatalog Catalog { get; init; } =
        Catalog ?? throw new ArgumentNullException(nameof(Catalog));

    /// <summary>
    /// The ids a document that lists no <c>uses</c> falls back to. Blank or
    /// duplicate entries are rejected here; a value set through <c>with</c> is
    /// re-checked by <see cref="LibrarySelection.Resolve"/>.
    /// </summary>
    public IReadOnlyList<string> ImplicitIds { get; init; } =
        ValidateIds(ImplicitIds, nameof(ImplicitIds));

    /// <summary>The host target type system the domain language layers on for this session; absent, it layers on the neutral CLR system.</summary>
    public Poly.Introspection.ITypeSystem? TargetTypeSystem { get; init; } = Catalog?.TargetTypeSystem;

    /// <summary>
    /// The facet pack (<c>column</c>/<c>table</c>) as a session fact rather than a
    /// factory: the compile pipeline's pack, set by <c>PolyCompiler</c>. It never becomes an
    /// extension id, so a reload keeps it.
    /// </summary>
    public bool Authoring { get; init; }

    /// <summary>
    /// True for a domain compiled as a project in a generated workspace: the domain API its
    /// owning service/host references is <c>public</c>, while the DSL's own <c>public</c> mark
    /// still controls only what is exported onto <c>Contracts</c>.
    /// </summary>
    public bool WorkspaceDomainApi { get; init; }

    /// <summary>
    /// Producer-side subscription hooks for this workspace compilation, composed after analysis.
    /// Lowering dispatches every hook whose producer domain and entity match the lowered entity.
    /// Analysis reads only the principal-carrying ones, which the workspace compiler feeds back
    /// into its analysis pass so a stage entry that fires one reads <c>actor</c> (#1985).
    /// </summary>
    public IReadOnlyList<SubscriptionHook> SubscriptionHooks { get; init; } = [];

    /// <summary>
    /// Subscription hook interface names whose producer dispatch is printed async because a bound
    /// subscriber runs through an async host adapter. Emit uses these in the same pass as
    /// <see cref="SubscriptionHooks"/>, so no second producer reprint is needed.
    /// </summary>
    public IReadOnlySet<string> AsyncSubscriptionHookInterfaces { get; init; } =
        new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Libraries the host loaded outside the document's <c>uses</c>. They join the selection
    /// once, after it. Blank or repeated entries are rejected here; a value set through
    /// <c>with</c> is re-checked by <see cref="LibrarySelection.Resolve"/>.
    /// </summary>
    public IReadOnlyList<string> HostIds {
        get => _hostIds;
        init => _hostIds = ValidateIds(value, nameof(HostIds));
    }

    private readonly IReadOnlyList<string> _hostIds = [];

    /// <summary>Options with no implicit ids beyond the catalog's.</summary>
    public static SessionOptions Bare(LibraryCatalog catalog) => new(catalog, []);

    /// <summary>
    /// Rejects a null set, a blank id and a repeated id. Shared with
    /// <see cref="LibrarySelection.Resolve"/> because <c>with</c> bypasses the
    /// property initializers above. One rule per input kind, whatever the entry
    /// point: a blank id is an <see cref="ArgumentException"/>, a repeated one an
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    internal static IReadOnlyList<string> ValidateIds(IReadOnlyList<string>? implicitIds, string property) {
        ArgumentNullException.ThrowIfNull(implicitIds);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in implicitIds) {
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Domain extension id must be non-empty.", property);
            if (!seen.Add(id))
                throw new InvalidOperationException(
                    $"{property} lists extension '{id}' more than once.");
        }
        return implicitIds;
    }
}