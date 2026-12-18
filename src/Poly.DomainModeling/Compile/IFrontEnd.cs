using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Compile;

/// <summary>One library id a front-end document header declared, with the id token's source span.</summary>
public sealed record FrontEndUse(string Id, string? Version, int Start, int Length);

/// <summary>
/// A front-end-parsed document: its declared name, ordered library ids and optional version pins
/// (each with the id token span used to place findings), plus the front end's opaque parsed payload.
/// </summary>
public sealed record FrontEndDocument(
    string Name,
    IReadOnlyList<string> Uses,
    IReadOnlyList<string?> Versions,
    IReadOnlyList<FrontEndUse> UsesTokens,
    object? Payload = null);

/// <summary>A parsed front-end document, or the failure that stopped the header read.</summary>
public union FrontEndDocumentResult(FrontEndDocument, FrontEndFailure);

/// <summary>A front-end refusal: a positioned grammar error when the front end can place it.</summary>
public sealed record FrontEndFailure(Exception Error);

/// <summary>
/// The resolved domain changes a front end produced, plus the optional per-member
/// "not understood" ledger for imported constructs the front end could not translate.
/// </summary>
public sealed record FrontEndChanges(IReadOnlyList<Poly.DomainModeling.Evolution.DomainChange> Items) {
    /// <summary>Unsupported imported constructs, never executable or generated nodes.</summary>
    public NotUnderstoodLedger NotUnderstood { get; init; } = NotUnderstoodLedger.Empty;
}

/// <summary>A resolved front-end document, or the failure that stopped resolution.</summary>
public union FrontEndResolveResult(FrontEndChanges, FrontEndFailure);

/// <summary>A located source span for one domain element path.</summary>
public sealed record FrontEndLocation(int Offset, int Length, string Name);

/// <summary>
/// The source-language front-end seam: a front end above DomainModeling parses its own text into a
/// document header, resolves that document to domain changes against a loaded session, and locates a
/// domain element in the source for diagnostic placement. DomainModeling and its analysis never name
/// a source language; <c>Poly.Extensions.Dsl</c> is the first implementation. Imported source that
/// cannot be fully understood reports a <see cref="NotUnderstoodLedger"/> per member; nothing in the
/// ledger is ever executed or generated.
/// </summary>
public interface IFrontEnd {
    /// <summary>Reads the document header (name and ordered library ids with pins).</summary>
    FrontEndDocumentResult ParseHeader(string text);

    /// <summary>
    /// Resolves <paramref name="document"/> against <paramref name="session"/> with the host-selected
    /// library ids and pins (the document may be a different set once selection ran).
    /// </summary>
    FrontEndResolveResult Resolve(
        FrontEndDocument document,
        IReadOnlyList<string> uses,
        IReadOnlyList<string?> versions,
        DomainSession session);

    /// <summary>Locates the source span of <paramref name="elementPath"/> (for example <c>D/E/A</c>), or null.</summary>
    FrontEndLocation? Locate(FrontEndDocument document, string text, string elementPath);
}
