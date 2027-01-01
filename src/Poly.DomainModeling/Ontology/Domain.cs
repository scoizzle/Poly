using Poly.DomainModeling.Ontology.Contract;
using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Ontology;

/// <summary>
/// A <see cref="Domain"/> aggregates all <see cref="DomainType"/> definitions (entities, value types, primitives, enum types)
/// and domain-level <see cref="DomainFunction"/> members.
/// It serves as the top-level container for the entire domain model and is the primary
/// input to analyzers and lowering.
/// </summary>
/// <remarks>
/// Relationships are owned by their source entity (<c>Entity.Navigations</c>) and are
/// not a domain-level member. The relationship view (source-scoped index, contracts,
/// topology) is computed from the ontology by the analysis pipeline — reach it via
/// <c>analysis.GetRelationships(entity)</c> / <c>analysis.GetAllRelationships(domain)</c>.
/// This type is immutable. All mutation happens through builders (during construction) or is performed
/// by analyzers which attach metadata rather than mutating the model itself.
/// </remarks>
public sealed record Domain(
    string Name,
    IReadOnlyList<DomainType> Types
) : DomainMember(Name) {
    public IReadOnlyList<ImportedContract> ImportedContracts { get; init; } = [];

    /// <summary>
    /// Extension ids this compilation unit depends on (e.g. <c>temporal</c>).
    /// Ordered, unique, ordinal. Resolve via <see cref="LibraryCatalog"/>.
    /// Another Poly domain is <see cref="ImportedContracts"/>, not this list.
    /// </summary>
    public IReadOnlyList<string> Extensions { get; init; } = [];

    public IReadOnlyList<DomainFunction> Functions { get; init; } = [];

    /// <summary>Named read-only view declarations, in authored order.</summary>
    public IReadOnlyList<DomainView> Views { get; init; } = [];

    /// <summary>Named realtime hub declarations, in authored order.</summary>
    public IReadOnlyList<DomainHub> Hubs { get; init; } = [];

    /// <summary>Named in-process port declarations, in authored order.</summary>
    public IReadOnlyList<DomainPort> Ports { get; init; } = [];

    /// <summary>Modeled seed blocks, in authored order.</summary>
    public IReadOnlyList<DomainSeed> Seeds { get; init; } = [];

    /// <summary>Failure-message catalogs (#1982), in authored order.</summary>
    public IReadOnlyList<MessageCatalog> MessageCatalogs { get; init; } = [];

    /// <summary>
    /// Per-member "not understood" ledger from the front end that loaded this domain. Metadata only:
    /// ledger entries are not <see cref="Children"/> and nothing in the ledger is executed or generated.
    /// </summary>
    public Poly.DomainModeling.Compile.NotUnderstoodLedger NotUnderstood { get; init; } =
        Poly.DomainModeling.Compile.NotUnderstoodLedger.Empty;

    public sealed override IEnumerable<Node> Children =>
        [.. Types, .. ImportedContracts, .. Functions];
}