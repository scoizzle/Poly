using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;
using PrimitiveType = Poly.DomainModeling.Ontology.PrimitiveType;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// One payload field carried by an internal event-propagation DTO.
/// <see cref="MemberName"/> is the consumer payload member shape (<see cref="ContractValueShape.PropertyName"/>),
/// <see cref="DomainName"/> the local authored payload member name, and <see cref="SourceMemberName"/>
/// the producer envelope payload member before field maps.
/// </summary>
public sealed record ContractEventPayloadField(
    string MemberName,
    string DomainName,
    string TypeName,
    bool IsEnum,
    string SourceMemberName);

/// <summary>
/// The direct relationship a stateful contract-event subscriber uses to hydrate its receivers:
/// the singular imported-public-keyed navigation, the producer key it stores, and the derived
/// key property Poly synthesizes for it. <see cref="TypeName"/> is the key field type.
/// </summary>
public sealed record ContractEventRelationship(
    string RelationshipName,
    string ProducerEntityName,
    string ProducerContractName,
    string ProducerKeyName,
    string ConsumerPropertyName,
    string TypeName);

/// <summary>
/// The shared event-subscriber analysis: which payload fields the subscriber uses, whether the
/// handler is stateless, and for a stateful handler the single direct relationship that identifies
/// the receiver rows (or the fail-closed <see cref="RelationshipError"/>).
/// </summary>
public sealed record ContractEventSubscriberPlan(
    string ContractName,
    string ProducerDomainName,
    string EventName,
    string PayloadTypeName,
    string PayloadParameterName,
    bool IsStateless,
    ContractEventRelationship? Relationship,
    string? RelationshipError,
    IReadOnlyList<ContractEventPayloadField> Fields,
    IReadOnlyList<ContractEventPayloadField> UsedFields);

/// <summary>
/// Derives the subscriber's minimal payload-field set and receiver relationship from the
/// declared contract surface and the subscriber action body. A stateless handler (an entity-level
/// action with no effects and only inline payload guards) needs no relationship and loads no row.
/// A stateful handler must have exactly one direct relationship on its entity to the event's
/// producer entity from the bound contract; Poly derives the key property for that relationship.
/// Nothing is inferred from names, aggregate ids, inline guards, or a default all-instances rule.
/// Invoked same-domain actions are followed best-effort when the payload (or a top-level payload
/// member) is forwarded to them for payload use only.
/// </summary>
public static class ContractEventSubscriberAnalysis {
    /// <summary>Analyzes one subscriber action variant.</summary>
    public static ContractEventSubscriberPlan Analyze(
        Domain consumerDomain, ContractBinding binding, Entity targetEntity, Action targetAction) =>
        Analyze(consumerDomain, binding, targetEntity, targetAction, analysis: null);

    /// <summary>Analyzes one subscriber action variant using the shared analysis metadata when present.</summary>
    public static ContractEventSubscriberPlan Analyze(
        Domain consumerDomain,
        ContractBinding binding,
        Entity targetEntity,
        Action targetAction,
        INodeMetadataProvider? analysis) {
        ArgumentNullException.ThrowIfNull(targetAction);
        return Analyze(consumerDomain, binding, targetEntity, [targetAction], analysis);
    }

    /// <summary>Analyzes every action variant bound to the event, unioning their payload use.</summary>
    public static ContractEventSubscriberPlan Analyze(
        Domain consumerDomain,
        ContractBinding binding,
        Entity targetEntity,
        IReadOnlyList<Action> actionVariants) =>
        Analyze(consumerDomain, binding, targetEntity, actionVariants, analysis: null);

    /// <summary>Analyzes every action variant bound to the event using the shared analysis metadata when present.</summary>
    public static ContractEventSubscriberPlan Analyze(
        Domain consumerDomain,
        ContractBinding binding,
        Entity targetEntity,
        IReadOnlyList<Action> actionVariants,
        INodeMetadataProvider? analysis) {
        ArgumentNullException.ThrowIfNull(consumerDomain);
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(targetEntity);
        ArgumentNullException.ThrowIfNull(actionVariants);
        if (actionVariants.Count == 0)
            throw new ArgumentException("At least one subscriber action variant is required.", nameof(actionVariants));

        var contract = consumerDomain.ImportedContracts.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, binding.ContractName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"Contract '{binding.ContractName}' is not imported by domain '{consumerDomain.Name}'.");
        var endpoint = ResolveEndpoint(contract, binding.EndpointName)
            ?? throw new InvalidOperationException(
                $"Contract '{contract.Name}' has no endpoint '{binding.EndpointName}' for binding '{binding.Name}'.");
        if (endpoint.Kind != ContractEndpointKind.Event)
            throw new InvalidOperationException(
                $"Contract '{contract.Name}' endpoint '{endpoint.Name}' is not an event endpoint.");
        var parameterName = binding.LocalParameterName;
        foreach (var variant in actionVariants) {
            if (!variant.Parameters.Any(parameter =>
                    string.Equals(parameter.Name, parameterName, StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    $"Action '{variant.Name}' has no payload parameter '{parameterName}' for binding '{binding.Name}'.");
        }

        var fields = BuildPayloadFields(consumerDomain, contract, endpoint, binding);
        var usedSourceMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variant in actionVariants) {
            var payloadParameters = new Dictionary<string, string?>(StringComparer.Ordinal) {
                [parameterName] = null,
            };
            var collector = new PayloadUseCollector(consumerDomain, fields);
            collector.WalkAction(variant, payloadParameters);
            usedSourceMembers.UnionWith(collector.UsedSourceMembers);
        }

        var usedFields = new List<ContractEventPayloadField>();
        foreach (var field in fields) {
            if (usedSourceMembers.Contains(field.SourceMemberName))
                usedFields.Add(field);
        }

        var isStateless = actionVariants.All(action =>
            StatelessActionFacts.IsStateless(consumerDomain, targetEntity, action));
        var (relationship, relationshipError) = ResolveDirectRelationship(
            consumerDomain, contract, targetEntity, endpoint, isStateless, analysis);
        var producerDomainName = string.IsNullOrWhiteSpace(contract.SourceIdentifier)
            ? contract.UsesId ?? contract.Name
            : contract.SourceIdentifier;

        return new ContractEventSubscriberPlan(
            contract.Name,
            producerDomainName,
            endpoint.Name,
            endpoint.PayloadType.TypeName,
            parameterName,
            isStateless,
            relationship,
            relationshipError,
            usedFields,
            usedFields);
    }

    internal static int DirectRelationshipCandidateCount(
        Domain domain, ImportedContract contract, Entity targetEntity, ContractEndpoint endpoint) {
        var producerEntity = endpoint.ObservableEntity ?? endpoint.TargetEntity;
        if (producerEntity is null)
            return 0;
        return targetEntity.Navigations.Count(navigation =>
            DirectRelationshipFacts.TryResolveTarget(domain, navigation, out var targetContract, out _)
            && string.Equals(targetContract.Name, contract.Name, StringComparison.Ordinal)
            && string.Equals(navigation.Target.TypeName, producerEntity, StringComparison.Ordinal));
    }

    private static (ContractEventRelationship? Relationship, string? Error) ResolveDirectRelationship(
        Domain domain,
        ImportedContract contract,
        Entity targetEntity,
        ContractEndpoint endpoint,
        bool isStateless,
        INodeMetadataProvider? analysis) {
        if (isStateless)
            return (null, null);
        var producerEntity = endpoint.ObservableEntity ?? endpoint.TargetEntity;
        if (producerEntity is null) {
            return (null,
                $"missing direct relationship from entity '{targetEntity.Name}' to the event producer; contract '{contract.Name}' event '{endpoint.Name}' publishes no producer entity, so a stateful handler needs an observable keyed producer entity.");
        }
        var key = contract.EntityKeys.FirstOrDefault(candidate =>
            string.Equals(candidate.Entity, producerEntity, StringComparison.Ordinal));
        if (key is null) {
            return (null,
                $"missing direct relationship from entity '{targetEntity.Name}' to producer entity '{producerEntity}' of contract '{contract.Name}': the imported entity has no key schema. Declare a public keyed producer entity and a singular relationship to it.");
        }
        var candidates = targetEntity.Navigations
            .Where(navigation =>
                DirectRelationshipFacts.TryResolveTarget(domain, navigation, out var targetContract, out _)
                && string.Equals(targetContract.Name, contract.Name, StringComparison.Ordinal)
                && string.Equals(navigation.Target.TypeName, producerEntity, StringComparison.Ordinal))
            .ToList();
        if (candidates.Count == 0) {
            return (null,
                $"missing direct relationship from entity '{targetEntity.Name}' to producer entity '{producerEntity}' of contract '{contract.Name}'. Declare one singular, non-owned navigation (e.g. '{char.ToLowerInvariant(producerEntity[0])}{producerEntity[1..]}: {producerEntity} optional'); Poly derives its key property.");
        }
        if (candidates.Count > 1) {
            var names = string.Join(", ", candidates.Select(candidate => $"'{candidate.Name}'"));
            return (null,
                $"entity '{targetEntity.Name}' declares {candidates.Count} direct relationships ({names}) to producer entity '{producerEntity}' of contract '{contract.Name}'; a stateful event handler requires exactly one direct relationship to its producer entity.");
        }
        var relationship = candidates[0];
        if (!DirectRelationshipFacts.TryResolveDerivedKey(domain, relationship, analysis, out var derived))
            return (null, DirectRelationshipFacts.ExplainMissingDerivedKey(domain, relationship));
        return (new ContractEventRelationship(
            relationship.Name,
            producerEntity,
            contract.Name,
            derived.KeyField.Name,
            derived.Property.Name,
            derived.KeyField.TypeName), null);
    }

    private static ContractEndpoint? ResolveEndpoint(ImportedContract contract, string endpointName) =>
        contract.Endpoints.FirstOrDefault(endpoint =>
            string.Equals(endpoint.Name, endpointName, StringComparison.Ordinal))
        ?? contract.Endpoints.FirstOrDefault(endpoint =>
            string.Equals(endpoint.SourceName ?? endpoint.Name, endpointName, StringComparison.Ordinal));

    private static ValueType? FindValueType(Domain domain, ImportedContract contract, string typeName) =>
        contract.Types.FirstOrDefault(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
        ?? domain.Types.OfType<ValueType>().FirstOrDefault(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal));

    private static bool IsPrimitivePayloadType(Domain domain, string typeName) =>
        ContractIntegrationAnalyzer.IsPrimitiveSurfaceType(typeName)
        || domain.Types.OfType<PrimitiveType>().Any(type =>
            string.Equals(type.Name, typeName, StringComparison.Ordinal));

    /// <summary>Builds the consumer payload fields, applying declared field maps to their local names.</summary>
    internal static IReadOnlyList<ContractEventPayloadField> BuildPayloadFields(
        Domain consumerDomain, ImportedContract contract, ContractEndpoint endpoint, ContractBinding binding) {
        var payload = FindValueType(consumerDomain, contract, endpoint.PayloadType.TypeName);
        if (payload is null) {
            if (IsPrimitivePayloadType(consumerDomain, endpoint.PayloadType.TypeName))
                return [];
            throw new InvalidOperationException(
                $"Contract '{contract.Name}' event '{endpoint.Name}' payload type '{endpoint.PayloadType.TypeName}' was not found.");
        }
        var fieldMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var map in binding.FieldMaps)
            fieldMap.TryAdd(map.RemoteFieldName, map.LocalFieldName);
        var enumNames = new HashSet<string>(
            contract.Enums.Select(enumType => enumType.Name)
                .Concat(consumerDomain.Types.OfType<EnumType>().Select(enumType => enumType.Name))
                .Concat(consumerDomain.ImportedContracts.SelectMany(imported => imported.Enums)
                    .Select(enumType => enumType.Name)),
            StringComparer.Ordinal);
        var fields = new List<ContractEventPayloadField>();
        var seenSources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in payload.Properties) {
            if (!seenSources.Add(property.Name))
                continue;
            var localName = fieldMap.TryGetValue(property.Name, out var mapped) ? mapped : property.Name;
            fields.Add(new ContractEventPayloadField(
                ContractValueShape.PropertyName(localName),
                localName,
                property.Type.TypeName,
                enumNames.Contains(property.Type.TypeName),
                property.Name));
        }
        return fields;
    }

    /// <summary>Resolves a declared payload field name against the local payload shape.</summary>
    internal static bool TryFindPayloadField(
        IReadOnlyList<ContractEventPayloadField> fields,
        string name,
        out ContractEventPayloadField field) {
        foreach (var candidate in fields) {
            if (string.Equals(candidate.DomainName, name, StringComparison.Ordinal)
                || string.Equals(candidate.MemberName, name, StringComparison.Ordinal)
                || string.Equals(candidate.SourceMemberName, name, StringComparison.Ordinal)) {
                field = candidate;
                return true;
            }
        }
        field = null!;
        return false;
    }

    private sealed class PayloadUseCollector {
        private readonly Domain _domain;
        private readonly Dictionary<string, ContractEventPayloadField> _byDomainName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ContractEventPayloadField> _byMemberName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ContractEventPayloadField> _bySourceName = new(StringComparer.Ordinal);
        private readonly HashSet<string> _visitedForwarding = new(StringComparer.Ordinal);

        public HashSet<string> UsedSourceMembers { get; } = new(StringComparer.Ordinal);

        public PayloadUseCollector(Domain domain, IReadOnlyList<ContractEventPayloadField> fields) {
            _domain = domain;
            foreach (var field in fields) {
                _byDomainName.TryAdd(field.DomainName, field);
                _byMemberName.TryAdd(field.MemberName, field);
                _bySourceName.TryAdd(field.SourceMemberName, field);
            }
        }

        public void WalkAction(Action action, IReadOnlyDictionary<string, string?> payloadParameters) {
            foreach (var policy in action.Policies)
                WalkExpression(policy.Expression, payloadParameters);
            WalkEffects(action.Effects, payloadParameters);
        }

        private void WalkEffects(IReadOnlyList<Effect> effects, IReadOnlyDictionary<string, string?> payloadParameters) {
            foreach (var effect in effects)
                WalkEffect(effect, payloadParameters);
        }

        private void WalkEffect(Effect effect, IReadOnlyDictionary<string, string?> payloadParameters) {
            switch (effect) {
                case AssignEffect assign:
                    WalkExpression(assign.Target, payloadParameters);
                    WalkExpression(assign.Value, payloadParameters);
                    break;
                case CompositeEffect composite:
                    WalkEffects(composite.Effects, payloadParameters);
                    break;
                case ConditionalEffect conditional:
                    WalkExpression(conditional.Condition, payloadParameters);
                    WalkEffects(conditional.ThenEffects, payloadParameters);
                    if (conditional.ElseEffects is not null)
                        WalkEffects(conditional.ElseEffects, payloadParameters);
                    break;
                case CreateEntityInRelationshipEffect createIn:
                    WalkBindings(createIn.Initializers, payloadParameters);
                    break;
                case CreateEntityInstance create:
                    WalkBindings(create.Initializers, payloadParameters);
                    break;
                case ForEachEffect forEach:
                    if (forEach.Where is not null)
                        WalkExpression(forEach.Where, payloadParameters);
                    WalkEffects(forEach.Body, payloadParameters);
                    break;
                case ForEachInvokeEffect forEachInvoke:
                    WalkInvoke(forEachInvoke.ActionName, forEachInvoke.ParameterBindings, payloadParameters);
                    break;
                case InvokeActionEffect invoke:
                    WalkInvoke(invoke.ActionName, invoke.ParameterBindings, payloadParameters);
                    break;
                case LinkEffect link:
                    WalkExpression(link.Target, payloadParameters);
                    break;
                case UnlinkEffect unlink:
                    WalkExpression(unlink.Target, payloadParameters);
                    break;
                case StageTransitionEffect:
                    break;
            }
        }

        private void WalkBindings(IReadOnlyList<PropertyBinding> bindings, IReadOnlyDictionary<string, string?> payloadParameters) {
            foreach (var binding in bindings)
                WalkExpression(binding.Expression, payloadParameters);
        }

        private void WalkInvoke(
            string actionName,
            IReadOnlyList<PropertyBinding> bindings,
            IReadOnlyDictionary<string, string?> callerParameters) {
            WalkBindings(bindings, callerParameters);
            Dictionary<string, string?>? forwarded = null;
            foreach (var binding in bindings) {
                if (!TryForwardedParameter(binding.Expression, callerParameters, out var forwardedField))
                    continue;
                forwarded ??= new Dictionary<string, string?>(StringComparer.Ordinal);
                forwarded[binding.PropertyName] = forwardedField;
            }
            if (forwarded is null || forwarded.Count == 0)
                return;
            foreach (var entity in _domain.Types.OfType<Entity>()) {
                foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))) {
                    if (!string.Equals(action.Name, actionName, StringComparison.Ordinal))
                        continue;
                    var key = $"{entity.Name}.{action.Name}:{MappingKey(forwarded)}";
                    if (!_visitedForwarding.Add(key))
                        continue;
                    WalkAction(action, forwarded);
                }
            }
        }

        private static string MappingKey(IReadOnlyDictionary<string, string?> mapping) =>
            string.Join(";", mapping
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}={pair.Value ?? "*"}"));

        private static bool TryForwardedParameter(
            DomainExpression expression,
            IReadOnlyDictionary<string, string?> parameters,
            out string? forwardedField) {
            forwardedField = null;
            if (TryParameterName(expression, out var directParameter)) {
                return parameters.TryGetValue(directParameter, out forwardedField);
            }
            if (!TryPayloadChain(expression, out var parameterName, out var topMember))
                return false;
            if (!parameters.TryGetValue(parameterName, out var mapped))
                return false;
            forwardedField = mapped ?? topMember;
            return true;
        }

        private void WalkExpression(DomainExpression expression, IReadOnlyDictionary<string, string?> payloadParameters) {
            if (expression is MemberAccess
                && TryResolvePayloadField(expression, payloadParameters, out var usedField))
                UsedSourceMembers.Add(usedField.SourceMemberName);
            foreach (var child in expression.Children.OfType<DomainExpression>())
                WalkExpression(child, payloadParameters);
        }

        private bool TryResolvePayloadField(
            DomainExpression expression,
            IReadOnlyDictionary<string, string?> payloadParameters,
            out ContractEventPayloadField field) {
            field = null!;
            if (!TryPayloadChain(expression, out var parameterName, out var topMember))
                return false;
            if (!payloadParameters.TryGetValue(parameterName, out var forwarded))
                return false;
            var member = forwarded ?? topMember;
            return TryFindField(member, out field);
        }

        private bool TryFindField(string name, out ContractEventPayloadField field) {
            if (_byDomainName.TryGetValue(name, out field!)
                || _byMemberName.TryGetValue(name, out field!)
                || _bySourceName.TryGetValue(name, out field!))
                return true;
            field = null!;
            return false;
        }

        private static bool TryPayloadChain(
            DomainExpression expression, out string parameterName, out string topMember) {
            parameterName = "";
            topMember = "";
            switch (expression) {
                case MemberAccess member when TryParameterName(member.Target, out var directParameter):
                    parameterName = directParameter;
                    topMember = member.MemberName;
                    return true;
                case MemberAccess member:
                    return TryPayloadChain(member.Target, out parameterName, out topMember);
                default:
                    return false;
            }
        }

        private static bool TryParameterName(DomainExpression expression, out string name) {
            // The DSL parses a bare identifier (including an action parameter) as PropertyAccess;
            // programmatic callers and binder scopes may use ParameterAccess. Accept both roots.
            switch (expression) {
                case ParameterAccess parameter:
                    name = parameter.Name;
                    return true;
                case PropertyAccess property:
                    name = property.Name;
                    return true;
                default:
                    name = "";
                    return false;
            }
        }
    }
}
