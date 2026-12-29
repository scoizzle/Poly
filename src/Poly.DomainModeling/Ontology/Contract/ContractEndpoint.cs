namespace Poly.DomainModeling.Ontology.Contract;

public sealed record ContractEndpoint(
    string Name,
    ContractEndpointKind Kind,
    ContractEndpointDirection Direction,
    DomainTypeReference PayloadType
) : DomainMember(Name) {
    /// <summary>The operation's result type when the producer action returns a value; null for a void action and for events.</summary>
    public DomainTypeReference? ResultType { get; init; }

    /// <summary>The producer action's payload parameter name, kept as part of the exported surface identity.</summary>
    public string? ParameterName { get; init; }
    /// <summary>
    /// The action name in the source domain. Equals <see cref="DomainMember.Name"/> unless
    /// the action name is overloaded, where the exported <c>Name</c> carries a stable suffix
    /// (<c>Charge__Money</c>) and this keeps the original (<c>Charge</c>). The surface
    /// fingerprint is keyed by this name plus the payload, so a suffix spelling change is
    /// not a surface change.
    /// </summary>
    public string? SourceName { get; init; }

    /// <summary>
    /// Public preconditions on the exported action (decision 21): the action's own
    /// <c>require</c> policies, plus its stage's policies for a stage action. Surface meaning,
    /// not implementation AST, and deliberately not in <c>Children</c>: a consumer analyzer
    /// must not walk the source domain's expressions.
    /// </summary>
    public IReadOnlyList<Policy> Preconditions { get; init; } = [];

    /// <summary>
    /// True when the exported producer action has no mutating effects: a read-only query operation.
    /// v1.2 binds only read-only query operations; a mutating producer action is marked false and a
    /// bind to it is refused. Hand-authored surfaces default true (their body is not in the AST).
    /// </summary>
    public bool IsReadOnlyQuery { get; init; } = true;

    /// <summary>
    /// The producer entity an exported operation acts on, when known (the public action's owning
    /// entity). Host adapters and the multi-domain simulator use it to target the producer run;
    /// it carries no sibling state or entity reference into the consumer.
    /// </summary>
    public string? TargetEntity { get; init; }

    /// <summary>
    /// #1518 v1.3: the observable kind for an <see cref="ContractEndpointKind.Event"/> endpoint.
    /// Null for operations and hand-authored event endpoints.
    /// </summary>
    public ContractEventObservableKind? ObservableKind { get; init; }

    /// <summary>The producer entity whose action or stage is observed for a surface event.</summary>
    public string? ObservableEntity { get; init; }

    /// <summary>The producer action or stage name observed for a surface event.</summary>
    public string? ObservableName { get; init; }
}