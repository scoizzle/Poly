namespace Poly.DomainModeling.Compile;

/// <summary>The ids a document loads, or why selection refused them.</summary>
public union SelectionResult(SelectedIds, SelectionFailure);

/// <summary>The chosen extension ids, in load order.</summary>
public sealed record SelectedIds(IReadOnlyList<string> Ids);

/// <summary>A blank, repeated, unknown or non-storage-vendor id.</summary>
public sealed record SelectionFailure(Exception Error);

/// <summary>A loaded session, or why loading refused the ids.</summary>
public union SessionLoadResult(DomainSession, SessionLoadFailure);

/// <summary>A blank, repeated or unknown id that stopped a session load.</summary>
public sealed record SessionLoadFailure(Exception Error);

/// <summary>
/// The one place a document's <c>uses</c> ids are chosen against a session's
/// implicit id set: a non-empty <c>uses</c> list replaces the set, an empty one
/// loads it, so a <c>unique</c> property needs <c>persistence</c> or a vendor
/// library (a <c>sqlite</c>/<c>sqlserver</c> package) in that list. Pack-owned
/// rewrites (vendor replacement, authoring facet registration) come from the
/// catalog's <see cref="ILibrarySelectionRule"/>s, not from this class.
/// </summary>
public static class LibrarySelection {
    /// <summary>
    /// The ids a document loads: its non-empty <c>uses</c> list, else the options'
    /// implicit set, rewritten by the catalog's selection rules, then the host-loaded ids not
    /// already listed. A blank id is an <see cref="ArgumentException"/>; a repeated
    /// <c>uses</c> id and an id the catalog cannot resolve throw
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    public static IReadOnlyList<string> Resolve(
        IReadOnlyList<string> documentUses,
        SessionOptions options) =>
        TryResolve(documentUses, options) switch {
            SelectedIds ids => ids.Ids,
            SelectionFailure failure => throw failure.Error,
        };

    /// <summary>
    /// The failure-returning form of <see cref="Resolve"/>: the same
    /// <see cref="ArgumentException"/> / <see cref="InvalidOperationException"/> for a blank, repeated,
    /// unknown or non-storage-vendor id instead of throwing it past this entry.
    /// </summary>
    public static SelectionResult TryResolve(
        IReadOnlyList<string> documentUses,
        SessionOptions options) {
        try {
            return new SelectedIds(ResolveCore(documentUses, options));
        }
        // LOCAL: the id refusals unwind to this entry point, which turns them into the failure case;
        // they never cross the public API.
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) {
            return new SelectionFailure(ex);
        }
    }

    private static IReadOnlyList<string> ResolveCore(
        IReadOnlyList<string> documentUses,
        SessionOptions options) {
        ArgumentNullException.ThrowIfNull(documentUses);
        ArgumentNullException.ThrowIfNull(options);
        var catalog = options.Catalog;
        ArgumentNullException.ThrowIfNull(catalog);
        // `with` bypasses SessionOptions' property validation, so re-check here.
        SessionOptions.ValidateIds(options.ImplicitIds, nameof(SessionOptions.ImplicitIds));
        SessionOptions.ValidateIds(options.HostIds, nameof(SessionOptions.HostIds));
        var fromDocument = documentUses.Count > 0;
        if (fromDocument)
            ValidateDocumentUses(documentUses);
        var rules = catalog.SelectionRules;
        if (options.StorageVendor is { } vendor
            && !rules.Any(rule => rule.HandlesHostVendor))
            throw new InvalidOperationException(
                $"Storage vendor '{vendor}' cannot be selected: no library in this catalog supplies a "
                + "selection rule for host storage vendors.");
        var chosen = fromDocument ? documentUses : options.ImplicitIds;
        foreach (var id in chosen)
            catalog.Resolve(id);
        foreach (var rule in rules)
            chosen = rule.SelectDocumentIds(chosen, catalog);
        foreach (var id in options.HostIds)
            catalog.Resolve(id);

        var ids = new List<string>(chosen);
        foreach (var id in options.HostIds) {
            if (!ids.Contains(id, StringComparer.Ordinal))
                ids.Add(id);
        }
        foreach (var rule in rules)
            ids = [.. rule.SelectAllIds(ids, fromDocument, options, catalog)];
        return ids;
    }

    /// <summary>
    /// Loads exactly <paramref name="ids"/> against the options' catalog, with no
    /// <see cref="Resolve"/> substitution. A blank id is an
    /// <see cref="ArgumentException"/>; a repeated or unknown id throws
    /// <see cref="InvalidOperationException"/>. The session keeps
    /// <paramref name="options"/> so a reload resolves against the same catalog.
    /// </summary>
    public static DomainSession Load(IReadOnlyList<string> ids, SessionOptions options) =>
        TryLoad(ids, options) switch {
            DomainSession session => session,
            SessionLoadFailure failure => throw failure.Error,
        };

    /// <summary>
    /// The failure-returning form of <see cref="Load"/>: the same
    /// <see cref="ArgumentException"/> / <see cref="InvalidOperationException"/> for a blank, repeated or
    /// unknown id instead of throwing it past this entry.
    /// </summary>
    public static SessionLoadResult TryLoad(
        IReadOnlyList<string> ids,
        SessionOptions options) {
        try {
            return LoadCore(ids, options);
        }
        // LOCAL: the id refusals unwind to this entry point, which turns them into the failure case;
        // they never cross the public API.
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) {
            return new SessionLoadFailure(ex);
        }
    }

    private static DomainSession LoadCore(IReadOnlyList<string> ids, SessionOptions options) {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(options);
        var catalog = options.Catalog;
        ArgumentNullException.ThrowIfNull(catalog);
        // `with` bypasses SessionOptions' property validation, so re-check here as Resolve does.
        SessionOptions.ValidateIds(options.ImplicitIds, nameof(SessionOptions.ImplicitIds));
        SessionOptions.ValidateIds(options.HostIds, nameof(SessionOptions.HostIds));
        var builder = SessionBuilder.CreateEmpty();
        builder.LoadCore();
        if (!ids.Any(id => string.Equals(id, LibraryCatalog.TemporalId, StringComparison.Ordinal)))
            builder.LoadTemporal();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids) {
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Domain extension id must be non-empty.", nameof(ids));
            if (!seen.Add(id))
                throw new InvalidOperationException($"Domain lists extension '{id}' more than once.");
            builder.Load(catalog.Resolve(id));
        }
        foreach (var rule in catalog.SelectionRules)
            rule.Complete(builder, options);
        return builder.Build(options);
    }

    private static void ValidateDocumentUses(IReadOnlyList<string> documentUses) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in documentUses) {
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Domain extension id must be non-empty.", nameof(documentUses));
            if (!seen.Add(id))
                throw new InvalidOperationException($"Domain lists extension '{id}' more than once.");
        }
    }
}
