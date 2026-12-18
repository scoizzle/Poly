using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Meaning;

namespace Poly.Extensions.Storage;

/// <summary>
/// The storage pack's registration helpers over the neutral session extension seam: a convention
/// is stored as an ordinary session extension and asked for by its own type. Core keeps no
/// storage-typed slot, so the storage extension can move out without changing the seam.
/// </summary>
public static class StorageConventionSessionExtensions {
    extension(SessionBuilder builder) {
        /// <summary>Registers a storage projection convention on the session being built.</summary>
        public SessionBuilder AddStorageConvention(IStorageConvention convention) {
            ArgumentNullException.ThrowIfNull(convention);
            _ = builder.StorageTypeMaps;
            builder.SessionExtensions.Add(convention);
            return builder;
        }

        /// <summary>The storage conventions registered on the builder so far, in registration order.</summary>
        public IReadOnlyList<IStorageConvention> StorageConventions =>
            builder.SessionExtensions.Of<IStorageConvention>();
    }

    extension(DomainSession session) {
        /// <summary>The storage conventions the session's libraries registered, in registration order.</summary>
        public IReadOnlyList<IStorageConvention> StorageConventions =>
            session.SessionExtensions.Of<IStorageConvention>();
    }
}
