namespace Poly.Extensions.Ingestion;

/// <summary>How much of a package an answer covers, counted from its documents and its ledger.</summary>
public sealed class CoverageTotals {
    private CoverageTotals(int documents, int documentsRead, int documentsWithErrors, int? members, int? membersCovered) =>
        (Documents, DocumentsRead, DocumentsWithErrors, Members, MembersCovered) =
        (documents, documentsRead, documentsWithErrors, members, membersCovered);

    /// <summary>The documents read plus the documents the ledger says were not.</summary>
    public int Documents { get; }
    public int DocumentsRead { get; }
    public int DocumentsWithErrors { get; }
    /// <summary>The members searched, or null when the front end does not count them.</summary>
    public int? Members { get; }
    /// <summary>The members searched that no ledger entry names, or null when the front end does not count them.</summary>
    public int? MembersCovered { get; }

    internal static CoverageTotals Of(SourcePackage package, CoverageLedger coverage, int? members) {
        if (members is { } count)
            ArgumentOutOfRangeException.ThrowIfNegative(count, nameof(members));
        var read = package.Documents.Select(static document => document.Path).ToHashSet(StringComparer.Ordinal);
        var unread = Documents(CoverageEntryKind.DocumentNotRead);
        unread.ExceptWith(read);
        var uncovered = coverage.Entries.Where(static entry => entry.Member is not null)
            .Select(static entry => (entry.Document, entry.Member)).Distinct().Count();
        if (members < uncovered)
            throw new ArgumentException($"The ledger names {uncovered} members, more than the {members} searched.", nameof(members));
        return new(read.Count + unread.Count, read.Count, Documents(CoverageEntryKind.DocumentHasErrors).Count,
            members, members - uncovered);

        HashSet<string> Documents(CoverageEntryKind kind) => coverage.Entries.Where(entry => entry.Kind == kind)
            .Select(static entry => entry.Document!).ToHashSet(StringComparer.Ordinal);
    }
}
