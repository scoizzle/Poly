using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Meaning;

namespace Poly.Extensions.Storage;

/// <summary>
/// Storage's registration helpers over the neutral session extension seam: the storage type
/// maps are an ordinary session extension, created from the neutral domain word map so vendor
/// overrides project over the session's language without a storage-typed slot in core.
/// </summary>
public static class StorageTypeMappingSessionExtensions {
    extension(SessionBuilder builder) {
        /// <summary>The session's storage type maps, creating and registering them on first use.</summary>
        public TypeMappingRegistry StorageTypeMaps {
            get {
                var existing = builder.SessionExtensions.Of<TypeMappingRegistry>().FirstOrDefault();
                if (existing is not null)
                    return existing;
                var maps = builder.TargetTypeSystem is { } target
                    ? new TypeMappingRegistry(builder.TypeMaps, target)
                    : new TypeMappingRegistry(builder.TypeMaps);
                builder.SessionExtensions.Add(maps);
                return maps;
            }
        }
    }

    extension(DomainSession session) {
        /// <summary>The storage type maps registered on the built session, projected over its neutral word map.</summary>
        public TypeMappingRegistry StorageTypeMaps =>
            session.SessionExtensions.Of<TypeMappingRegistry>().FirstOrDefault()
            ?? new TypeMappingRegistry(session.TypeMaps, session.HostTargetTypeSystem);
    }
}
