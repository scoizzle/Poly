namespace Poly.Extensions.Storage;

/// <summary>Diagnostic codes reported by storage analysis.</summary>
public static class StorageDiagnosticCodes {
    /// <summary>A <c>column(...)</c> or <c>table(...)</c> annotation has an invalid shape.</summary>
    public const string InvalidAnnotation = "DMSTG001";

    /// <summary>The loaded storage type map has no SQL column type for a stored property's domain type.</summary>
    public const string UnresolvedTypeMapping = "DMSTG002";

    /// <summary>The dialect has no default column type that holds the domain type's value range losslessly.</summary>
    public const string LosslessTypeMapping = "DMSTG003";

    /// <summary>A unique column's provider type cannot be a unique index key without a declared bound.</summary>
    public const string UnindexableUnique = "DMSTG004";
}
