using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Libraries.Storage;

/// <summary>
/// The storage library's read of its own mapping facts from the neutral constraint request.
/// Core carries only the domain and its analysis; this extension resolves the storage model
/// and fails closed when a storage-backed constraint has no entity mapping.
/// </summary>
public static class StorageConstraintCompileRequestExtensions {
    extension(ConstraintCompileRequest request) {
        /// <summary>The domain's single storage mapping, or null when none was analyzed.</summary>
        public StorageModel? StorageModel =>
            request.Domain is null || request.Analysis is null
                ? null
                : request.Analysis.GetMetadata<StorageMappingMetadata>(request.Domain)?.Storage;

        /// <summary>The entity's mapping in <see cref="StorageModel"/>, or null.</summary>
        public StorageEntity? Storage => request.StorageModel?.Entities.FirstOrDefault(e =>
            ReferenceEquals(e.Source, request.Entity)
            || string.Equals(e.Name, request.Entity.Name, StringComparison.Ordinal));

        /// <summary>
        /// The entity's storage mapping. Fails closed when the constraint needs
        /// storage and the domain has no mapping for this entity.
        /// </summary>
        public StorageEntity RequireStorage() =>
            request.Storage ?? throw new InvalidOperationException(
                $"Constraint '{request.Constraint.GetType().Name}' on {request.Entity.Name}.{request.Property.Name} requires storage, "
                + $"but entity '{request.Entity.Name}' has no storage mapping.");
    }
}
