namespace Poly.DomainModeling.Compile;

/// <summary>
/// A pack-contributed rewrite over the extension ids a session selects. Core selection runs
/// every rule attached to the catalog, so vendor-specific replacement lives with its pack
/// instead of in <see cref="LibrarySelection"/>.
/// </summary>
public interface ILibrarySelectionRule {
    /// <summary>Rewrites the document or implicit ids before host ids are appended.</summary>
    IReadOnlyList<string> SelectDocumentIds(IReadOnlyList<string> ids, LibraryCatalog catalog) => ids;

    /// <summary>Rewrites the complete selected list after host ids are appended.</summary>
    IReadOnlyList<string> SelectAllIds(
        IReadOnlyList<string> ids, bool fromDocument, SessionOptions options, LibraryCatalog catalog) => ids;

    /// <summary>Completes a session the selected ids built (for example registers an authoring facet pack).</summary>
    void Complete(SessionBuilder builder, SessionOptions options) { }

    /// <summary>True when this rule owns rewriting the host's <see cref="SessionOptions.StorageVendor"/>.</summary>
    bool HandlesHostVendor => false;
}

/// <summary>A library that contributes selection rules to any catalog holding it.</summary>
public interface ILibrarySelectionRuleProvider {
    IReadOnlyList<ILibrarySelectionRule> SelectionRules { get; }
}
