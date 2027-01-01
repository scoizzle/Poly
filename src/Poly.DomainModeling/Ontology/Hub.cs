namespace Poly.DomainModeling.Ontology;

/// <summary>One named field of a realtime hub method, notice or presence declaration.</summary>
public sealed record HubField(string Name, DomainTypeReference Type);

/// <summary>One topic group declaration of a realtime hub: a named scalar key.</summary>
public sealed record HubGroup(string Name, string KeyField, DomainTypeReference KeyType);

/// <summary>A client-invoked hub subscription or unsubscription method targeting a declared group.</summary>
public sealed record HubSubscription(
    string Name,
    bool Subscribe,
    IReadOnlyList<HubField> Parameters,
    string GroupName,
    string KeyField) {
    /// <summary>Principal-only actor policies enforced before the method mutates group state.</summary>
    public IReadOnlyList<QualifiedPolicyReference> Requires { get; init; } = [];
}

/// <summary>A data-free server push message emitted after a successful routed composition action commit.</summary>
public sealed record HubNotice(
    string Name,
    IReadOnlyList<HubField> Fields,
    string GroupName,
    string KeyField,
    string AfterEntity,
    string AfterAction);

/// <summary>An ephemeral per-group presence set declared on a realtime hub; its type is the generated entry record.</summary>
public sealed record HubPresence(
    string Name,
    IReadOnlyList<HubField> Fields,
    string GroupName,
    string KeyField) {
    /// <summary>Principal-only actor policies enforced before Join/SetProposing/Leave/GetPresence run.</summary>
    public IReadOnlyList<QualifiedPolicyReference> Requires { get; init; } = [];
}

/// <summary>A realtime SignalR hub generated from a composition domain.</summary>
public sealed record DomainHub(
    string Name,
    string Path,
    IReadOnlyList<HubGroup> Groups,
    IReadOnlyList<HubSubscription> Subscriptions,
    IReadOnlyList<HubNotice> Notices,
    HubPresence? Presence = null,
    Visibility Visibility = Visibility.Private) {
    /// <summary>Principal-only actor policies required for negotiate/connect and every hub method.</summary>
    public IReadOnlyList<QualifiedPolicyReference> Requires { get; init; } = [];
}
