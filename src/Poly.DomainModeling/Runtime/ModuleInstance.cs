using Poly.DomainModeling.Lowering;

namespace Poly.DomainModeling.Runtime;

/// <summary>
/// One module instance the host tracks: the executor's handle, the entity the lowered
/// module defines, and the dictionary that is the instance. Host metadata lives here,
/// beside the bag, never inside it.
/// </summary>
public sealed record ModuleInstance(string Id, string EntityName, IDictionary<string, object?> Bag);

/// <summary>
/// What a <see cref="ModuleInstanceExecutor.Link"/> or
/// <see cref="ModuleInstanceExecutor.Unlink"/> call actually changed. A repeat of a link
/// or unlink that already held is a succeed-with-no-change,
/// <see cref="AlreadyLinked"/> or <see cref="NotLinked"/>; the outcome stays successful.
/// </summary>
public enum LinkChange {
    /// <summary>The link was absent and is now present.</summary>
    Linked,
    /// <summary>The link was already present; nothing changed.</summary>
    AlreadyLinked,
    /// <summary>The link was present and is now absent.</summary>
    Unlinked,
    /// <summary>The link was already absent; nothing changed.</summary>
    NotLinked
}

/// <summary>The depth stop behind a failed <see cref="ModuleOutcome"/>: an invoke chain too deep to compile or run.
/// Nothing ran.</summary>
internal enum ModuleDepthStop {
    /// <summary>The emitter's counted inline depth refused the invoke chain (#1115).</summary>
    InvokeChainTooDeep,
    /// <summary>The compile spent the parse thread's declared stack budget (#1115).</summary>
    StackBudgetSpent,
    /// <summary>The run's value-stack depth guard stopped a legal chain (#1115).</summary>
    ValueStackSpent,
}

/// <summary>The plain-data failure of a failed <see cref="ModuleOutcome"/>: the support scaffold's
/// <c>Poly.Runtime.DomainFailure</c> read back as host data. <see cref="Code"/> is the stable
/// model-derived failure code, defaulting to the kind name for host-raised failures.</summary>
public sealed record ModuleFailure(FailureKind Kind, string Message, string? ElementPath, string? Guard) {
    /// <summary>The stable machine-readable code (<see cref="Lowering.FailureCodes"/>).</summary>
    public string Code { get; init; } = Kind.ToString();

    /// <summary>The catalog key an authored catalog message is localized by (#1982), or null.</summary>
    public string? MessageKey { get; init; }

    /// <summary>The authored default template <see cref="Message"/> was rendered from (#1982), or null.</summary>
    public string? MessageTemplate { get; init; }

    /// <summary>The captured placeholder values of an authored message (#1982), by placeholder path.</summary>
    public IReadOnlyList<KeyValuePair<string, object?>> MessageArguments { get; init; } = [];

    /// <summary>The module's own failure value this was read from, which the domain's lowered
    /// <c>FailureMessages.Localize</c> runs on; null for a host-raised failure. Not part of equality.</summary>
    internal object? Source { get; init; }

    public bool Equals(ModuleFailure? other) =>
        other is not null
        && Kind == other.Kind
        && string.Equals(Message, other.Message, StringComparison.Ordinal)
        && string.Equals(ElementPath, other.ElementPath, StringComparison.Ordinal)
        && string.Equals(Guard, other.Guard, StringComparison.Ordinal)
        && string.Equals(Code, other.Code, StringComparison.Ordinal)
        && string.Equals(MessageKey, other.MessageKey, StringComparison.Ordinal)
        && string.Equals(MessageTemplate, other.MessageTemplate, StringComparison.Ordinal)
        && MessageArguments.SequenceEqual(other.MessageArguments);

    public override int GetHashCode() => HashCode.Combine(Kind, Message, ElementPath, Guard, Code, MessageKey);
}

/// <summary>
/// Result of a <see cref="ModuleInstanceExecutor"/> operation. A failed outcome has
/// already been rolled back: bags, links and the storage port are as they were.
/// <see cref="Instance"/> is the created instance (Create) or the entity an action
/// declared with <c>-&gt; Entity</c> returned (Invoke). <see cref="CreatedChildren"/>
/// are the instances the operation added to relationship fields, now registered.
/// <see cref="Change"/> is the link mutation a linked operation performed, or
/// <c>null</c> when the operation was not a Link/Unlink.
/// <see cref="Failure"/> is the typed failure of a failed outcome and <see cref="Error"/> its
/// legacy text. <see cref="FailedGuards"/> is a stored projection for the simulate surface,
/// not a second failure record: the real policy name for the action's own policy block, the
/// action's policy names for a path-prefix or unlinked-invoke <c>Required</c> failure, and
/// empty otherwise. It is removed with <see cref="Error"/> at the executor rewrite's tail.
/// </summary>
public sealed record ModuleOutcome(
    bool Succeeded,
    ModuleFailure? Failure,
    ModuleInstance? Instance,
    IReadOnlyList<ModuleInstance> CreatedChildren,
    IReadOnlyList<string> FailedGuards = null!,
    LinkChange? Change = null) {
    /// <summary>The legacy failure text; null on success.</summary>
    public string? Error => Failure?.Message;

    /// <summary>The depth stop that failed the operation; null for any other outcome.</summary>
    internal ModuleDepthStop? DepthStop { get; init; }

    internal static ModuleOutcome Ok(
        ModuleInstance? instance = null, IReadOnlyList<ModuleInstance>? created = null,
        LinkChange? change = null) =>
        new(true, null, instance, created ?? [], [], change);

    internal static ModuleOutcome Fail(ModuleFailure failure, IReadOnlyList<string>? guards = null) =>
        new(false, failure, null, [], guards ?? []);

    internal static ModuleOutcome Fail(FailureKind kind, string message, string? elementPath = null,
        string? guard = null, string? code = null) =>
        Fail(new ModuleFailure(kind, message, elementPath, guard) { Code = code ?? kind.ToString() });

    // Text shim, the mirror of DomainResult.Failure(string): host-raised text is a Constraint
    // failure until typed host kinds replace it and the text overloads are dropped.
    internal static ModuleOutcome Fail(string message) => Fail(FailureKind.Constraint, message);
}