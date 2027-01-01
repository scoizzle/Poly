namespace Poly.DomainModeling.Lowering;

/// <summary>
/// How a code-keyed catalog tail (<c>or Messages</c>, #1982) finds its entries: the key is the failure
/// code, <c>{Domain}.{Entity}.{Action}.{Id}</c> (<see cref="FailureCodes"/>). A guard written on one action
/// has one code; an entity or stage policy has one code per action that requires it.
/// </summary>
public static class FailureMessageKeys {
    /// <summary>
    /// True when <paramref name="key"/> can be the code of the guard or policy <paramref name="id"/> on
    /// <paramref name="entity"/>: exactly its code on <paramref name="action"/>, or, with no action, its
    /// code on any action.
    /// </summary>
    public static bool CouldBeCode(string key, string domain, string entity, string? action, string id) {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        ArgumentException.ThrowIfNullOrWhiteSpace(entity);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (action is not null)
            return string.Equals(key, FailureCodes.Element(domain, $"{entity}.{action}", id), StringComparison.Ordinal);
        var prefix = $"{domain}.{entity}.";
        var suffix = $".{id}";
        if (!key.StartsWith(prefix, StringComparison.Ordinal) || !key.EndsWith(suffix, StringComparison.Ordinal)
            || key.Length <= prefix.Length + suffix.Length)
            return false;
        var actionName = key.AsSpan(prefix.Length, key.Length - prefix.Length - suffix.Length);
        return actionName.IndexOf('.') < 0;
    }
}
