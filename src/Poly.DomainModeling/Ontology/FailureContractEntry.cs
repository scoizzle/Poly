namespace Poly.DomainModeling.Ontology;

/// <summary>
/// One modeled HTTP failure mapping on a view or routed action: a canonical #1835 failure code
/// (a kind-level code such as <c>MissingTarget</c>, or a model-derived code such as
/// <c>Authoring.Document.SaveDraft.AtHeadRevision</c>) with an optional HTTP status override and
/// an optional declared public alias (for example <c>bff.draft_stale</c>). The canonical code stays
/// on the wire as <c>Problem.code</c>; the alias is carried beside it.
/// </summary>
public sealed record FailureContractEntry(
    string Code,
    int? Status = null,
    string? Alias = null);
