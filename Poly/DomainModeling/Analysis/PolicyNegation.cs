using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// The resolver's policy negation marker: <c>require not P</c> synthesises a policy named <c>not_P</c> whose
/// expression is <c>Not(P)</c>. The stored form is a plain policy name that the printer, guard facts, lowering and
/// runtime all read by name; this type is the only place the marker is spelled.
/// </summary>
internal static class PolicyNegation {
    internal const string Prefix = "not_";

    /// <summary>The marker name that negates the policy named <paramref name="policyName"/> (<c>not_P</c> for <c>P</c>).</summary>
    internal static string NameOf(string policyName) => Prefix + policyName;

    /// <summary>True when <paramref name="policyName"/> is a negation marker.</summary>
    internal static bool IsMarker(string policyName) => policyName.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>True when <paramref name="policy"/> is a negation marker.</summary>
    internal static bool IsMarker(Policy policy) => IsMarker(policy.Name);

    /// <summary>The name of the policy a marker negates; false when <paramref name="policyName"/> is not a marker.</summary>
    internal static bool TryGetNegated(string policyName, out string negatedName) {
        if (!IsMarker(policyName)) {
            negatedName = string.Empty;
            return false;
        }
        negatedName = policyName[Prefix.Length..];
        return true;
    }
}