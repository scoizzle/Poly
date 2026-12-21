using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;

namespace Poly.Extensions.Storage;

/// <summary>
/// A storage convention that can adjust column- and entity-level storage
/// projections after baseline analysis and annotation application. Packs
/// implement this for vendor-specific defaults (identifier length, quoting, …).
/// </summary>
/// <remarks>
/// Return <c>null</c> to leave the current projection unchanged; return a
/// modified instance to replace it. Conventions run in registration order;
/// later conventions see earlier projections.
/// </remarks>
public interface IStorageConvention {
    /// <summary>Post-processes an entity storage projection.</summary>
    StorageEntity? ProjectEntity(Entity entity, StorageEntity baseline);

    /// <summary>Post-processes a property column projection.</summary>
    StorageColumn? ProjectColumn(Property property, StorageColumn baseline);

    /// <summary>
    /// True when the pack can index this final column as a unique key. The vendor pack owns what its
    /// dialect can index; the default (and SQLite) allow every unique column.
    /// </summary>
    bool IsUniqueKeyIndexable(StorageColumn column) => true;

    /// <summary>The vendor SQL dialect this convention supplies, or null for a non-dialect convention.</summary>
    StorageDialect? Dialect => null;

    /// <summary>
    /// Validates the final projected entity after every convention has projected it.
    /// Throws when the final table or column names violate a store rule (fail closed).
    /// </summary>
    void Validate(StorageEntity entity) { }
}
