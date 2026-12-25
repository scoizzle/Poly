using Poly.Interpretation.Contracts;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Domain value-type scalar compatibility: the <c>poly</c> type system compared with itself.
/// </summary>
internal sealed class PolyTypeCompatibility : IContractTypeCompatibility {
    public static PolyTypeCompatibility Instance { get; } = new();

    private PolyTypeCompatibility() { }

    public ContractTypeVerdict Compare(ContractScalar local, ContractScalar remote) {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        if (!string.Equals(local.TypeSystem, "poly", StringComparison.Ordinal)
            || !string.Equals(remote.TypeSystem, "poly", StringComparison.Ordinal))
            return ContractTypeVerdict.Unknown;
        return string.Equals(local.Name, remote.Name, StringComparison.Ordinal)
            ? ContractTypeVerdict.Same
            : ContractTypeVerdict.CrossFamily;
    }
}
