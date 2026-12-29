namespace Poly.DomainModeling.Compile;

/// <summary>
/// A loaded library that binds a domain to one concrete store vendor (the database its writes
/// commit to). Provider-neutral persistence does not implement this, so its vendor is absent.
/// Analysis reads the capability instead of naming vendor ids itself.
/// </summary>
public interface IStoreVendorLibrary {
    /// <summary>The concrete vendor id this library commits to, such as <c>sqlite</c> or <c>sqlserver</c>.</summary>
    string StoreVendorId { get; }
}
