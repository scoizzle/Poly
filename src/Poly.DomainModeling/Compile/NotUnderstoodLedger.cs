using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Compile;

/// <summary>
/// One imported construct a front end did not understand, keyed to the source member it
/// appeared in. A ledger entry is never a model node: nothing in the ledger is executed or
/// generated.
/// </summary>
public sealed record NotUnderstoodEntry(
    string Member,
    string Construct,
    string Reason,
    SourcePosition? Position = null);

/// <summary>
/// The per-member "not understood" ledger a front end returns for imported source it could not
/// translate. Every unsupported construct has an entry instead of being silently skipped, and
/// entries stay metadata beside the model, never executable or generated nodes.
/// </summary>
public sealed record NotUnderstoodLedger {
    private readonly IReadOnlyList<NotUnderstoodEntry> _entries;

    /// <summary>An empty ledger.</summary>
    public static NotUnderstoodLedger Empty { get; } = new([]);

    /// <summary>Copies <paramref name="entries"/>, refusing null or blank member/construct/reason fields.</summary>
    public NotUnderstoodLedger(IReadOnlyList<NotUnderstoodEntry> entries) {
        ArgumentNullException.ThrowIfNull(entries);
        var copy = new List<NotUnderstoodEntry>(entries.Count);
        foreach (var entry in entries) {
            ArgumentNullException.ThrowIfNull(entry);
            ArgumentException.ThrowIfNullOrWhiteSpace(entry.Member, nameof(entries));
            ArgumentException.ThrowIfNullOrWhiteSpace(entry.Construct, nameof(entries));
            ArgumentException.ThrowIfNullOrWhiteSpace(entry.Reason, nameof(entries));
            copy.Add(entry);
        }
        _entries = copy;
    }

    /// <summary>Entries in front-end order.</summary>
    public IReadOnlyList<NotUnderstoodEntry> Entries => _entries;

    /// <summary>True when the imported source was fully understood.</summary>
    public bool IsEmpty => _entries.Count == 0;
}
