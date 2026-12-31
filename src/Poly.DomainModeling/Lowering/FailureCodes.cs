namespace Poly.DomainModeling.Lowering;

/// <summary>
/// The stable failure-code scheme shared by lowering, the simulator and generated HTTP contracts.
/// A model failure code is <c>{Domain}.{ElementPath}.{Id}</c>: the element path names the model
/// location (<c>Entity.Action</c>, <c>Entity.Property</c>, <c>Entity.Policy</c>, …) and the id names
/// the guard, policy, stage or constraint kind. Named guards and policies contribute their name, so
/// reordering guards or editing a guard expression leaves the code unchanged; constraints contribute
/// their failure kind (<c>Required</c>, <c>Length</c>, <c>Range</c>, …). An arithmetic failure in a
/// policy uses the policy's own path and <c>Arithmetic</c> (<c>{Domain}.{Entity}.{Policy}.Arithmetic</c>)
/// whether the policy is lowered as a method or inlined. A failure with no model location uses its
/// kind name alone (<c>MissingTarget</c>, <c>Constraint</c>, <c>Conflict</c>, …), so every failure
/// still has a stable machine-readable code.
/// </summary>
public static class FailureCodes {
    /// <summary>The kind-level code for a failure with no model location.</summary>
    public static string Kind(FailureKind kind) => kind.ToString();

    /// <summary>
    /// <c>{Domain}.{ElementPath}.{Id}</c>, or <c>{Id}</c> when there is no model path. The domain and
    /// path never come from expression text, so guard edits and reorders keep the code stable.
    /// </summary>
    public static string Element(string? domainName, string? elementPath, string id) {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (string.IsNullOrWhiteSpace(elementPath))
            return id;
        return string.IsNullOrWhiteSpace(domainName)
            ? $"{elementPath}.{id}"
            : $"{domainName}.{elementPath}.{id}";
    }

    /// <summary>A model-location code whose id is the failure kind name.</summary>
    public static string At(string? domainName, string? elementPath, FailureKind kind) =>
        Element(domainName, elementPath, kind.ToString());

    /// <summary>
    /// The canonical model-derived code for a view whose projection or not-found source is missing:
    /// <c>{Domain}.{View}.NotFound</c>. Public aliases stay separate on the view contract.
    /// </summary>
    public static string ViewNotFound(string? domainName, string viewName) =>
        Element(domainName, viewName, "NotFound");

    /// <summary>True when a guard name would collide with a kind-level or stage/guard namespace id.</summary>
    public static bool IsReservedGuardId(string id) {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return Enum.TryParse<FailureKind>(id, ignoreCase: false, out var kind)
            && Enum.IsDefined(kind)
            && string.Equals(kind.ToString(), id, StringComparison.Ordinal);
    }
}
