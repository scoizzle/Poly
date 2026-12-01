namespace Poly.DomainModeling.Analysis;

/// <summary>
/// The generated stage enum's name. An entity with explicit stages gets a <c>{Entity}Stage</c> enum; the analysis
/// publishes the same name as <see cref="EntityStructureMetadata.StageEnumTypeName"/>, so readers prefer the
/// published fact and fall back to this one derivation. Today the two are always equal (the analysis derives its
/// value from <see cref="Default"/>), so <see cref="Of"/> matters only where metadata is absent.
/// </summary>
internal static class StageEnumName {
    /// <summary>The default name of <paramref name="entityName"/>'s generated stage enum (<c>{Entity}Stage</c>).</summary>
    internal static string Default(string entityName) => entityName + "Stage";

    /// <summary>The stage enum type name for <paramref name="entityName"/>: the published analysis fact when there is
    /// one, else <see cref="Default"/>.</summary>
    internal static string Of(EntityStructureMetadata? metadata, string entityName) =>
        metadata?.StageEnumTypeName ?? Default(entityName);
}