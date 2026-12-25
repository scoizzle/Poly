using Poly.AbstractSyntax.Analysis;

namespace Poly.Extensions.Ingestion;

/// <summary>Why part of a package is not in the result.</summary>
public enum CoverageEntryKind {
    /// <summary>A document of the package was not read.</summary>
    DocumentNotRead,
    /// <summary>A document was read with errors, so its facts are not certain.</summary>
    DocumentHasErrors,
    /// <summary>A construct was read but not searched.</summary>
    ConstructNotWalked,
    /// <summary>A member was not understood.</summary>
    MemberNotUnderstood,
    /// <summary>Something the package compiles against was not found.</summary>
    ReferenceUnresolved,
    /// <summary>Something was left out on purpose (generated code).</summary>
    Excluded,
    /// <summary>Documents compile against namespaces or types that were not resolved; constructs in those members are pooled into one entry.</summary>
    UnresolvedReferences,
}

/// <summary>One thing a front end did not cover.</summary>
/// <param name="Kind">Why it is not covered.</param>
/// <param name="Construct">What it is: a language construct, a reference or a document role.</param>
/// <param name="Code">The stable reason: a compiler error code or the front end's own.</param>
/// <param name="Document">The package-relative document, or null when it belongs to none (an unresolved reference).</param>
/// <param name="Span">Where it is, when it has a position: a text <see cref="SourceSpan"/> or a byte <see cref="SourceRange"/>.</param>
/// <param name="Member">The enclosing member, qualified.</param>
/// <param name="Count">How many occurrences this entry pools, when it aggregates related entries.</param>
/// <param name="Example">One representative occurrence of a pooled entry.</param>
public sealed record CoverageLedgerEntry(
    CoverageEntryKind Kind,
    string Construct,
    string Code,
    string? Document = null,
    SourceSpan? Span = null,
    string? Member = null,
    int? Count = null,
    string? Example = null) {
    public CoverageEntryKind Kind { get; } = Kind;
    public string Construct { get; } = Required(Construct, nameof(Construct));
    public string Code { get; } = Required(Code, nameof(Code));
    public string? Document { get; } = DocumentOf(Kind, Document, Span);
    public SourceSpan? Span { get; } = Span;
    public string? Member { get; } = Member;
    public int? Count { get; } = Count is null or > 0 ? Count
        : throw new ArgumentOutOfRangeException(nameof(Count), "A pooled coverage entry counts at least one occurrence.");
    public string? Example { get; } = Example is null ? null : Required(Example, nameof(Example));

    private static string Required(string value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }

    private static string? DocumentOf(CoverageEntryKind kind, string? document, SourceSpan? span) {
        var normalized = document is null ? span?.Document : PackagePath.Normalize(document);
        if (normalized is null && kind is CoverageEntryKind.DocumentNotRead or CoverageEntryKind.DocumentHasErrors)
            throw new ArgumentException($"A '{kind}' entry names its document.", nameof(document));
        if (span is not null && span.Document != normalized)
            throw new ArgumentException($"The entry's span is in '{span.Document}', not '{normalized}'.", nameof(span));
        return normalized;
    }
}

/// <summary>
/// Everything a front end did not cover, in document order. A result is complete only when it is empty: an exclusion is an
/// entry too, so a reader always learns what the answer leaves out.
/// </summary>
public sealed class CoverageLedger {
    private static readonly Comparer<CoverageLedgerEntry> EntryOrder = Comparer<CoverageLedgerEntry>.Create(static (left, right) => {
        var order = string.CompareOrdinal(left.Document, right.Document);
        if (order == 0)
            order = (left.Span, right.Span) switch {
                (null, null) => 0,
                (null, _) => -1,
                (_, null) => 1,
                var (a, b) => SourceSpan.Compare(a, b),
            };
        if (order == 0)
            order = left.Kind.CompareTo(right.Kind);
        if (order == 0)
            order = string.CompareOrdinal(left.Construct, right.Construct);
        if (order == 0)
            order = string.CompareOrdinal(left.Code, right.Code);
        return order != 0 ? order : string.CompareOrdinal(left.Member, right.Member);
    });

    /// <summary>The ledger of a front end that left nothing out.</summary>
    public static CoverageLedger Complete { get; } = new([]);

    public CoverageLedger(IEnumerable<CoverageLedgerEntry> entries) {
        ArgumentNullException.ThrowIfNull(entries);
        Entries = [.. entries.Order(EntryOrder)];
    }

    public IReadOnlyList<CoverageLedgerEntry> Entries { get; }

    /// <summary>True when nothing was left out.</summary>
    public bool IsComplete => Entries.Count == 0;
}

/// <summary>The coverage ledger entries a contributed analyzer publishes for one analyzed tree, in its own order.</summary>
/// <param name="entries">The entries the analyzer added; copied, never a caller-owned mutable list.</param>
public sealed record CoverageLedgerMetadata(IReadOnlyList<CoverageLedgerEntry> entries) : IAnalysisMetadata {
    public IReadOnlyList<CoverageLedgerEntry> Entries { get; } = Copy(entries);

    /// <summary>Publishes <paramref name="entries"/> for the analyzed tree, keeping any entries earlier analyzers published.</summary>
    public static void Append(AnalysisContext context, IReadOnlyList<CoverageLedgerEntry> entries) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entries);
        var existing = context.GetModuleMetadata<CoverageLedgerMetadata>()?.Entries ?? [];
        var combined = new List<CoverageLedgerEntry>(existing.Count + entries.Count);
        combined.AddRange(existing);
        combined.AddRange(entries);
        context.SetModuleMetadata(new CoverageLedgerMetadata(combined));
    }

    private static IReadOnlyList<CoverageLedgerEntry> Copy(IReadOnlyList<CoverageLedgerEntry> entries) {
        ArgumentNullException.ThrowIfNull(entries);
        var copy = new CoverageLedgerEntry[entries.Count];
        for (var i = 0; i < copy.Length; i++)
            copy[i] = entries[i] ?? throw new ArgumentException("A coverage ledger entry cannot be null.", nameof(entries));
        return copy;
    }
}
