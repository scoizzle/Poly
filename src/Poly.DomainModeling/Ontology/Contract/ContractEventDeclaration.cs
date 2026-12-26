namespace Poly.DomainModeling.Ontology.Contract;

/// <summary>Which producer observable completes to publish a contract-surface event.</summary>
public enum ContractEventObservableKind {
    /// <summary>A public action completed successfully on an instance of the entity.</summary>
    Action,
    /// <summary>An instance entered the named stage of the entity.</summary>
    Stage,
}

/// <summary>
/// #1518 v1.3: a producer's contract-surface event declaration:
/// <c>Name: event Payload on Entity.Stage|Action</c>. This is not an effect, not a domain
/// event bus, and not a second contract representation: <see cref="InternalDomainProducer"/>
/// projects it into a <see cref="ContractEndpoint"/> with
/// <see cref="ContractEndpointKind.Event"/> and
/// <see cref="ContractEndpointDirection.Outbound"/> on the producer's existing
/// <see cref="ImportedContract"/> surface. The action/stage body gains no publish effect;
/// delivery is host-mediated synchronous in-context dispatch by default. A storage-transactional
/// outbox contract is reserved for explicit external/async boundaries (third-party APIs or
/// cross-service relays), never for owned in-process domains.
/// </summary>
public sealed record ContractEventDeclaration(
    string Name,
    string PayloadTypeName,
    string EntityName,
    string ObservableName
) : DomainMember(Name) {
    /// <summary>
    /// Resolves the named observable on <paramref name="domain"/>: a stage of the entity
    /// (entry observable) or a public action on the entity (completion observable). Returns
    /// null when the entity or member does not exist or both a stage and an action share the
    /// name (ambiguous, fail closed).
    /// </summary>
    public static (ContractEventObservableKind Kind, Entity Entity, Action? Action, Stage? Stage)? Resolve(
        Domain domain, ContractEventDeclaration declaration) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(declaration);
        var entity = domain.Types.OfType<Entity>()
            .FirstOrDefault(candidate => string.Equals(candidate.Name, declaration.EntityName, StringComparison.Ordinal));
        if (entity is null)
            return null;
        var stage = entity.Stages.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, declaration.ObservableName, StringComparison.Ordinal));
        var action = entity.Actions.Concat(entity.Stages.SelectMany(s => s.Actions))
            .FirstOrDefault(candidate => string.Equals(candidate.Name, declaration.ObservableName, StringComparison.Ordinal));
        if (stage is not null && action is not null)
            return null;
        if (stage is not null)
            return (ContractEventObservableKind.Stage, entity, null, stage);
        if (action is not null)
            return (ContractEventObservableKind.Action, entity, action, null);
        return null;
    }
}
