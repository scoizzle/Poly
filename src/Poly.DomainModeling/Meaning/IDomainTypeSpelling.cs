namespace Poly.DomainModeling.Meaning;

/// <summary>
/// A session extension that supplies a host spelling for a domain word when the target type system
/// spells no definition (the neutral CLR default). The extension owns the fallback table, not
/// DomainModeling: storage's type mapping registry is the production implementation.
/// </summary>
public interface IDomainTypeSpelling {
    /// <summary>The host spelling of <paramref name="domainType"/>.</summary>
    string Spell(string domainType);
}
